using System.Linq.Expressions;
using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

public class AccreditationApplicationPersistence(
    IMongoDbClientFactory connectionFactory,
    ILoggerFactory loggerFactory,
    string collectionName
)
    : MongoService<AccreditationApplicationModel>(
        connectionFactory,
        collectionName,
        loggerFactory
    ),
        IAccreditationApplicationPersistence,
        ILegacyApplicationSearch,
        ILegacyApplicationRead
{
    /// <summary>
    /// The container uses this constructor (the legacy collection).
    /// The three-argument form is for RA-706's staging copies.
    /// </summary>
    public AccreditationApplicationPersistence(
        IMongoDbClientFactory connectionFactory,
        ILoggerFactory loggerFactory
    ) : this(connectionFactory, loggerFactory, DomainModelCollections.LegacyApplications)
    {
    }

    public async Task<AccreditationApplicationModel?> CreateAsync(
        AccreditationApplicationModel application
    )
    {
        try
        {
            await Collection.InsertOneAsync(application);
            return application;
        }
        catch (Exception e)
        {
            Logger.LogError(
                e,
                "Failed to insert accreditation application for org={OrganisationId}",
                application.OrganisationId
            );
            return null;
        }
    }

    public async Task UpsertAsync(AccreditationApplicationModel application) =>
        await Collection.ReplaceOneAsync(
            a => a.Id == application.Id,
            application,
            new ReplaceOptions { IsUpsert = true }
        );

    public async Task<long> DeleteManyAsync(IEnumerable<ObjectId> ids)
    {
        var idList = ids.ToList();
        var result = await Collection.DeleteManyAsync(a => idList.Contains(a.Id!.Value));
        return result.DeletedCount;
    }

    // RA-516: sorted server-side (CreatedAt desc, Id desc tiebreak) so callers no longer need to
    // re-sort in memory - backed by the compound index in DefineIndexes below. An unindexed Mongo
    // sort throws once the result set exceeds the 32MB in-memory sort limit, which is why this was
    // previously left unsorted and every caller sorted client-side instead (see the removed
    // AccreditationApplicationOrdering.NewestFirst() production usage).
    private static readonly SortDefinition<AccreditationApplicationModel> NewestFirstSort =
        Builders<AccreditationApplicationModel>
            .Sort.Descending(a => a.CreatedAt)
            .Descending(a => a.Id);

    public async Task<IEnumerable<AccreditationApplicationModel>> GetByOrganisationAsync(
        string organisationId
    )
    {
        return await Collection
            .Find(a => a.OrganisationId == organisationId)
            .Sort(NewestFirstSort)
            .ToListAsync();
    }

    public async Task<AccreditationApplicationModel?> GetLiveByRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        IClientSessionHandle? session = null
    )
    {
        var filter = Builders<AccreditationApplicationModel>.Filter.And(
            Builders<AccreditationApplicationModel>.Filter.Eq(
                a => a.OrganisationId,
                organisationId
            ),
            Builders<AccreditationApplicationModel>.Filter.Eq(
                a => a.RegistrationId,
                registrationId
            ),
            Builders<AccreditationApplicationModel>.Filter.Eq(a => a.MaterialType, materialType),
            Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Year, year),
            Builders<AccreditationApplicationModel>.Filter.Nin(
                a => a.ApplicationStatus,
                ApplicationStatusExtensions.NotLive
            )
        );

        return await Find(filter, session).Sort(NewestFirstSort).Limit(1).FirstOrDefaultAsync();
    }

    // RA-690: no dedicated index. The OrganisationId+MaterialType+Year compound index below
    // narrows this to one organisation's applications for one material, a handful of documents,
    // so the remaining filter and the sort run over almost nothing.
    public Task<AccreditationApplicationModel?> GetLatestPreviousAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        return LatestPreviousApprovalAsync(
            organisationId,
            registrationId,
            materialType,
            beforeYear,
            filters.And(
                filters.Ne(a => a.AccreditationReference, null),
                filters.Ne(a => a.AccreditationReference, string.Empty)
            )
        );
    }

    public Task<AccreditationApplicationModel?> GetLatestPreviousApprovalAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    ) =>
        LatestPreviousApprovalAsync(
            organisationId,
            registrationId,
            materialType,
            beforeYear,
            Builders<AccreditationApplicationModel>.Filter.Empty
        );

    private async Task<AccreditationApplicationModel?> LatestPreviousApprovalAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear,
        FilterDefinition<AccreditationApplicationModel> referenceFilter
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var filter = filters.And(
            filters.Eq(a => a.OrganisationId, organisationId),
            filters.Eq(a => a.RegistrationId, registrationId),
            filters.Eq(a => a.MaterialType, materialType),
            filters.Lt(a => a.Year, beforeYear),
            filters.Eq(a => a.ApplicationStatus, ApplicationStatus.Approved),
            referenceFilter
        );

        return await Collection
            .Find(filter)
            .SortByDescending(a => a.Year)
            .ThenByDescending(a => a.DateLastEdited)
            .Limit(1)
            .FirstOrDefaultAsync();
    }

    // RA-690: no index yet, so this scans the collection. It runs on approval only (RA-783: once
    // per draw and once more after the save, almost always twice in all), not per read, so the
    // scan is acceptable for now. There's no unique index on AccreditationReference: a withdrawn
    // application keeps its number when its renewal is issued it again.
    public async Task<
        IReadOnlyList<AccreditationReferenceHolder>
    > GetOtherAccreditationReferenceHoldersAsync(
        string accreditationReference,
        ObjectId applicationId
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var filter = filters.And(
            filters.Eq(a => a.AccreditationReference, accreditationReference),
            filters.Ne(a => a.Id, applicationId)
        );

        return await Collection
            .Find(filter)
            .Project(a => new AccreditationReferenceHolder(a.Id!.Value, a.ApplicationStatus))
            .ToListAsync();
    }

    public async Task<IReadOnlyList<string>> GetOrsIdsByRegistrationAsync(
        string registrationId,
        IClientSessionHandle? session = null
    ) =>
        (await GetSitesByRegistrationAsync(registrationId, session))
            .Select(s => s.OrsId)
            .OfType<string>()
            .ToList();

    public Task<IReadOnlyList<AccreditationApplicationModel>> GetByRegistrationReferenceAsync(
        string registrationNumber,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationNumber);
        return GetByRegistrationReferenceCoreAsync(registrationNumber, session, cancellationToken);
    }

    private async Task<IReadOnlyList<AccreditationApplicationModel>> GetByRegistrationReferenceCoreAsync(
        string registrationNumber,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    ) =>
        await Find(
                Builders<AccreditationApplicationModel>.Filter.Eq(a => a.RegistrationReference, registrationNumber),
                session
            )
            .SortBy(a => a.Year)
            .ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);

    // RA-603: every interim site, withdrawn ones included - their numbers stay claimed for as
    // long as the record does, which under AC05 is permanently.
    public async Task<IReadOnlyList<string>> GetInterimSiteNumbersByRegistrationAsync(
        string registrationId,
        IClientSessionHandle? session = null
    ) =>
        (await GetSitesByRegistrationAsync(registrationId, session))
            .SelectMany(InterimSiteSync.All)
            .Select(i => i.SiteNumber)
            .OfType<string>()
            .ToList();

    // The overseas sites of every application under a registration - the allocation scope for
    // both ORS ids and interim site numbers. Projects to the overseas-sites section alone, since
    // this runs on every attempt of every add and the rest of the document is never read.
    private async Task<List<OverseasSiteModel>> GetSitesByRegistrationAsync(
        string registrationId,
        IClientSessionHandle? session
    )
    {
        var sections = await Find(
                Builders<AccreditationApplicationModel>.Filter.Eq(
                    a => a.RegistrationId,
                    registrationId
                ),
                session
            )
            .Project(a => a.OverseasSites)
            .ToListAsync();
        return sections.SelectMany(o => o?.Sites ?? []).ToList();
    }

    public async Task<AccreditationApplicationModel?> GetGrantedAccreditationAsync(
        int orgId,
        string registrationNumber,
        int year,
        int firstYear,
        TimeSpan? maxTime = null
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var filter = filters.And(
            filters.Eq(a => a.OrgId, orgId),
            filters.Eq(a => a.RegistrationReference, registrationNumber),
            filters.Eq(a => a.Year, year),
            filters.Gte(a => a.Year, firstYear),
            filters.Eq(a => a.ApplicationStatus, ApplicationStatus.Approved),
            HasReference(a => a.AccreditationReference)
        );

        return await Collection
            .Find(filter, new FindOptions { MaxTime = maxTime })
            .SortByDescending(a => a.DateLastEdited)
            .FirstOrDefaultAsync();
    }

    public async Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAndRegistrationNumberAsync(
        int orgId,
        string registrationNumber,
        int firstYear,
        TimeSpan? maxTime = null
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var filter = filters.And(
            filters.Eq(a => a.OrgId, orgId),
            filters.Eq(a => a.RegistrationReference, registrationNumber),
            filters.Gte(a => a.Year, firstYear)
        );

        return await Collection
            .Find(filter, new FindOptions { MaxTime = maxTime })
            .SortBy(a => a.Year)
            .ThenBy(a => a.Id)
            .ToListAsync();
    }

    public async Task<(
        IReadOnlyList<AccreditationApplicationModel> Items,
        long Total
    )> SearchGrantedAccreditationsAsync(
        GrantedAccreditationFilter filter,
        int firstYear,
        int skip,
        int limit,
        TimeSpan? maxTime = null
    )
    {
        var granted = GrantedAccreditations(filter, firstYear);
        if (granted is null)
            return ([], 0);

        var total = await Collection.CountDocumentsAsync(
            granted,
            new CountOptions { MaxTime = maxTime }
        );
        var items = await Collection
            .Find(granted, new FindOptions { MaxTime = maxTime })
            .SortBy(a => a.AccreditationReference)
            .ThenBy(a => a.Id)
            .Skip(skip)
            .Limit(limit)
            .ToListAsync();
        return (items, total);
    }

    public async Task<IReadOnlyList<AccreditationApplicationModel>> FetchGrantedAccreditationsAsync(
        GrantedAccreditationFilter filter,
        int firstYear,
        ObjectId? after,
        int limit,
        TimeSpan? maxTime = null
    )
    {
        var granted = GrantedAccreditations(filter, firstYear);
        if (granted is null)
            return [];

        if (after is not null)
            granted &= Builders<AccreditationApplicationModel>.Filter.Gt(a => a.Id, after);

        return await Collection
            .Find(granted, new FindOptions { MaxTime = maxTime })
            .SortBy(a => a.Id)
            .Limit(limit)
            .ToListAsync();
    }

    // What search and fetch serve; null when the filter can match nothing.
    private static FilterDefinition<AccreditationApplicationModel>? GrantedAccreditations(
        GrantedAccreditationFilter filter,
        int firstYear
    )
    {
        // RA-702: every accreditation served today is approved, and nothing yet records a suspension
        // or cancellation, so a search for any other status finds none. When a source for them lands,
        // this is where the status filter becomes a real query.
        if (filter.Statuses is not null && !filter.Statuses.Contains("approved"))
            return null;

        var filters = Builders<AccreditationApplicationModel>.Filter;
        var granted = filters.And(
            filters.Ne(a => a.OrgId, null),
            filters.Gte(a => a.Year, firstYear),
            filters.Eq(a => a.ApplicationStatus, ApplicationStatus.Approved),
            HasReference(a => a.AccreditationReference),
            HasReference(a => a.RegistrationReference)
        );
        if (filter.Year is not null)
            granted = filters.And(granted, filters.Eq(a => a.Year, filter.Year.Value));
        // Both are covered by the (OrgId, RegistrationReference, Year) index.
        if (filter.OrganisationNumber is not null)
            granted = filters.And(
                granted,
                filters.Eq(a => a.OrgId, filter.OrganisationNumber.Value)
            );
        if (filter.RegistrationNumber is not null)
            granted = filters.And(
                granted,
                filters.Eq(a => a.RegistrationReference, filter.RegistrationNumber)
            );

        return granted;
    }

    public async Task<(
        IReadOnlyList<AccreditationApplicationModel> Items,
        long Total
    )> SearchLegacyApplicationsAsync(
        LegacyApplicationSearchCriteria search,
        long skip,
        int limit,
        TimeSpan? maxTime = null,
        CancellationToken cancellationToken = default
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var filter = filters.Empty;

        if (!string.IsNullOrEmpty(search.Text))
            filter &= TextMatches(search.Text, search.Fields);
        if (search.Statuses is { Count: > 0 })
            filter &= filters.In(a => a.ApplicationStatus, search.Statuses);
        if (search.Year is not null)
            filter &= filters.Eq(a => a.Year, search.Year.Value);

        var total = await Collection.CountDocumentsAsync(
            filter,
            new CountOptions { MaxTime = maxTime },
            cancellationToken
        );
        // A page beyond what Mongo can skip is past the last page, so it is empty.
        if (skip > int.MaxValue)
            return ([], total);

        var items = await Collection
            .Find(filter, new FindOptions { MaxTime = maxTime })
            .SortByDescending(a => a.UpdatedAt)
            .ThenByDescending(a => a.Id)
            .Skip((int)skip)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return (items, total);
    }

    // The applications collection as raw documents, for the admin reads that must see what is
    // stored rather than what the model makes of it.
    private IMongoCollection<BsonDocument> RawCollection =>
        Collection.Database.GetCollection<BsonDocument>(Collection.CollectionNamespace.CollectionName);

    public async Task<BsonDocument?> GetLegacyApplicationAsync(
        string reference,
        TimeSpan? maxTime = null,
        CancellationToken cancellationToken = default
    )
    {
        // An _id for an application that has no reference yet (a draft); the application
        // reference otherwise. References look like AP27EA500500ABPL (management-be's
        // ApplicationReferenceGenerator), so they can't be taken for an _id.
        var filter = ObjectId.TryParse(reference, out var id)
            ? new BsonDocument("_id", id)
            : new BsonDocument(ElementName(nameof(AccreditationApplicationModel.ApplicationReference)), reference);

        // Raw, not through the model: the class map ignores elements it doesn't know, and the admin
        // view is for seeing the document as it is.
        return await RawCollection.Find(filter, new FindOptions { MaxTime = maxTime })
            .Limit(1)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LegacyApplicationStatus>> GetLegacyApplicationStatusesAsync(
        IReadOnlyCollection<Guid> workItemIds,
        TimeSpan? maxTime = null,
        CancellationToken cancellationToken = default
    )
    {
        var linkElement = ElementName(nameof(AccreditationApplicationModel.CaseManagementWorkItemId));
        var statusElement = ElementName(nameof(AccreditationApplicationModel.ApplicationStatus));
        // Raw, so a document with no status is seen as such: read through the model it would
        // silently become the model's default, Saved.
        // Standard (BinData subtype 4) is the only representation the link is ever stored in: its one
        // writer is the model's [BsonGuidRepresentation(GuidRepresentation.Standard)]
        // (AccreditationApplicationModel.CaseManagementWorkItemId, set at submit), with no global
        // GuidSerializer and no script or migration writing the element. The attribute came three
        // days after the field (0ccd1c7 after bab2388), and in between the 3.x driver refused to write
        // an unannotated Guid at all, so no legacy (subtype 3) link was ever stored.
        var filter = new BsonDocument(
            linkElement,
            new BsonDocument(
                "$in",
                new BsonArray(workItemIds.Select(id => new BsonBinaryData(id, GuidRepresentation.Standard)))
            )
        );
        var projection = new BsonDocument { { "_id", 1 }, { linkElement, 1 }, { statusElement, 1 } };
        var documents = await RawCollection.Find(filter, new FindOptions { MaxTime = maxTime })
            .Project(projection)
            .ToListAsync(cancellationToken);

        var statuses = documents.Select(document => ReadStatus(document, linkElement, statusElement)).ToList();
        // The unique index on the link means this can't happen; if it ever does, neither is "the" one.
        var shared = statuses.GroupBy(s => s.WorkItemId).FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
        {
            throw new LegacyApplicationStatusUnreadableException(
                shared.Key,
                shared.Last().ApplicationId,
                $"another application ({shared.First().ApplicationId}) is linked to the same work item"
            );
        }

        return statuses;
    }

    // The status as the model reads it (so a status stored as a number reads as it does everywhere
    // else), but only when one is stored, and only when it is one of the enum's values.
    private static LegacyApplicationStatus ReadStatus(BsonDocument document, string linkElement, string statusElement)
    {
        var applicationId = document["_id"].AsObjectId;
        var workItemId = document[linkElement].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard);
        if (!document.Contains(statusElement) || document[statusElement].IsBsonNull)
            throw new LegacyApplicationStatusUnreadableException(workItemId, applicationId, "it has no applicationStatus");

        ApplicationStatus status;
        try
        {
            status = BsonSerializer.Deserialize<AccreditationApplicationModel>(document).ApplicationStatus;
        }
        catch (Exception ex) when (ex is FormatException or BsonException)
        {
            throw new LegacyApplicationStatusUnreadableException(
                workItemId,
                applicationId,
                "its applicationStatus is not an ApplicationStatus",
                ex
            );
        }

        if (!Enum.IsDefined(status))
        {
            throw new LegacyApplicationStatusUnreadableException(
                workItemId,
                applicationId,
                "its applicationStatus is not an ApplicationStatus"
            );
        }

        return new LegacyApplicationStatus(workItemId, applicationId, status);
    }

    // The element a model property is stored under, from the class map, so a raw filter follows the
    // naming convention the typed filters follow. Looked up when called, never in a static field, so
    // it can't freeze the class map before the convention is registered.
    private static string ElementName(string property) =>
        BsonClassMap.LookupClassMap(typeof(AccreditationApplicationModel)).GetMemberMap(property).ElementName;

    // The text as a literal (every regex metacharacter escaped), anywhere in the field, ignoring
    // case. OrgId is stored as a number, so it is turned into text on the server to be matched.
    private static FilterDefinition<AccreditationApplicationModel> TextMatches(
        string text,
        IReadOnlyCollection<LegacyApplicationSearchField>? fields
    )
    {
        // The $expr needs OrgId's element name, as stored.
        var orgIdElement = ElementName(nameof(AccreditationApplicationModel.OrgId));
        var pattern = Regex.Escape(text);
        var regex = new BsonRegularExpression(pattern, "i");
        var searched = fields is { Count: > 0 } ? fields : Enum.GetValues<LegacyApplicationSearchField>();
        var filters = Builders<AccreditationApplicationModel>.Filter;

        return filters.Or(
            searched
                .Distinct()
                .Select(field =>
                    field switch
                    {
                        LegacyApplicationSearchField.AccreditationNumber => filters.Regex(
                            a => a.AccreditationReference,
                            regex
                        ),
                        LegacyApplicationSearchField.RegistrationNumber => filters.Regex(
                            a => a.RegistrationReference,
                            regex
                        ),
                        LegacyApplicationSearchField.OrganisationName => filters.Regex(
                            a => a.OrganisationName,
                            regex
                        ),
                        LegacyApplicationSearchField.OrganisationNumber =>
                            new BsonDocumentFilterDefinition<AccreditationApplicationModel>(
                                new BsonDocument(
                                    "$expr",
                                    new BsonDocument(
                                        "$regexMatch",
                                        new BsonDocument
                                        {
                                            {
                                                "input",
                                                new BsonDocument(
                                                    "$toString",
                                                    new BsonDocument(
                                                        "$ifNull",
                                                        new BsonArray { $"${orgIdElement}", "" }
                                                    )
                                                )
                                            },
                                            { "regex", pattern },
                                            { "options", "i" },
                                        }
                                    )
                                )
                            ),
                        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
                    }
                )
        );
    }

    public async Task<UnservableApprovedCounts> CountUnservableApprovedAsync(
        int firstYear,
        CancellationToken cancellationToken = default
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        var approved = filters.And(
            filters.Eq(a => a.ApplicationStatus, ApplicationStatus.Approved),
            filters.Gte(a => a.Year, firstYear)
        );

        // One count per reason. A daily check, so three round trips are cheaper than a facet
        // pipeline that would have to be kept in step with the filters the API serves by.
        async Task<int> Count(FilterDefinition<AccreditationApplicationModel> reason) =>
            (int)
                await Collection.CountDocumentsAsync(
                    filters.And(approved, reason),
                    cancellationToken: cancellationToken
                );

        return new UnservableApprovedCounts(
            await Count(filters.Eq(a => a.OrgId, null)),
            await Count(IsBlank(a => a.RegistrationReference)),
            await Count(IsBlank(a => a.AccreditationReference))
        );
    }

    // RA-651: a reference is missing when it is null, empty or only whitespace. This is the one
    // rule the API's search, its lookup and the count of what it cannot serve all share, and it is
    // the same one AccreditationApiMapper applies when it drops a record.
    private static readonly BsonRegularExpression BlankPattern = new("^\\s*$");

    private static FilterDefinition<AccreditationApplicationModel> IsBlank(
        Expression<Func<AccreditationApplicationModel, string?>> reference
    )
    {
        var filters = Builders<AccreditationApplicationModel>.Filter;
        return filters.Or(
            filters.Eq(reference, null),
            filters.Regex(
                new ExpressionFieldDefinition<AccreditationApplicationModel, string?>(reference),
                BlankPattern
            )
        );
    }

    private static FilterDefinition<AccreditationApplicationModel> HasReference(
        Expression<Func<AccreditationApplicationModel, string?>> reference
    ) => Builders<AccreditationApplicationModel>.Filter.Not(IsBlank(reference));

    public async Task<AccreditationApplicationModel?> GetByIdAsync(
        string organisationId,
        string applicationId,
        IClientSessionHandle? session = null
    )
    {
        if (!ObjectId.TryParse(applicationId, out var objectId))
            return null;

        return await Find(
                Builders<AccreditationApplicationModel>.Filter.Where(a =>
                    a.OrganisationId == organisationId && a.Id == objectId
                ),
                session
            )
            .FirstOrDefaultAsync();
    }

    public async Task<AccreditationApplicationModel?> GetByObjectIdAsync(
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    ) =>
        await Find(
                Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Id, applicationId),
                session
            )
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<AccreditationApplicationModel?> GetNewestForOrganisationAsync(
        string organisationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    ) =>
        await Find(
                Builders<AccreditationApplicationModel>.Filter.Eq(
                    a => a.OrganisationId,
                    organisationId
                ),
                session
            )
            .SortByDescending(a => a.UpdatedAt)
            .ThenByDescending(a => a.Id)
            .Limit(1)
            .Project<AccreditationApplicationModel>(
                Builders<AccreditationApplicationModel>
                    .Projection.Include(a => a.OrganisationId)
                    .Include(a => a.OrganisationName)
                    .Include(a => a.OrgId)
                    .Include(a => a.CompaniesHouseNumber)
                    .Include(a => a.CompanyRegisteredAddress)
                    .Include(a => a.CompanyRegisterAddressPostcode)
                    .Include(a => a.IsUkRegisteredAddress)
                    .Include(a => a.SubmitterContactDetails)
            )
            .FirstOrDefaultAsync(cancellationToken);

    // Filters on OrganisationId as well as RegistrationId so the read uses the OrganisationId index:
    // RegistrationId has none of its own.
    public async Task<IReadOnlyList<AccreditationApplicationModel>> GetRegistrationGroupAsync(
        string organisationId,
        string registrationId,
        int limit,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<AccreditationApplicationModel>.Filter;
        return await Find(
                filter.Eq(a => a.OrganisationId, organisationId)
                    & filter.Eq(a => a.RegistrationId, registrationId),
                session
            )
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<AccreditationApplicationModel?> GetByCaseManagementWorkItemIdAsync(
        Guid workItemId,
        IClientSessionHandle? session = null
    )
    {
        return await Find(
                Builders<AccreditationApplicationModel>.Filter.Eq(
                    a => a.CaseManagementWorkItemId,
                    workItemId
                ),
                session
            )
            .FirstOrDefaultAsync();
    }

    public async Task<
        IReadOnlyList<AccreditationApplicationModel>
    > GetByAccreditationReferenceAsync(
        string accreditationReference,
        CancellationToken cancellationToken = default
    ) =>
        await Collection
            .Find(a => a.AccreditationReference == accreditationReference)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAndYearAsync(
        int orgId,
        int year,
        CancellationToken cancellationToken = default
    ) =>
        await Collection
            .Find(a => a.OrgId == orgId && a.Year == year)
            .SortBy(a => a.Id)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAsync(
        int orgId,
        CancellationToken cancellationToken = default
    ) =>
        await Collection.Find(a => a.OrgId == orgId).SortBy(a => a.Id).ToListAsync(cancellationToken);

    public async Task<
        IReadOnlyList<AccreditationApplicationModel>
    > GetByRegistrationReferencesAndYearAsync(
        IReadOnlyCollection<string> registrationReferences,
        int year,
        CancellationToken cancellationToken = default
    ) =>
        await Collection
            .Find(
                Builders<AccreditationApplicationModel>.Filter.In(
                    a => a.RegistrationReference,
                    registrationReferences
                ) & Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Year, year)
            )
            .SortBy(a => a.Id)
            .ToListAsync(cancellationToken);

    public async Task<
        IReadOnlyList<AccreditationApplicationModel>
    > GetCreatedBeforeWithOverseasSitesAsync(
        DateTime createdBefore,
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<AccreditationApplicationModel>.Filter;
        return await Collection
            .Find(
                filter.Lt(a => a.CreatedAt, createdBefore)
                    & filter.SizeGt(a => a.OverseasSites!.Sites, 0)
            )
            .SortBy(a => a.Id)
            .ToListAsync(cancellationToken);
    }

    public Task<AccreditationApplicationModel?> UpdateAsync(
        AccreditationApplicationModel application,
        IClientSessionHandle? session = null
    )
    {
        if (application.Id is null)
            return Task.FromResult<AccreditationApplicationModel?>(null);

        var filter = Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Id, application.Id);
        return ReplaceIfMatchAsync(application, filter, session);
    }

    public Task<AccreditationApplicationModel?> UpdateIfOrsIdAbsentAsync(
        AccreditationApplicationModel application,
        string orsId,
        IClientSessionHandle? session = null
    ) => UpdateIfNoSiteMatchesAsync(application, s => s.OrsId == orsId, session);

    // RA-603: a site number lives on an interim site nested in an overseas site. The legacy
    // singular mirror is checked as well as the list, matching the scope read above
    // (InterimSiteSync.All) - a number held only by an un-normalised pre-RA-603 document is
    // still taken.
    public Task<AccreditationApplicationModel?> UpdateIfInterimSiteNumberAbsentAsync(
        AccreditationApplicationModel application,
        string siteNumber,
        IClientSessionHandle? session = null
    ) =>
        UpdateIfNoSiteMatchesAsync(
            application,
            s =>
                s.InterimSites.Any(i => i.SiteNumber == siteNumber)
                || (s.InterimSite != null && s.InterimSite.SiteNumber == siteNumber),
            session
        );

    // Shared by the two allocation guards above: persist only if no overseas site on the stored
    // document already claims the value - i.e. a concurrent writer has not taken it first.
    private Task<AccreditationApplicationModel?> UpdateIfNoSiteMatchesAsync(
        AccreditationApplicationModel application,
        Expression<Func<OverseasSiteModel, bool>> claimsValue,
        IClientSessionHandle? session
    )
    {
        if (application.Id is null)
            return Task.FromResult<AccreditationApplicationModel?>(null);

        var filter = Builders<AccreditationApplicationModel>.Filter.And(
            Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Id, application.Id),
            Builders<AccreditationApplicationModel>.Filter.Not(
                Builders<AccreditationApplicationModel>.Filter.ElemMatch(
                    a => a.OverseasSites!.Sites,
                    claimsValue
                )
            )
        );
        return ReplaceIfMatchAsync(application, filter, session);
    }

    // RA-482: shared by UpdateAsync and UpdateIfOrsIdAbsentAsync -- they differ only in the
    // filter (plain Id match vs. Id match plus an OrsId-absence guard), so the actual
    // stamp-then-replace-then-check-ModifiedCount body has exactly one implementation.
    //
    // RA-516: also guards against a lost update between two concurrent read-modify-write callers.
    // The filter additionally requires Version to still equal what the caller read; if a
    // concurrent writer already moved it on, this filter matches nothing, ModifiedCount is 0, and
    // - exactly like a not-found document today - the caller gets null back rather than silently
    // overwriting the other writer's change.
    //
    // Every AccreditationApplicationModel document written before this change has no "version"
    // field in storage at all (Mongo's equality filter never matches a genuinely absent field), so
    // an expected version of 0 - the in-memory default for both a brand-new document and one read
    // back from before this deploy - also accepts a document where the field is missing entirely.
    // That makes a document's first post-deploy update the point where "version" starts existing
    // in storage, with no separate backfill/migration step required.
    private async Task<AccreditationApplicationModel?> ReplaceIfMatchAsync(
        AccreditationApplicationModel application,
        FilterDefinition<AccreditationApplicationModel> filter,
        IClientSessionHandle? session
    )
    {
        var expectedVersion = application.Version;
        var versionedFilter = Builders<AccreditationApplicationModel>.Filter.And(
            filter,
            VersionFilter(expectedVersion)
        );

        application.UpdatedAt = DateTime.UtcNow;
        application.Version = expectedVersion + 1;
        var result = session is null
            ? await Collection.ReplaceOneAsync(versionedFilter, application)
            : await Collection.ReplaceOneAsync(session, versionedFilter, application);
        return result.ModifiedCount > 0 ? application : null;
    }

    // Shared by ReplaceIfMatchAsync above (its own expectedVersion is always the version it just
    // read) and by any UpdateFieldsAsync caller that wants the same RA-516 optimistic-concurrency
    // semantics as a guard filter (RA-794's IsNewSiteCorrectionMigration does). Every AccreditationApplicationModel document
    // written before RA-516 shipped has no "version" field in storage at all (Mongo's equality
    // filter never matches a genuinely absent field), so an expected version of 0 - the in-memory
    // default for both a brand-new document and one read back from before this deploy - also
    // accepts a document where the field is missing entirely.
    internal static FilterDefinition<AccreditationApplicationModel> VersionFilter(
        long expectedVersion
    ) =>
        expectedVersion == 0
            ? Builders<AccreditationApplicationModel>.Filter.Or(
                Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Version, 0L),
                Builders<AccreditationApplicationModel>.Filter.Exists(a => a.Version, false)
            )
            : Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Version, expectedVersion);

    // RA-519: the targeted-update counterpart to ReplaceIfMatchAsync above. Resubmit and Withdraw
    // both used to read-mutate-whole-document-replace, which raced with
    // StatusChangedFromCaseManagement's own read-mutate-whole-document-replace whenever
    // ManagementBe's synchronous push-back landed while one of those endpoints was still awaiting
    // its own outbound adapter call (RA-519 root cause) - two ReplaceOneAsync calls filtered only
    // by `_id` (or, after RA-516, `_id` + Version) each overwrite the *entire* document, so
    // whichever writer persists second wins outright and the first writer's fields are lost (or,
    // post-RA-516, the second writer's version filter no longer matches and it gets null back -
    // the 500 this fixes). A `$set`/`$push` update filtered only by `_id` only ever touches the
    // fields named in `update`, so two concurrent writers touching disjoint fields both survive
    // regardless of ordering.
    //
    // That guarantee is one-directional, not symmetric: it protects a targeted writer from being
    // clobbered by (or clobbering) a concurrent writer touching *different* fields. It does
    // nothing on its own to stop two callers racing to apply the *same* logical write twice - e.g.
    // two concurrent Resubmit requests, both reading ApplicationStatus == Queried before either
    // persists, both then $push-ing their own QuerySubmission. RA-516's plain Version filter can't
    // be reused as that guard either, since the very race this method exists to survive (the
    // Case Management service's own webhook write) also moves Version on - a Version-equality guard would
    // reject the legitimate second writer exactly as often as it rejects a genuine duplicate.
    // Callers that need to rule out a duplicate must pass a <paramref name="guardFilter"/> scoped
    // to whichever field(s) only a genuine rival writer (not the expected concurrent side-effect)
    // would have already changed - see Resubmit's and Withdraw's own call sites for the two
    // guards this repo currently needs. UpdatedAt and Version are stamped/incremented here so
    // every write path - whole-document replace or targeted update - keeps both current.
    public async Task<AccreditationApplicationModel?> UpdateFieldsAsync(
        ObjectId id,
        FilterDefinition<AccreditationApplicationModel>? guardFilter,
        UpdateDefinition<AccreditationApplicationModel> update,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default
    )
    {
        var idFilter = Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Id, id);
        var filter = guardFilter is null
            ? idFilter
            : Builders<AccreditationApplicationModel>.Filter.And(idFilter, guardFilter);
        var combinedUpdate = Builders<AccreditationApplicationModel>.Update.Combine(
            update,
            Builders<AccreditationApplicationModel>.Update.Set(a => a.UpdatedAt, DateTime.UtcNow),
            Builders<AccreditationApplicationModel>.Update.Inc(a => a.Version, 1L)
        );

        var options = new FindOneAndUpdateOptions<AccreditationApplicationModel>
        {
            ReturnDocument = ReturnDocument.After,
        };
        return session is null
            ? await Collection.FindOneAndUpdateAsync(
                filter,
                combinedUpdate,
                options,
                cancellationToken
            )
            : await Collection.FindOneAndUpdateAsync(
                session,
                filter,
                combinedUpdate,
                options,
                cancellationToken
            );
    }

    // B8: inside a dual-write transaction every read and write takes the session, so it sees the
    // transaction's own writes and rolls back with it. Outside one the session is null and nothing changes.
    private IFindFluent<AccreditationApplicationModel, AccreditationApplicationModel> Find(
        FilterDefinition<AccreditationApplicationModel> filter,
        IClientSessionHandle? session
    ) => session is null ? Collection.Find(filter) : Collection.Find(session, filter);

    public async Task StampDomainModelForeignKeysAsync(
        ObjectId applicationId,
        ObjectId registrationEntityId,
        IReadOnlyDictionary<string, ObjectId> overseasSiteEntityIds,
        ObjectId? accreditationEntityId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    )
    {
        var updates = new List<UpdateDefinition<AccreditationApplicationModel>>
        {
            Builders<AccreditationApplicationModel>.Update.Set(
                a => a.RegistrationEntityId,
                registrationEntityId
            ),
        };
        if (accreditationEntityId is not null)
        {
            updates.Add(
                Builders<AccreditationApplicationModel>.Update.Set(
                    a => a.AccreditationEntityId,
                    accreditationEntityId
                )
            );
        }
        var arrayFilters = new List<ArrayFilterDefinition>();
        // One array filter per site, named s0, s1, ... because an identifier must be a lowercase-led word.
        foreach (var (orsId, entityId) in overseasSiteEntityIds)
        {
            var name = $"s{arrayFilters.Count}";
            updates.Add(
                Builders<AccreditationApplicationModel>.Update.Set(
                    $"overseasSites.sites.$[{name}].overseasSiteEntityId",
                    entityId
                )
            );
            arrayFilters.Add(
                new BsonDocumentArrayFilterDefinition<BsonDocument>(
                    new BsonDocument($"{name}.orsId", orsId)
                )
            );
        }

        var result = await Collection.UpdateOneAsync(
            session,
            Builders<AccreditationApplicationModel>.Filter.Eq(a => a.Id, applicationId),
            Builders<AccreditationApplicationModel>.Update.Combine(updates),
            new UpdateOptions { ArrayFilters = arrayFilters },
            cancellationToken
        );
        if (result.MatchedCount == 0)
        {
            throw new InvalidOperationException(
                $"Application {applicationId} was not found to stamp its domain model foreign keys."
            );
        }
    }

    protected override List<CreateIndexModel<AccreditationApplicationModel>> DefineIndexes(
        IndexKeysDefinitionBuilder<AccreditationApplicationModel> builder
    )
    {
        return
        [
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.OrganisationId)
            ),
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.ApplicationStatus)
            ),
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.MaterialType)
            ),
            new CreateIndexModel<AccreditationApplicationModel>(builder.Ascending(a => a.Year)),
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.SourceReExAccreditationId)
            ),
            // Backs GetGrantedAccreditationAsync, called for every service client read of an
            // accreditation (organisation number, registration number and year), and
            // GetByOrgIdAndRegistrationNumberAsync, for a service client read of a registration.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Ascending(a => a.OrgId),
                    builder.Ascending(a => a.RegistrationReference),
                    builder.Ascending(a => a.Year)
                )
            ),
            // RA-702: backs the service client search's sort (accreditation number, then id) for a
            // search with no organisation, so the page is read in order from the index and not sorted
            // in memory. An organisation's own search is small and uses the index above.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Ascending(a => a.ApplicationStatus),
                    builder.Ascending(a => a.AccreditationReference),
                    builder.Ascending(a => a.Id)
                ),
                new CreateIndexOptions { Name = "granted_search_sort" }
            ),
            // RA-778: backs the service client fetch, which reads approved applications in id order.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Ascending(a => a.ApplicationStatus),
                    builder.Ascending(a => a.Id)
                ),
                new CreateIndexOptions { Name = "granted_fetch_sort" }
            ),
            // RA-740: backs the admin search's sort (most recently updated first, then id), so a
            // page of every application is read in order from the index, not sorted in memory.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Descending(a => a.UpdatedAt),
                    builder.Descending(a => a.Id)
                ),
                new CreateIndexOptions { Name = "admin_search_sort" }
            ),
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Ascending(a => a.OrganisationId),
                    builder.Ascending(a => a.MaterialType),
                    builder.Ascending(a => a.Year)
                )
            ),
            // RA-516: backs the server-side NewestFirstSort in GetByOrganisationAsync and
            // GetLiveByRegistrationAsync - without this, sorting by CreatedAt server-side would be
            // an unindexed sort, which Mongo refuses once the result set exceeds 32MB.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Combine(
                    builder.Ascending(a => a.OrganisationId),
                    builder.Descending(a => a.CreatedAt),
                    builder.Descending(a => a.Id)
                )
            ),
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.ApplicationReference),
                new CreateIndexOptions { Unique = true, Sparse = true }
            ),
            // RA-867: backs GetByRegistrationReferenceAsync, the ORS ID alignment's lookup of every year's
            // application by registration number alone. The (OrgId, RegistrationReference, Year) index
            // above cannot serve it, because the lookup has no organisation number.
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.RegistrationReference),
                new CreateIndexOptions { Name = "registration_reference" }
            ),
            // Backs GetByCaseManagementWorkItemIdAsync, called on every inbound Case Management
            // service query push —
            // without this the lookup is a full collection scan (RA-311 OBE-2).
            new CreateIndexModel<AccreditationApplicationModel>(
                builder.Ascending(a => a.CaseManagementWorkItemId),
                new CreateIndexOptions { Unique = true, Sparse = true }
            ),
        ];
    }
}
