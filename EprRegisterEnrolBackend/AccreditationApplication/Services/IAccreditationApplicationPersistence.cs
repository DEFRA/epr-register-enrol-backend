using EprRegisterEnrolBackend.AccreditationApplication.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

public interface IAccreditationApplicationPersistence
{
    Task<AccreditationApplicationModel?> CreateAsync(AccreditationApplicationModel application);

    // RA-646: insert-or-replace by Id, and remove by Id. Used by the test data seeder to put the
    // database into a known state and clear it again; not part of any request path.
    Task UpsertAsync(AccreditationApplicationModel application);

    Task<long> DeleteManyAsync(IEnumerable<ObjectId> ids);

    /// <summary>
    /// RA-516: sorted server-side, newest first (CreatedAt descending, then Id descending as a
    /// tiebreak) - backed by the OrganisationId+CreatedAt+Id compound index on
    /// AccreditationApplicationPersistence.DefineIndexes. Callers no longer need to re-sort.
    /// </summary>
    Task<IEnumerable<AccreditationApplicationModel>> GetByOrganisationAsync(string organisationId);

    /// <summary>
    /// RA-516: server-side equivalent of "GetByOrganisationAsync then filter by
    /// RegistrationId/MaterialType/Year, exclude Withdrawn and Rejected (RA-765), take the newest" -
    /// used by Seed's idempotency check. Returns null when nothing matches.
    /// </summary>
    Task<AccreditationApplicationModel?> GetLiveByRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// RA-690: the latest previous approved accreditation for the same registration. RA-783: its
    /// year decides whether approval is a continuous renewal (the year before, so its number is
    /// renewed) or a renewal after a break (an earlier year, so a new sequence that avoids its
    /// own). Matches the organisation, registration and material (not the glass process: a
    /// renewal keeps its number when the operator changes process, and takes this year's GR or
    /// GO), a year strictly before
    /// <paramref name="beforeYear"/>, status Approved and a non-empty accreditation reference.
    /// Highest year wins, then most recently edited, so a lapsed renewal (e.g. 2026 to 2028)
    /// still finds the 2026 accreditation, which makes it a renewal after a break. Runs
    /// server-side and returns at most one; null when nothing matches. Numbered approvals only:
    /// <see cref="GetLatestPreviousApprovalAsync"/> finds one with or without a number.
    /// </summary>
    Task<AccreditationApplicationModel?> GetLatestPreviousAccreditationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    );

    /// <summary>
    /// RA-928: as <see cref="GetLatestPreviousAccreditationAsync"/> (numbered approvals only),
    /// but any approval, whether or not it has an accreditation reference, so
    /// <see cref="ReaccreditationRule"/> can tell an approval made without one (before RA-927)
    /// from none.
    /// </summary>
    Task<AccreditationApplicationModel?> GetLatestPreviousApprovalAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int beforeYear
    );

    /// <summary>
    /// RA-690: every application other than <paramref name="applicationId"/> that holds
    /// <paramref name="accreditationReference"/>, in any organisation and any status, Withdrawn
    /// included. Guards an approval against issuing a reference already held elsewhere (see
    /// <see cref="AccreditationReferenceHolder.BlocksIssuing"/>). This is a read-then-write check,
    /// not a unique index.
    /// </summary>
    Task<IReadOnlyList<AccreditationReferenceHolder>> GetOtherAccreditationReferenceHoldersAsync(
        string accreditationReference,
        ObjectId applicationId
    );

    /// <summary>
    /// RA-516: server-side equivalent of "GetByOrganisationAsync then filter by RegistrationId
    /// then flatten every OverseasSites.Sites.OrsId" - used to scope OrsId generation across a
    /// registration's applications. Skips sites with a null OrsId.
    /// </summary>
    /// <summary>
    /// The granted accreditation for an organisation's registration in a year: the approved
    /// application, with an accreditation number, for the organisation (by its visible
    /// organisation number) and registration number, from <paramref name="firstYear"/> on. If more
    /// than one qualifies, the most recently edited. Read-only; this is what a service client such
    /// as ReEx is served.
    /// </summary>
    Task<AccreditationApplicationModel?> GetGrantedAccreditationAsync(
        int orgId,
        string registrationNumber,
        int year,
        int firstYear,
        TimeSpan? maxTime = null
    );

    /// <summary>
    /// A page of the granted accreditations across all organisations, optionally narrowed by year,
    /// organisation number, registration number and status (<paramref name="filter"/>), from
    /// <paramref name="firstYear"/> on, ordered by accreditation number. Granted means the
    /// same as <see cref="GetGrantedAccreditationAsync"/>, and the application must also carry an
    /// organisation number, since one without cannot be addressed by a service client. Also
    /// returns the total across all pages. Read-only.
    /// </summary>
    Task<(
        IReadOnlyList<AccreditationApplicationModel> Items,
        long Total
    )> SearchGrantedAccreditationsAsync(
        GrantedAccreditationFilter filter,
        int firstYear,
        int skip,
        int limit,
        TimeSpan? maxTime = null
    );

    /// <summary>
    /// RA-778: up to <paramref name="limit"/> granted accreditations, as
    /// <see cref="SearchGrantedAccreditationsAsync"/> selects them, in application id order, starting after
    /// <paramref name="after"/>. The order key never changes, so a walk returns each one at most once. Read-only.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> FetchGrantedAccreditationsAsync(
        GrantedAccreditationFilter filter,
        int firstYear,
        ObjectId? after,
        int limit,
        TimeSpan? maxTime = null
    );

    /// <summary>
    /// Every application, of any status, for an organisation's registration (by its visible
    /// organisation number and registration number), from <paramref name="firstYear"/> on, ordered
    /// by year. This backend holds no registration of its own, so these applications are the
    /// registration. Read-only.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAndRegistrationNumberAsync(
        int orgId,
        string registrationNumber,
        int firstYear,
        TimeSpan? maxTime = null
    );

    /// <summary>
    /// How many approved applications from <paramref name="firstYear"/> on cannot be served by the
    /// accreditation API, by reason: no organisation, registration or accreditation number. Counts
    /// only, so nothing about an application leaves the database. Read-only.
    /// </summary>
    Task<UnservableApprovedCounts> CountUnservableApprovedAsync(
        int firstYear,
        CancellationToken cancellationToken = default
    );

    Task<IReadOnlyList<string>> GetOrsIdsByRegistrationAsync(
        string registrationId,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// RA-867: every application holding <paramref name="registrationNumber"/> as its current registration
    /// number (<c>RegistrationReference</c>), in any status and any year, earliest year first. A previous
    /// number does not match. Backed by the <c>registration_reference</c> index.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByRegistrationReferenceAsync(
        string registrationNumber,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// RA-603: every interim site's SiteNumber across every application under a registration.
    /// The interim counterpart of <see cref="GetOrsIdsByRegistrationAsync"/> - interim numbers are
    /// their own 001-999 set, but scoped the same way, because a registration spans years and a
    /// number reissued next year would collide with one already in a submitted return.
    /// </summary>
    Task<IReadOnlyList<string>> GetInterimSiteNumbersByRegistrationAsync(
        string registrationId,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// RA-603: persists only if no interim site under this application already carries
    /// <paramref name="siteNumber"/>. The interim counterpart of
    /// <see cref="UpdateIfOrsIdAbsentAsync"/>, and the reason two concurrent writers cannot mint
    /// the same regulator-visible number.
    /// </summary>
    Task<AccreditationApplicationModel?> UpdateIfInterimSiteNumberAbsentAsync(
        AccreditationApplicationModel application,
        string siteNumber,
        IClientSessionHandle? session = null
    );

    Task<AccreditationApplicationModel?> GetByIdAsync(
        string organisationId,
        string applicationId,
        IClientSessionHandle? session = null
    );

    /// <summary>The application with this <c>_id</c>, whatever its organisation: for the domain model migration (B8).</summary>
    Task<AccreditationApplicationModel?> GetByObjectIdAsync(
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The organisation's most recently updated application, across all its registrations, holding only the organisation
    /// details. Only those fields are read, so one old document elsewhere cannot fail the caller. Null when it has none.
    /// </summary>
    Task<AccreditationApplicationModel?> GetNewestForOrganisationAsync(
        string organisationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Every application under one ReEx registration of one organisation (the domain model's registration group,
    /// design doc §6.2), up to <paramref name="limit"/> of them, so a caller can tell a group that is too big.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetRegistrationGroupAsync(
        string organisationId,
        string registrationId,
        int limit,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    );
    Task<AccreditationApplicationModel?> GetByCaseManagementWorkItemIdAsync(
        Guid workItemId,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// Every application currently holding <paramref name="accreditationReference"/> as its
    /// AccreditationReference. A list, not a single result: nothing enforces uniqueness on that
    /// field, and AccreditationNumberCorrectionMigration (RA-785) must be able to see (and refuse
    /// to act on) a value held by more than one record.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByAccreditationReferenceAsync(
        string accreditationReference,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-764: every application for ReEx organisation number <paramref name="orgId"/> applying
    /// for <paramref name="year"/>, whatever its status. Used by OrganisationNameCorrectionMigration
    /// to find every copy of the organisation's name it must correct.
    /// RA-764 one-off; removed with OrganisationNameCorrectionMigration - do not use elsewhere.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAndYearAsync(
        int orgId,
        int year,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-883: every application for ReEx organisation number <paramref name="orgId"/>, in any
    /// year and whatever its status, in id order. Used by OrganisationAddressCorrectionMigration
    /// to find every copy of the organisation's address it must correct.
    /// RA-883 one-off; removed with OrganisationAddressCorrectionMigration - do not use elsewhere.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByOrgIdAsync(
        int orgId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-764: every application holding one of <paramref name="registrationReferences"/> and
    /// applying for <paramref name="year"/>, whatever its status, OrgId or ReEx organisation id, in
    /// id order. Used by OrganisationNameCorrectionMigration so a record under one of the
    /// organisation's registrations that the OrgId lookup misses aborts the run instead.
    /// RA-764 one-off; removed with OrganisationNameCorrectionMigration - do not use elsewhere.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetByRegistrationReferencesAndYearAsync(
        IReadOnlyCollection<string> registrationReferences,
        int year,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-794: every application created before <paramref name="createdBefore"/> that holds at
    /// least one overseas site, oldest first. Read by the isNewSite audit and correction only
    /// (IsNewSiteScanner); removed with them.
    /// </summary>
    Task<IReadOnlyList<AccreditationApplicationModel>> GetCreatedBeforeWithOverseasSitesAsync(
        DateTime createdBefore,
        CancellationToken cancellationToken = default
    );

    Task<AccreditationApplicationModel?> UpdateAsync(
        AccreditationApplicationModel application,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// Same whole-document replace contract as <see cref="UpdateAsync"/>, but the write only
    /// succeeds if <paramref name="orsId"/> is not already present among the application's
    /// overseas sites at write time -- returns <c>null</c> (instead of persisting) if a
    /// concurrent writer already inserted it. RA-482: lets AddOverseasSite retry with a freshly
    /// computed id rather than risking a duplicate.
    /// </summary>
    Task<AccreditationApplicationModel?> UpdateIfOrsIdAbsentAsync(
        AccreditationApplicationModel application,
        string orsId,
        IClientSessionHandle? session = null
    );

    /// <summary>
    /// RA-519: targeted (field-level, `$set`/`$push`) update filtered by `_id` (plus
    /// <paramref name="guardFilter"/> when supplied), as opposed to <see cref="UpdateAsync"/>'s
    /// whole-document replace. Two concurrent writers that each touch disjoint fields via this
    /// method (or one via this method and one via StatusChangedFromCaseManagement's whole-document
    /// replace touching different fields) no longer clobber each other — a targeted update only
    /// ever overwrites the specific fields named in <paramref name="update"/>, so it can never
    /// lose a concurrent writer's unrelated change the way two whole-document replaces filtered
    /// only by `_id` can.
    /// </summary>
    /// <remarks>
    /// That guarantee is one-directional: it stops two writers touching different fields from
    /// clobbering each other, but does nothing to stop two callers racing to apply the *same*
    /// logical write twice (e.g. two concurrent Resubmit requests, both reading
    /// ApplicationStatus == Queried before either persists, both then appending their own
    /// QuerySubmission). A plain optimistic-concurrency Version guard can't fix that here either -
    /// the concurrent write this method exists to survive (ManagementBe's own webhook push-back)
    /// also moves Version on, so a Version-equality guard would reject the legitimate second
    /// writer exactly as often as it rejects a genuine duplicate. Pass a
    /// <paramref name="guardFilter"/> scoped to whichever field(s) only a genuine rival writer -
    /// not the expected concurrent webhook side-effect - would already have changed, when that
    /// distinction matters to the caller.
    /// </remarks>
    /// <returns>
    /// The updated document, or <c>null</c> if no document with <paramref name="id"/> matches
    /// (either not found, or <paramref name="guardFilter"/> no longer matches).
    /// </returns>
    Task<AccreditationApplicationModel?> UpdateFieldsAsync(
        ObjectId id,
        FilterDefinition<AccreditationApplicationModel>? guardFilter,
        UpdateDefinition<AccreditationApplicationModel> update,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stamps the domain model foreign keys (B5) on an application inside <paramref name="session"/>'s
    /// transaction: <c>registrationEntityId</c>, and <c>overseasSiteEntityId</c> on each site whose
    /// <c>orsId</c> is a key of <paramref name="overseasSiteEntityIds"/>, and <c>accreditationEntityId</c> when
    /// given. A targeted <c>$set</c> that leaves
    /// <c>version</c> and <c>updatedAt</c> alone, so it never makes a concurrent operator write conflict.
    /// </summary>
    /// <exception cref="InvalidOperationException">No application has <paramref name="applicationId"/>.</exception>
    Task StampDomainModelForeignKeysAsync(
        ObjectId applicationId,
        ObjectId registrationEntityId,
        IReadOnlyDictionary<string, ObjectId> overseasSiteEntityIds,
        ObjectId? accreditationEntityId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    );
}
