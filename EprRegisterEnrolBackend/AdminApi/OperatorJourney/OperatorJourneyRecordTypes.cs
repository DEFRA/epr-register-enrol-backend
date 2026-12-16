using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AdminApi.OperatorJourney;

/// <summary>
/// The six Operator journey record types: RA-753's five of AC02, with the filters the ticket lists for each (AC07),
/// and RA-823's migration conflicts. RA-755 adds the exact id filters that find the records linking back to one, for
/// the Admin UI's Linked records panels.
/// </summary>
public static class OperatorJourneyRecordTypes
{
    public static IReadOnlyList<IOperatorJourneyRecordType> All { get; } =
    [
        new AccreditationRecordType(),
        new ApplicationRecordType(),
        new RegistrationRecordType(),
        new OrganisationRecordType(),
        new OverseasSiteRecordType(),
        new MigrationConflictRecordType(),
    ];

    // Search field and filter names shared by several types.
    internal const string AccreditationNumber = "accreditationNumber";
    internal const string RegistrationNumber = "registrationNumber";
    internal const string OrganisationNumber = "organisationNumber";
    internal const string OrganisationName = "organisationName";
    internal const string Status = "status";
    internal const string Year = "year";
    internal const string Material = "material";
    internal const string Nation = "nation";

    // RA-755: the exact links back to a record, for the Admin UI's Linked records panels.
    internal const string RegistrationId = "registrationId";
    internal const string ReExOrganisationId = "reExOrganisationId";

    internal static SearchFilter MaterialFilter => SearchFilter.EnumNames<MaterialType>(Material, "invalid_material");
    internal static SearchFilter NationFilter => SearchFilter.EnumNames<Nation>(Nation, "invalid_nation");
    internal static SearchFilter RegistrationIdFilter =>
        SearchFilter.ObjectIds(RegistrationId, "invalid_registration_id");

    // Not an ObjectId: the stored ReEx ids are text, so one is taken as the country filter takes a country.
    internal static SearchFilter ReExOrganisationIdFilter =>
        SearchFilter.ExactText(ReExOrganisationId, "invalid_re_ex_organisation_id");

    /// <summary>
    /// The entity ids of the registrations <c>q</c> reaches through the registration number or the
    /// organisation's name or number, for the record types that hang off a registration.
    /// </summary>
    internal static async Task<IReadOnlyList<ObjectId>> RegistrationIdsForTextAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        if (search.Text is not { } text)
            return [];
        var organisations = await store.OrganisationsMatchingAsync(
            text,
            search.Searches(OrganisationName),
            search.Searches(OrganisationNumber),
            cancellationToken
        );
        return await store.RegistrationIdsMatchingAsync(
            text,
            search.Searches(RegistrationNumber),
            organisations.Select(o => o.Id).ToList(),
            cancellationToken
        );
    }

    /// <summary>The current registrations with the given materials and nations (either may be empty, meaning any).</summary>
    internal static FilterDefinition<RegistrationEntity> RegistrationsOf(
        IReadOnlyList<MaterialType> materials,
        IReadOnlyList<Nation> nations
    )
    {
        var filters = Builders<RegistrationEntity>.Filter;
        var filter = filters.Empty;
        if (materials.Count > 0)
            filter &= filters.In(r => r.Material, materials);
        if (nations.Count > 0)
            filter &= filters.In(r => r.Nation, nations.Select(n => (Nation?)n));
        return filter;
    }
}

internal sealed class AccreditationRecordType : VersionedRecordType<AccreditationEntity>
{
    private const string TonnageBand = "tonnageBand";
    private const string ApplicationId = "applicationId";
    private const string OverseasSiteId = "overseasSiteId";

    public override string Path => "accreditations";
    public override string EndpointName => "SearchOperatorJourneyAccreditations";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        OperatorJourneyRecordTypes.AccreditationNumber,
        OperatorJourneyRecordTypes.RegistrationNumber,
        OperatorJourneyRecordTypes.OrganisationNumber,
        OperatorJourneyRecordTypes.OrganisationName,
    ];

    public override IReadOnlyList<SearchFilter> Filters { get; } =
    [
        SearchFilter.EnumNames<AccreditationStatus>(OperatorJourneyRecordTypes.Status, "invalid_status"),
        SearchFilter.Year(),
        SearchFilter.JsonNames<TonnageBand>(TonnageBand, "invalid_tonnage_band"),
        OperatorJourneyRecordTypes.RegistrationIdFilter,
        SearchFilter.ObjectIds(ApplicationId, "invalid_application_id"),
        SearchFilter.ObjectIds(OverseasSiteId, "invalid_overseas_site_id"),
    ];

    public override string CollectionName => DomainModelCollections.AccreditationVersions;

    protected override async Task<FilterDefinition<AccreditationEntity>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = Filter.Empty;
        if (search.Text is { } text)
        {
            var matches = new List<FilterDefinition<AccreditationEntity>>();
            AddIdMatch(search, x => x.EntityId, matches);
            if (search.Searches(OperatorJourneyRecordTypes.AccreditationNumber))
                matches.Add(Filter.Regex(a => a.AccreditationNumber, OperatorJourneyStore.Contains(text)));
            var registrationIds = await OperatorJourneyRecordTypes.RegistrationIdsForTextAsync(
                search,
                store,
                cancellationToken
            );
            if (registrationIds.Count > 0)
                matches.Add(Filter.In(a => a.RegistrationId, registrationIds));
            filter &= AnyOf(matches);
        }

        if (search.Values<AccreditationStatus>(OperatorJourneyRecordTypes.Status) is { Count: > 0 } statuses)
            filter &= Filter.In(a => a.Status, statuses);
        if (search.WholeNumbers(OperatorJourneyRecordTypes.Year) is { Count: > 0 } years)
            filter &= Filter.In(a => a.Year, years);
        if (search.Values(TonnageBand) is { Count: > 0 } bandNames)
        {
            var names = SearchFilter.JsonNamesOf<TonnageBand>();
            filter &= Filter.In(a => a.TonnageBand, bandNames.Select(n => (TonnageBand?)names[n]).Distinct());
        }

        if (search.ObjectIds(OperatorJourneyRecordTypes.RegistrationId) is { Count: > 0 } linkedRegistrationIds)
            filter &= Filter.In(a => a.RegistrationId, linkedRegistrationIds);
        if (search.ObjectIds(ApplicationId) is { Count: > 0 } applicationIds)
            filter &= Filter.In(a => a.ApplicationId, applicationIds.Select(id => (ObjectId?)id));
        if (search.ObjectIds(OverseasSiteId) is { Count: > 0 } siteIds)
        {
            filter &= Filter.ElemMatch(
                a => a.AccreditationOverseasSites,
                Builders<AccreditationOverseasSiteEntry>.Filter.In(e => e.OverseasSiteId, siteIds)
            );
        }

        return filter;
    }

    protected override async Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<AccreditationEntity> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var links = await RegistrationsAndOrganisationsAsync(
            page,
            "accreditation",
            a => a.EntityId,
            a => a.RegistrationId,
            store,
            cancellationToken
        );
        return page.Zip(
                links,
                (accreditation, link) =>
                    (object)
                        new OperatorJourneyAccreditationDto(
                            accreditation.EntityId.ToString(),
                            accreditation.AccreditationNumber,
                            accreditation.Status,
                            accreditation.Year,
                            accreditation.TonnageBand,
                            accreditation.TonnageBandUpdatedAt ?? accreditation.ApprovedAt,
                            link.Registration.EntityId.ToString(),
                            link.Registration.RegistrationNumber,
                            link.Registration.Material,
                            link.Organisation,
                            accreditation.ValidFrom
                        )
            )
            .ToList();
    }
}

/// <summary>
/// RA-753, RA-824: the applications of every <see cref="ApplicationType"/> in <c>applicationVersions</c>, narrowed by the
/// <c>applicationType</c> filter. The accreditation year is an accreditation application's own, so <c>year</c> is taken
/// only with exactly <c>applicationType=Accreditation</c>: with any other type the search would drop those records for
/// a filter that does not apply to them, so it is refused instead (RA-824 AC03). Material and nation are the linked
/// registration's, so each filter also takes <c>NotKnown</c>, which finds the applications it cannot otherwise match
/// rather than leave them out (RA-824 AC03).
/// </summary>
internal sealed class ApplicationRecordType : VersionedRecordType<ApplicationEntity>
{
    private const string ApplicationReference = "applicationReference";
    private const string CaseManagementWorkItemId = "caseManagementWorkItemId";
    private const string ApplicationTypeFilter = "applicationType";
    private const string DetailsYear = "details.year";

    /// <summary>
    /// The material or nation of an application with no registration to take it from, and, for nation, of one whose
    /// registration holds none. An application's <c>registrationId</c> is null until it is linked (a draft whose
    /// registration is not yet migrated). One naming no current registration is
    /// broken stored data: NotKnown takes it too, so its row fails the search loudly rather than be left out.
    /// </summary>
    internal const string NotKnown = "NotKnown";

    public override string Path => "applications";
    public override string EndpointName => "SearchOperatorJourneyApplications";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        ApplicationReference,
        OperatorJourneyRecordTypes.AccreditationNumber,
        OperatorJourneyRecordTypes.RegistrationNumber,
        OperatorJourneyRecordTypes.OrganisationNumber,
        OperatorJourneyRecordTypes.OrganisationName,
    ];

    public override IReadOnlyList<SearchFilter> Filters { get; } =
    [
        SearchFilter.EnumNames<ApplicationType>(ApplicationTypeFilter, "invalid_application_type"),
        SearchFilter.EnumNames<ApplicationStatus>(OperatorJourneyRecordTypes.Status, "invalid_status"),
        SearchFilter.Year(),
        SearchFilter.OneOf(
            OperatorJourneyRecordTypes.Material,
            "invalid_material",
            [.. Enum.GetNames<MaterialType>(), NotKnown]
        ),
        SearchFilter.OneOf(OperatorJourneyRecordTypes.Nation, "invalid_nation", [.. Enum.GetNames<Nation>(), NotKnown]),
        OperatorJourneyRecordTypes.RegistrationIdFilter,
        OperatorJourneyRecordTypes.ReExOrganisationIdFilter,
        SearchFilter.Guids(CaseManagementWorkItemId, "invalid_case_management_work_item_id"),
    ];

    public override string CollectionName => DomainModelCollections.ApplicationVersions;

    public override SearchProblem? CheckCombination(OperatorJourneySearch search) =>
        search.Values(OperatorJourneyRecordTypes.Year).Count > 0
        && !search.Values<ApplicationType>(ApplicationTypeFilter).SequenceEqual([ApplicationType.Accreditation])
            ? new SearchProblem(
                "year_needs_accreditation_only",
                "year is the accreditation year, which only accreditation applications have. Send it with applicationType=Accreditation and no other applicationType, or leave year out."
            )
            : null;

    protected override async Task<FilterDefinition<ApplicationEntity>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = search.Text is { } text ? await TextMatchAsync(text, search, store, cancellationToken) : Filter.Empty;

        if (search.Values<ApplicationType>(ApplicationTypeFilter) is { Count: > 0 } types)
            filter &= Filter.In(a => a.ApplicationType, types);
        if (search.Values<ApplicationStatus>(OperatorJourneyRecordTypes.Status) is { Count: > 0 } statuses)
            filter &= Filter.In(a => a.Status, statuses);
        if (search.WholeNumbers(OperatorJourneyRecordTypes.Year) is { Count: > 0 } years)
            filter &= Filter.In(DetailsYear, years);

        // Material and nation are the registration's: NotKnown finds the applications with none to take them from.
        if (search.Values(OperatorJourneyRecordTypes.Material) is { Count: > 0 } materials)
            filter &= await ThroughRegistrationAsync(
                materials,
                known => OperatorJourneyRecordTypes.RegistrationsOf(known.Select(Enum.Parse<MaterialType>).ToList(), []),
                holdingNone: null,
                store,
                cancellationToken
            );
        if (search.Values(OperatorJourneyRecordTypes.Nation) is { Count: > 0 } nations)
            filter &= await ThroughRegistrationAsync(
                nations,
                known => OperatorJourneyRecordTypes.RegistrationsOf([], known.Select(Enum.Parse<Nation>).ToList()),
                holdingNone: Builders<RegistrationEntity>.Filter.Eq(r => r.Nation, null),
                store,
                cancellationToken
            );

        if (search.ObjectIds(OperatorJourneyRecordTypes.RegistrationId) is { Count: > 0 } linkedRegistrationIds)
            filter &= Filter.In(a => a.RegistrationId, linkedRegistrationIds.Select(id => (ObjectId?)id));
        if (search.Values(OperatorJourneyRecordTypes.ReExOrganisationId) is { Count: > 0 } reExOrganisationIds)
            filter &= Filter.In(a => a.ReExOrganisationId, reExOrganisationIds.Distinct(StringComparer.Ordinal));
        if (search.Guids(CaseManagementWorkItemId) is { Count: > 0 } workItemIds)
            filter &= Filter.In(a => a.CaseManagementWorkItemId, workItemIds.Select(id => (Guid?)id));

        return filter;
    }

    /// <summary>
    /// The applications a material or nation filter's values match: those whose current registration has one of the
    /// values given, and, with <see cref="NotKnown"/>, those with no current registration (the <c>$nin</c> also takes a
    /// null <c>registrationId</c>) or, when <paramref name="holdingNone"/> is given, whose registration holds none.
    /// </summary>
    private static async Task<FilterDefinition<ApplicationEntity>> ThroughRegistrationAsync(
        IReadOnlyList<string> values,
        Func<IReadOnlyList<string>, FilterDefinition<RegistrationEntity>> registrationsWith,
        FilterDefinition<RegistrationEntity>? holdingNone,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var matches = new List<FilterDefinition<ApplicationEntity>>();
        var known = values.Where(value => value != NotKnown).Distinct(StringComparer.Ordinal).ToList();
        if (known.Count > 0)
            matches.Add(await LinkedToAsync(registrationsWith(known), store, cancellationToken));
        if (values.Contains(NotKnown, StringComparer.Ordinal))
        {
            var current = await store.RegistrationIdsAsync(Builders<RegistrationEntity>.Filter.Empty, cancellationToken);
            matches.Add(Filter.Nin(a => a.RegistrationId, current.Select(id => (ObjectId?)id)));
            if (holdingNone is not null)
                matches.Add(await LinkedToAsync(holdingNone, store, cancellationToken));
        }
        return Filter.Or(matches);
    }

    private static async Task<FilterDefinition<ApplicationEntity>> LinkedToAsync(
        FilterDefinition<RegistrationEntity> registrations,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var ids = await store.RegistrationIdsAsync(registrations, cancellationToken);
        return Filter.In(a => a.RegistrationId, ids.Select(id => (ObjectId?)id));
    }

    // q against the application's own references, its registration's number, and the organisation it names.
    private static async Task<FilterDefinition<ApplicationEntity>> TextMatchAsync(
        string text,
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var contains = OperatorJourneyStore.Contains(text);
        var matches = new List<FilterDefinition<ApplicationEntity>>();
        AddIdMatch(search, x => x.EntityId, matches);
        if (search.Searches(ApplicationReference))
            matches.Add(Filter.Regex(a => a.ApplicationReference, contains));
        if (search.Searches(OperatorJourneyRecordTypes.AccreditationNumber))
            matches.Add(Filter.Regex(ApplicationFields.ReservedAccreditationNumber, contains));
        if (search.Searches(OperatorJourneyRecordTypes.RegistrationNumber))
        {
            var registrationIds = await store.RegistrationIdsMatchingAsync(text, true, [], cancellationToken);
            if (registrationIds.Count > 0)
                matches.Add(Filter.In(a => a.RegistrationId, registrationIds.Select(id => (ObjectId?)id)));
        }

        // An application names its organisation by ReEx id, and has one even before it has a registration.
        var organisations = await store.OrganisationsMatchingAsync(
            text,
            search.Searches(OperatorJourneyRecordTypes.OrganisationName),
            search.Searches(OperatorJourneyRecordTypes.OrganisationNumber),
            cancellationToken
        );
        if (organisations.Count > 0)
            matches.Add(Filter.In(a => a.ReExOrganisationId, organisations.Select(o => o.ReExOrganisationId)));
        return AnyOf(matches);
    }

    protected override async Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<ApplicationEntity> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var found = await store.CurrentRegistrationsAsync(
            page.Where(a => a.RegistrationId is not null).Select(a => a.RegistrationId!.Value),
            cancellationToken
        );
        // An application has no registration until one is made for it.
        var registrations = page.Select(application =>
                application.RegistrationId is { } registrationId
                    ? Linked(found, registrationId, "application", application.EntityId, "registration")
                    : null
            )
            .ToList();
        var organisations = await OrganisationsAsync(
            page,
            "application",
            a => a.EntityId,
            a => a.ReExOrganisationId,
            store.OrganisationsByReExIdAsync,
            cancellationToken
        );
        return page.Select(
                (application, i) =>
                {
                    var registration = registrations[i];
                    var (accreditationNumber, year) = AccreditationNumberAndYear(application);
                    return (object)
                        new OperatorJourneyApplicationDto(
                            application.EntityId.ToString(),
                            application.ApplicationType,
                            application.ApplicationReference,
                            accreditationNumber,
                            application.Status,
                            year,
                            registration?.EntityId.ToString(),
                            registration?.RegistrationNumber,
                            registration?.Material,
                            registration?.Nation,
                            organisations[i],
                            application.ValidFrom
                        );
                }
            )
            .ToList();
    }

    // The reserved accreditation number and the accreditation year are an accreditation application's own; the other
    // types have neither, so they are null. A details type not listed here fails the search rather than show a row
    // that guesses: a new application type must be added here, and to the row's documentation, when it is added.
    internal static (string? AccreditationNumber, int? Year) AccreditationNumberAndYear(ApplicationEntity application) =>
        application.Details switch
        {
            AccreditationDetails accreditation => (accreditation.ReservedAccreditationNumber, accreditation.Year),
            OrsChangeDetails or TonnageChangeDetails or NewRegistrationDetails or AnnualChargeDetails => (null, null),
            _ => throw new InvalidOperationException(
                $"Application {application.EntityId} has details of type {application.Details.GetType().Name}, which the Operator journey search does not show."
            ),
        };
}

internal sealed class RegistrationRecordType : VersionedRecordType<RegistrationEntity>
{
    public override string Path => "registrations";
    public override string EndpointName => "SearchOperatorJourneyRegistrations";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        OperatorJourneyRecordTypes.RegistrationNumber,
        OperatorJourneyRecordTypes.OrganisationNumber,
        OperatorJourneyRecordTypes.OrganisationName,
    ];

    private const string OrganisationId = "organisationId";

    public override IReadOnlyList<SearchFilter> Filters { get; } =
    [
        SearchFilter.EnumNames<RegistrationStatus>(OperatorJourneyRecordTypes.Status, "invalid_status"),
        OperatorJourneyRecordTypes.MaterialFilter,
        OperatorJourneyRecordTypes.NationFilter,
        SearchFilter.ObjectIds(OrganisationId, "invalid_organisation_id"),
    ];

    public override string CollectionName => DomainModelCollections.RegistrationVersions;

    protected override async Task<FilterDefinition<RegistrationEntity>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = Filter.Empty;
        if (search.Text is { } text)
        {
            var matches = new List<FilterDefinition<RegistrationEntity>>();
            AddIdMatch(search, x => x.EntityId, matches);
            if (search.Searches(OperatorJourneyRecordTypes.RegistrationNumber))
                matches.Add(Filter.Regex(r => r.RegistrationNumber, OperatorJourneyStore.Contains(text)));
            var organisations = await store.OrganisationsMatchingAsync(
                text,
                search.Searches(OperatorJourneyRecordTypes.OrganisationName),
                search.Searches(OperatorJourneyRecordTypes.OrganisationNumber),
                cancellationToken
            );
            if (organisations.Count > 0)
                matches.Add(Filter.In(r => r.OrganisationId, organisations.Select(o => o.Id)));
            filter &= AnyOf(matches);
        }

        if (search.Values<RegistrationStatus>(OperatorJourneyRecordTypes.Status) is { Count: > 0 } statuses)
            filter &= Filter.In(r => r.Status, statuses);
        if (search.ObjectIds(OrganisationId) is { Count: > 0 } organisationIds)
            filter &= Filter.In(r => r.OrganisationId, organisationIds);
        return filter
            & OperatorJourneyRecordTypes.RegistrationsOf(
                search.Values<MaterialType>(OperatorJourneyRecordTypes.Material),
                search.Values<Nation>(OperatorJourneyRecordTypes.Nation)
            );
    }

    protected override async Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<RegistrationEntity> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var organisations = await OrganisationsAsync(
            page,
            "registration",
            r => r.EntityId,
            r => r.OrganisationId,
            store.OrganisationsAsync,
            cancellationToken
        );
        return page.Zip(
                organisations,
                (registration, organisation) =>
                    (object)
                        new OperatorJourneyRegistrationDto(
                            registration.EntityId.ToString(),
                            registration.RegistrationNumber,
                            registration.Status,
                            registration.Material,
                            registration.Nation,
                            registration.WasteProcessingType,
                            organisation,
                            registration.ValidFrom
                        )
            )
            .ToList();
    }
}

internal sealed class OrganisationRecordType : OperatorJourneyRecordType<OrganisationEntity>
{
    private const string HasRegistration = "hasRegistration";

    public override string Path => "organisations";
    public override string EndpointName => "SearchOperatorJourneyOrganisations";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        OperatorJourneyRecordTypes.OrganisationNumber,
        OperatorJourneyRecordTypes.OrganisationName,
    ];

    public override IReadOnlyList<SearchFilter> Filters { get; } =
    [
        OperatorJourneyRecordTypes.NationFilter,
        SearchFilter.TrueOrFalse(HasRegistration, "invalid_has_registration"),
        OperatorJourneyRecordTypes.ReExOrganisationIdFilter,
    ];

    public override string CollectionName => DomainModelCollections.Organisations;

    // Organisations are not versioned: every one is searched.
    protected override FilterDefinition<OrganisationEntity> Scope => Filter.Empty;

    // The organisations' updatedAt_id index holds this order.
    protected override SortDefinition<OrganisationEntity> Order =>
        Builders<OrganisationEntity>.Sort.Descending(o => o.UpdatedAt).Descending(o => o.Id);

    protected override async Task<FilterDefinition<OrganisationEntity>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = Filter.Empty;
        if (search.Text is { } text)
        {
            var matches = new List<FilterDefinition<OrganisationEntity>>();
            AddIdMatch(search, o => o.Id, matches);
            if (search.Searches(OperatorJourneyRecordTypes.OrganisationName))
                matches.Add(Filter.Regex(o => o.Name, OperatorJourneyStore.Contains(text)));
            if (search.Searches(OperatorJourneyRecordTypes.OrganisationNumber))
                matches.Add(OperatorJourneyStore.NumberContains(text));
            filter &= AnyOf(matches);
        }

        // A registration's nation is its regulator's; ReEx's organisation-level regulator is not one (RA-526).
        if (search.Values<Nation>(OperatorJourneyRecordTypes.Nation) is { Count: > 0 } nations)
        {
            var organisationIds = await store.OrganisationIdsWithRegistrationsAsync(
                OperatorJourneyRecordTypes.RegistrationsOf([], nations),
                cancellationToken
            );
            filter &= Filter.In(o => o.Id, organisationIds);
        }

        // Both values together are every organisation, the same as neither.
        var hasRegistration = search.Values(HasRegistration).Distinct().ToList();
        if (hasRegistration.Count == 1)
        {
            var withRegistrations = await store.OrganisationIdsWithRegistrationsAsync(
                Builders<RegistrationEntity>.Filter.Empty,
                cancellationToken
            );
            filter &=
                hasRegistration[0] == "true"
                    ? Filter.In(o => o.Id, withRegistrations)
                    : Filter.Nin(o => o.Id, withRegistrations);
        }

        if (search.Values(OperatorJourneyRecordTypes.ReExOrganisationId) is { Count: > 0 } reExOrganisationIds)
            filter &= Filter.In(o => o.ReExOrganisationId, reExOrganisationIds.Distinct(StringComparer.Ordinal));

        return filter;
    }

    protected override async Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<OrganisationEntity> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var counts = await store.RegistrationCountsAsync(page.Select(o => o.Id), cancellationToken);
        return page.Select(organisation =>
                (object)
                    new OperatorJourneyOrganisationItemDto(
                        organisation.Id.ToString(),
                        Summary(organisation),
                        counts.GetValueOrDefault(organisation.Id),
                        organisation.UpdatedAt
                    )
            )
            .ToList();
    }
}

internal sealed class OverseasSiteRecordType : VersionedRecordType<OverseasSiteEntity>
{
    private const string OrsId = "orsId";
    private const string Country = "country";
    private const string ProposedByApplicationId = "proposedByApplicationId";
    private const string InterimSiteProposedByApplicationId = "interimSiteProposedByApplicationId";

    public override string Path => "overseas-sites";
    public override string EndpointName => "SearchOperatorJourneyOverseasSites";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        OrsId,
        OperatorJourneyRecordTypes.RegistrationNumber,
        OperatorJourneyRecordTypes.OrganisationNumber,
        OperatorJourneyRecordTypes.OrganisationName,
    ];

    public override IReadOnlyList<SearchFilter> Filters { get; } =
    [
        SearchFilter.EnumNames<OverseasSiteStatus>(OperatorJourneyRecordTypes.Status, "invalid_status"),
        SearchFilter.ExactText(Country, "invalid_country"),
        OperatorJourneyRecordTypes.RegistrationIdFilter,
        SearchFilter.ObjectIds(ProposedByApplicationId, "invalid_proposed_by_application_id"),
        SearchFilter.ObjectIds(InterimSiteProposedByApplicationId, "invalid_interim_site_proposed_by_application_id"),
    ];

    public override string CollectionName => DomainModelCollections.OverseasSiteVersions;

    protected override async Task<FilterDefinition<OverseasSiteEntity>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = Filter.Empty;
        if (search.Text is { } text)
        {
            var matches = new List<FilterDefinition<OverseasSiteEntity>>();
            AddIdMatch(search, x => x.EntityId, matches);
            if (search.Searches(OrsId))
                matches.Add(Filter.Regex(s => s.OrsId, OperatorJourneyStore.Contains(text)));
            var registrationIds = await OperatorJourneyRecordTypes.RegistrationIdsForTextAsync(
                search,
                store,
                cancellationToken
            );
            if (registrationIds.Count > 0)
                matches.Add(Filter.In(s => s.RegistrationId, registrationIds));
            filter &= AnyOf(matches);
        }

        if (search.Values<OverseasSiteStatus>(OperatorJourneyRecordTypes.Status) is { Count: > 0 } statuses)
            filter &= Filter.In(s => s.Status, statuses);
        if (search.Values(Country) is { Count: > 0 } countries)
            filter &= Filter.In(s => s.Country, countries.Distinct(StringComparer.Ordinal));
        if (search.ObjectIds(OperatorJourneyRecordTypes.RegistrationId) is { Count: > 0 } linkedRegistrationIds)
            filter &= Filter.In(s => s.RegistrationId, linkedRegistrationIds);
        if (search.ObjectIds(ProposedByApplicationId) is { Count: > 0 } applicationIds)
            filter &= Filter.In(s => s.ProposedByApplicationId, applicationIds.Select(id => (ObjectId?)id));

        // The site's own proposer is the filter above; this one is any of its interim sites' proposers.
        if (search.ObjectIds(InterimSiteProposedByApplicationId) is { Count: > 0 } interimApplicationIds)
        {
            filter &= Filter.ElemMatch(
                s => s.InterimSites,
                Builders<InterimSiteEntry>.Filter.In(
                    e => e.ProposedByApplicationId,
                    interimApplicationIds.Select(id => (ObjectId?)id)
                )
            );
        }

        return filter;
    }

    protected override async Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<OverseasSiteEntity> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var links = await RegistrationsAndOrganisationsAsync(
            page,
            "overseas site",
            s => s.EntityId,
            s => s.RegistrationId,
            store,
            cancellationToken
        );
        return page.Zip(
                links,
                (site, link) =>
                    (object)
                        new OperatorJourneyOverseasSiteDto(
                            site.EntityId.ToString(),
                            site.OrsId,
                            site.SiteName,
                            site.Country,
                            site.Status,
                            link.Registration.EntityId.ToString(),
                            link.Registration.RegistrationNumber,
                            link.Organisation,
                            site.ValidFrom
                        )
            )
            .ToList();
    }
}

/// <summary>
/// RA-823: the conflicts the Operator journey migration recorded in <c>migrationConflicts</c> (design doc §6.1). One
/// document per conflict, never versioned, and no organisation to look up: the row is the conflict's own ids. Every
/// <c>q</c> field is matched whole (AC02: "every conflict that names that ID"), each by its own index: the ReEx
/// registration and ORS ids as stored text, case included, and the three ObjectIds as 24 hex characters in either case.
/// </summary>
internal sealed class MigrationConflictRecordType : OperatorJourneyRecordType<MigrationConflict>
{
    private const string ReExRegistrationId = "reExRegistrationId";
    private const string ApplicationId = "applicationId";
    private const string OrsId = "orsId";
    private const string Kind = "kind";

    public override string Path => "migration-conflicts";
    public override string EndpointName => "SearchOperatorJourneyMigrationConflicts";

    public override IReadOnlyList<string> SearchFields { get; } =
    [
        OperatorJourneySearch.IdField,
        ReExRegistrationId,
        OperatorJourneyRecordTypes.RegistrationId,
        ApplicationId,
        OrsId,
    ];

    public override IReadOnlyList<SearchFilter> Filters { get; } =
        [SearchFilter.EnumNames<MigrationConflictKind>(Kind, "invalid_kind")];

    public override string CollectionName => DomainModelCollections.MigrationConflicts;

    // Conflicts are not versioned: every one is searched.
    protected override FilterDefinition<MigrationConflict> Scope => Filter.Empty;

    // Most recently recorded first (AC04). The conflicts' recordedAt_id index holds this order.
    protected override SortDefinition<MigrationConflict> Order =>
        Builders<MigrationConflict>.Sort.Descending(c => c.RecordedAt).Descending(c => c.Id);

    protected override Task<FilterDefinition<MigrationConflict>> MatchAsync(
        OperatorJourneySearch search,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    )
    {
        var filter = Filter.Empty;
        if (search.Text is { } text)
        {
            var matches = new List<FilterDefinition<MigrationConflict>>();
            AddIdMatch(search, c => c.Id, matches);
            if (search.Searches(ReExRegistrationId))
                matches.Add(Filter.Eq(c => c.ReExRegistrationId, text));
            if (search.Searches(OrsId))
                matches.Add(Filter.Eq(c => c.OrsId, text));
            if (ObjectId.TryParse(text, out var id))
            {
                if (search.Searches(OperatorJourneyRecordTypes.RegistrationId))
                    matches.Add(Filter.Eq(c => c.RegistrationId, id));

                // A conflict names an application whether it lists it or kept its values.
                if (search.Searches(ApplicationId))
                {
                    matches.Add(Filter.AnyEq(c => c.ApplicationIds, id));
                    matches.Add(Filter.Eq(c => c.WinnerApplicationId, id));
                }
            }

            filter &= AnyOf(matches);
        }

        if (search.Values<MigrationConflictKind>(Kind) is { Count: > 0 } kinds)
            filter &= Filter.In(c => c.Kind, kinds);

        return Task.FromResult(filter);
    }

    protected override Task<IReadOnlyList<object>> RowsAsync(
        IReadOnlyList<MigrationConflict> page,
        OperatorJourneyStore store,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult<IReadOnlyList<object>>(
            page.Select(conflict =>
                    (object)
                        new OperatorJourneyMigrationConflictDto(
                            conflict.Id.ToString(),
                            conflict.Kind,
                            conflict.ReExRegistrationId,
                            conflict.RegistrationId?.ToString(),
                            conflict.OrsId,
                            conflict.SiteNumber,
                            ApplicationCount(conflict),
                            conflict.RecordedAt
                        )
                )
                .ToList()
        );

    /// <summary>
    /// The applications concerned (AC04): those listed and the one whose values were kept, which a details conflict
    /// does not list (<see cref="MigrationConflict.ApplicationIds"/>). Each counted once, however it is held.
    /// </summary>
    internal static int ApplicationCount(MigrationConflict conflict) =>
        conflict
            .ApplicationIds.Concat(conflict.WinnerApplicationId is { } winner ? [winner] : [])
            .Distinct()
            .Count();
}
