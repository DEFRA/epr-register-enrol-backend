using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

public interface IChangeRequestPersistence
{
    /// <summary>
    /// The InProgress request for the accreditation, if any. RA-659: only for an accreditation with no registration id
    /// (legacy data); every other draft is the registration's (<see cref="GetDraftForRegistrationAsync"/>).
    /// </summary>
    Task<AccreditationChangeRequest?> GetDraftAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    );

    /// <summary>Every request for the accreditation, newest first.</summary>
    Task<List<AccreditationChangeRequest>> ListAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    );

    /// <summary>
    /// RA-659: every request for the organisation, registration and material, whatever accreditation (if any) it
    /// holds and whatever year, newest first. A registration has no year, so neither has its requests' scope.
    /// </summary>
    Task<List<AccreditationChangeRequest>> ListForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    );

    /// <summary>
    /// RA-659: the registration's single InProgress request of ORS changes, if any, whatever items it holds. RA-497: not
    /// its tonnage band upgrade draft, which is a draft of its own.
    /// </summary>
    Task<AccreditationChangeRequest?> GetDraftForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    );

    /// <summary>
    /// RA-495: the request holding the add-ORS item whose Case Management work item this is, if any. Only site
    /// items are sent to Case Management, so only they are searched. With a session, read in its transaction.
    /// </summary>
    Task<AccreditationChangeRequest?> GetByCaseManagementWorkItemIdAsync(
        Guid workItemId,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    );

    /// <summary>False when another InProgress request of the same kind (RA-497) already exists for the registration.</summary>
    Task<bool> InsertAsync(AccreditationChangeRequest request, CancellationToken ct = default);

    /// <summary>
    /// Replaces the request if nobody else changed it since it was read (optimistic
    /// concurrency on <see cref="AccreditationChangeRequest.Version"/>); false otherwise. RA-495: with a session,
    /// written in its transaction, so it commits or rolls back with the other writes there.
    /// </summary>
    Task<bool> UpdateAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    );

    /// <summary>Deletes an InProgress request at the version read; false otherwise.</summary>
    Task<bool> DeleteDraftAsync(AccreditationChangeRequest request, CancellationToken ct = default);
}

public class ChangeRequestPersistence
    : MongoService<AccreditationChangeRequest>,
        IChangeRequestPersistence
{
    internal const string CollectionName = "accreditationChangeRequests";
    internal const string OneDraftIndexName = "one_in_progress_request_per_registration_and_kind";

    /// <summary>RA-497: the one-draft index before it was keyed by change kind.</summary>
    internal const string PreRa497OneDraftIndexName = "one_in_progress_request_per_registration";

    /// <summary>RA-659: the one-draft index before it moved from the accreditation to the registration.</summary>
    internal const string ObsoleteOneDraftIndexName = "one_in_progress_request_per_accreditation";

    public ChangeRequestPersistence(
        IMongoDbClientFactory connectionFactory,
        ILoggerFactory loggerFactory
    )
        : base(connectionFactory, CollectionName, loggerFactory)
    {
        DropObsoleteIndex(ObsoleteOneDraftIndexName);
        DropObsoleteIndex(PreRa497OneDraftIndexName);
    }

    // RA-659: the per-accreditation index would go on refusing a second draft per accreditation, which the registration's
    // one draft already prevents, so it is dropped rather than left to drift. RA-497: the per-registration index would go
    // on refusing a tonnage draft beside an ORS draft, which the kind-keyed index allows, so it goes too; its key differs
    // from the new index's, so the reconcile would leave it. Absent on a new database. A failure is logged, not thrown,
    // as the index reconcile does, so startup never fails on it.
    private void DropObsoleteIndex(string indexName)
    {
        try
        {
            var names = Collection.Indexes.List().ToList().Select(index => index["name"].AsString);
            if (!names.Contains(indexName))
                return;
            Collection.Indexes.DropOne(indexName);
            Logger.LogInformation(
                "Dropped the obsolete {IndexName} index on {Collection}",
                indexName,
                CollectionName
            );
        }
        catch (MongoException ex)
        {
            Logger.LogWarning(ex, "Could not drop the obsolete {IndexName} index", indexName);
        }
    }

    private static FilterDefinitionBuilder<AccreditationChangeRequest> Filter =>
        Builders<AccreditationChangeRequest>.Filter;

    private static FilterDefinition<AccreditationChangeRequest> ForAccreditation(
        string organisationId,
        string applicationId
    ) =>
        Filter.Eq(r => r.OrganisationId, organisationId)
        & Filter.Eq(r => r.ApplicationId, applicationId);

    public async Task<AccreditationChangeRequest?> GetDraftAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    ) =>
        await Collection
            .Find(
                ForAccreditation(organisationId, applicationId)
                    & Filter.Eq(r => r.Status, ChangeRequestStatus.InProgress)
            )
            .FirstOrDefaultAsync(ct);

    public Task<List<AccreditationChangeRequest>> ListAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    ) =>
        Collection
            .Find(ForAccreditation(organisationId, applicationId))
            .SortByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

    private static FilterDefinition<AccreditationChangeRequest> ForRegistration(
        string organisationId,
        string registrationId,
        MaterialType materialType
    ) =>
        Filter.Eq(r => r.OrganisationId, organisationId)
        & Filter.Eq(r => r.RegistrationId, registrationId)
        & Filter.Eq(r => r.MaterialType, materialType);

    public Task<List<AccreditationChangeRequest>> ListForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    ) =>
        Collection
            .Find(ForRegistration(organisationId, registrationId, materialType))
            .SortByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

    public async Task<AccreditationChangeRequest?> GetDraftForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    ) =>
        await Collection
            .Find(
                ForRegistration(organisationId, registrationId, materialType)
                    & Filter.Eq(r => r.Status, ChangeRequestStatus.InProgress)
                    // RA-497: the ORS draft; a tonnage band upgrade's is found among the registration's requests.
                    & Filter.Eq(r => r.TonnageBandUpgrade, null)
            )
            .FirstOrDefaultAsync(ct);

    public async Task<AccreditationChangeRequest?> GetByCaseManagementWorkItemIdAsync(
        Guid workItemId,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    )
    {
        // RA-497 T6: a site's work item, or a tonnage band upgrade's.
        var filter =
            Filter.ElemMatch(r => r.Sites, s => s.CaseManagementWorkItemId == workItemId)
            | Filter.Eq(r => r.TonnageBandUpgrade!.CaseManagementWorkItemId, workItemId);
        var find = session is null ? Collection.Find(filter) : Collection.Find(session, filter);
        return await find.FirstOrDefaultAsync(ct);
    }

    public async Task<bool> InsertAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default
    )
    {
        try
        {
            await Collection.InsertOneAsync(request, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException ex)
            when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<bool> UpdateAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    )
    {
        var readVersion = request.Version;
        request.Version = readVersion + 1;
        request.UpdatedAt = DateTime.UtcNow;
        var filter =
            Filter.Eq(r => r.RequestId, request.RequestId) & Filter.Eq(r => r.Version, readVersion);
        try
        {
            var result = session is null
                ? await Collection.ReplaceOneAsync(filter, request, cancellationToken: ct)
                : await Collection.ReplaceOneAsync(session, filter, request, cancellationToken: ct);
            if (result.MatchedCount == 1)
                return true;
        }
        catch (MongoWriteException ex)
            when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Reopening a request as InProgress when another draft exists breaks the one-draft rule:
            // refused, like a lost version check.
            return Refused(request, readVersion);
        }
        return Refused(request, readVersion);
    }

    private static bool Refused(AccreditationChangeRequest request, long readVersion)
    {
        request.Version = readVersion;
        return false;
    }

    public async Task<bool> DeleteDraftAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default
    )
    {
        var result = await Collection.DeleteOneAsync(
            Filter.Eq(r => r.RequestId, request.RequestId)
                & Filter.Eq(r => r.Version, request.Version)
                & Filter.Eq(r => r.Status, ChangeRequestStatus.InProgress),
            ct
        );
        return result.DeletedCount == 1;
    }

    protected override List<CreateIndexModel<AccreditationChangeRequest>> DefineIndexes(
        IndexKeysDefinitionBuilder<AccreditationChangeRequest> builder
    ) =>
        [
            // At most one draft per registration and material: "Add another request" (AC10) adds a change to the
            // same draft rather than opening a second one, so one declaration and one charge cover every change the
            // operator is making. RA-659: the draft is the registration's, whatever accreditation (if any) its items
            // belong to, so registration-only and accreditation items share it. Every draft has stored its
            // registration id since RA-492, so moving the index needs no data migration. A legacy draft without one
            // is outside the index: a partial index can only select a present value.
            // RA-497: keyed by change kind too, so the registration has one ORS draft and one tonnage band upgrade draft,
            // which never share a request. The kind is the tonnage item's change type: absent (null) on every ORS request,
            // stored or new, so ORS drafts collide with each other as before and need no data migration.
            new(
                builder
                    .Ascending(r => r.OrganisationId)
                    .Ascending(r => r.RegistrationId)
                    .Ascending(r => r.MaterialType)
                    .Ascending(r => r.TonnageBandUpgrade!.ChangeType),
                new CreateIndexOptions<AccreditationChangeRequest>
                {
                    Name = OneDraftIndexName,
                    Unique = true,
                    PartialFilterExpression =
                        Filter.Eq(r => r.Status, ChangeRequestStatus.InProgress)
                        & VersionedIndexes.StringPresent<AccreditationChangeRequest>(r => r.RegistrationId),
                }
            ),
            new(
                builder
                    .Ascending(r => r.OrganisationId)
                    .Ascending(r => r.ApplicationId)
                    .Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "by_accreditation_newest_first" }
            ),
            new(
                builder
                    .Ascending(r => r.OrganisationId)
                    .Ascending(r => r.RegistrationId)
                    .Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "by_registration_newest_first" }
            ),
            // RA-495: Case Management's status pushes find an item by its work item id. Not unique: items not yet
            // submitted, or reopened, hold none, and a multikey unique index would make those collide.
            new(
                builder.Ascending("sites.caseManagementWorkItemId"),
                new CreateIndexOptions { Name = "by_site_case_management_work_item" }
            ),
            // RA-497 T6: and a tonnage band upgrade's item by its own.
            new(
                builder.Ascending("tonnageBandUpgrade.caseManagementWorkItemId"),
                new CreateIndexOptions { Name = "by_tonnage_case_management_work_item" }
            ),
        ];
}
