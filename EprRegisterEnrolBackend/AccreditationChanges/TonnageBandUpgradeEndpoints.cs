using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.Payments;
using static EprRegisterEnrolBackend.AccreditationChanges.AccreditationChangeEndpoints;
using static EprRegisterEnrolBackend.AccreditationChanges.ChangeRequestEndpointHelpers;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-497: an operator's request to move a granted, current-year accreditation to a higher tonnage band. Exporters and
/// reprocessors alike (ORS changes stay exporter-only). The request holds the one upgrade and nothing else, and it is a
/// draft of its own beside the registration's ORS draft. The band is unchanged until the regulator grants it.
/// </summary>
internal static class TonnageBandUpgradeEndpoints
{
    internal const string Route = "tonnage-band-upgrade";

    internal const string NotCurrentYearMessage =
        "A tonnage band upgrade can only be asked for on the current year's granted accreditation.";
    internal const string TopBandMessage = "The accreditation is already on the highest tonnage band.";
    internal const string AwaitingDecisionMessage =
        "This accreditation already has a tonnage band upgrade waiting for a regulator decision.";
    internal const string NoLongerHigherMessage =
        "The requested tonnage band is no longer higher than the accreditation's band. Choose a higher band.";
    internal const string SelectHigherBandMessage = "Select a higher tonnage band";

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet(Route, GetStatus);
        group.MapGet($"{Route}/requests/current", GetDraft);
        group.MapPost($"{Route}/requests/current", StartOrResume);
        group.MapPatch($"{Route}/requests/current", SetBand);
        group.MapDelete($"{Route}/requests/current", Cancel);
        group.MapPost($"{Route}/requests/current/submit", Submit);
    }

    internal const string NotInModelMessage =
        "This accreditation's tonnage band cannot be upgraded yet: its record in the domain model is missing.";

    // The clock and configuration for the current year, and the domain model the grant writes the band to.
    internal sealed record EligibilityServices(
        TimeProvider Clock,
        IConfiguration Configuration,
        ModelAccreditations Model
    );

    // The accreditation a tonnage band upgrade is asked for, its registration and its band now: the recorded one, or
    // "Up to 500 tonnes" when it has none (AC17, BandAssumed).
    private sealed record Eligible(
        AccreditationApplicationModel Accreditation,
        string RegistrationId,
        PlannedTonnageBand CurrentBand,
        bool BandAssumed
    )
    {
        public bool OnTopBand => HigherBands(CurrentBand).Count == 0;
    }

    // A granted (Approved) accreditation of either type, for the current year. One with no band recorded is taken to
    // be on the lowest (TonnageUpgradeCharges.CurrentBand). Every accreditation has stored its registration id since
    // RA-492; a legacy one without is refused, as the draft is the registration's. With DomainModel:DualWrite on, one
    // whose group the model holds (migrated) without an Accreditation for it is refused too: the grant writes the band
    // to it (ChangeRequestTonnageGrant) and fails without it, so an upgrade that could never be granted is not taken
    // (or paid for). A group not yet migrated is eligible: the grant's unit of work migrates it first, which builds the
    // Accreditation. requireModel is false only to cancel a draft, which can always be done.
    private static async Task<(IResult? Error, Eligible? Eligible)> LoadEligibleAsync(
        string organisationId,
        string applicationId,
        ChangeServices services,
        EligibilityServices eligibility,
        bool requireModel = true
    )
    {
        var (error, accreditation) = await LoadGrantedAsync(organisationId, applicationId, services);
        if (error is not null)
            return (error, null);
        if (
            accreditation!.Year != CurrentYear.Now(eligibility.Clock, eligibility.Configuration)
            || accreditation.RegistrationId is not { } registrationId
        )
            return (Results.Conflict(NotCurrentYearMessage), null);
        if (
            requireModel
            && await eligibility.Model.LacksAccreditationAsync(accreditation.Id!.Value, services.CancellationToken)
        )
            return (Results.Conflict(NotInModelMessage), null);
        var (band, assumed) = TonnageUpgradeCharges.CurrentBand(accreditation);
        return (null, new Eligible(accreditation, registrationId, band, assumed));
    }

    internal static List<PlannedTonnageBand> HigherBands(PlannedTonnageBand current) =>
        [.. Enum.GetValues<PlannedTonnageBand>().Where(band => TonnageUpgradeCharges.IsUpgrade(current, band))];

    // The registration's tonnage band upgrade requests, newest first, whatever accreditation they belong to.
    private static async Task<List<AccreditationChangeRequest>> TonnageRequestsAsync(
        string organisationId,
        Eligible eligible,
        ChangeServices services
    ) =>
        [
            .. (
                await services.Requests.ListForRegistrationAsync(
                    organisationId,
                    eligible.RegistrationId,
                    eligible.Accreditation.MaterialType,
                    services.CancellationToken
                )
            ).Where(r => r.IsTonnageBandUpgrade),
        ];

    private static AccreditationChangeRequest? DraftOf(List<AccreditationChangeRequest> requests, string applicationId) =>
        requests.Find(r => r.Status == ChangeRequestStatus.InProgress && r.ApplicationId == applicationId);

    // Submitted and not yet decided: granted (Approved), refused (Rejected) or withdrawn requests no longer hold it.
    private static AccreditationChangeRequest? AwaitingDecision(
        List<AccreditationChangeRequest> requests,
        string applicationId
    ) =>
        requests.Find(r =>
            r.Status == ChangeRequestStatus.Submitted
            && r.ApplicationId == applicationId
            && r.TonnageBandUpgrade!.Status.IsActive()
        );

    private static IResult InvalidBand() =>
        Results.ValidationProblem(
            new Dictionary<string, string[]>
            {
                ["requestedBand"] = [SelectHigherBandMessage],
            }
        );

    // AC6: what the landing page's "Upgrade tonnage" link opens. Draft resumes the review page; Unpaid (submitted, not
    // yet paid for) its pay page; Pending (submitted, paid, awaiting a decision) the change list filtered to tonnage;
    // TopBand the highest-band page; None the band selection page.
    private static async Task<IResult> GetStatus(
        string organisationId,
        string applicationId,
        [AsParameters] ChangeServices services,
        [AsParameters] EligibilityServices eligibility,
        IPaymentPersistence payments
    )
    {
        var (error, eligible) = await LoadEligibleAsync(organisationId, applicationId, services, eligibility);
        if (error is not null)
            return error;
        var requests = await TonnageRequestsAsync(organisationId, eligible!, services);

        var (state, request) = await StateOfAsync(requests, applicationId, eligible!, payments, services);

        return Results.Ok(
            new TonnageBandUpgradeStatusView(
                state,
                request?.RequestId,
                eligible!.CurrentBand,
                eligible.BandAssumed,
                HigherBands(eligible.CurrentBand)
            )
        );
    }

    private static async Task<(TonnageBandUpgradeState State, AccreditationChangeRequest? Request)> StateOfAsync(
        List<AccreditationChangeRequest> requests,
        string applicationId,
        Eligible eligible,
        IPaymentPersistence payments,
        ChangeServices services
    )
    {
        if (DraftOf(requests, applicationId) is { } draft)
            return (TonnageBandUpgradeState.Draft, draft);
        if (AwaitingDecision(requests, applicationId) is { } awaiting)
        {
            var paid = await IsPaidForAsync(awaiting, payments, services.CancellationToken);
            return (paid ? TonnageBandUpgradeState.Pending : TonnageBandUpgradeState.Unpaid, awaiting);
        }
        return (eligible.OnTopBand ? TonnageBandUpgradeState.TopBand : TonnageBandUpgradeState.None, null);
    }

    // As the pay pages count it (PaymentRules): paid when a payment covers it or it has been duly made.
    private static async Task<bool> IsPaidForAsync(
        AccreditationChangeRequest request,
        IPaymentPersistence payments,
        CancellationToken cancellationToken
    )
    {
        var item = request.TonnageBandUpgrade!;
        if (item.ChargePence is not > 0)
            return true;
        var records = await payments.ListForItemsAsync([item.ItemId], cancellationToken);
        return PaymentRules.IsItemPaid(item, records);
    }

    private static async Task<IResult> GetDraft(
        string organisationId,
        string applicationId,
        [AsParameters] ChangeServices services,
        [AsParameters] EligibilityServices eligibility
    )
    {
        var (error, eligible) = await LoadEligibleAsync(organisationId, applicationId, services, eligibility);
        if (error is not null)
            return error;
        var draft = DraftOf(await TonnageRequestsAsync(organisationId, eligible!, services), applicationId);
        return draft is null ? Results.NotFound() : Results.Ok(ChangeRequestRules.ToView(draft, eligible!.Accreditation));
    }

    // Starts the draft with the chosen band (201), or resumes the registration's draft with it (200). A draft left on
    // another accreditation of the registration (last year's, which can no longer be submitted) is taken up for this one.
    private static async Task<IResult> StartOrResume(
        string organisationId,
        string applicationId,
        TonnageBandUpgradeBody body,
        [AsParameters] ChangeServices services,
        [AsParameters] EligibilityServices eligibility
    )
    {
        var (error, eligible) = await LoadEligibleAsync(organisationId, applicationId, services, eligibility);
        if (error is not null)
            return error;
        if (BandProblem(eligible!, body) is { } bandProblem)
            return bandProblem;
        var requests = await TonnageRequestsAsync(organisationId, eligible!, services);
        if (AwaitingDecision(requests, applicationId) is not null)
            return Results.Conflict(AwaitingDecisionMessage);

        var accreditation = eligible!.Accreditation;
        var draft = requests.Find(r => r.Status == ChangeRequestStatus.InProgress);
        if (draft is null)
        {
            draft = new AccreditationChangeRequest
            {
                OrganisationId = organisationId,
                ApplicationId = applicationId,
                RegistrationId = eligible.RegistrationId,
                MaterialType = accreditation.MaterialType,
                Year = accreditation.Year,
                AccreditationReference = accreditation.AccreditationReference,
                TonnageBandUpgrade = new TonnageBandUpgradeItem
                {
                    FromBand = eligible.CurrentBand,
                    RequestedBand = body.RequestedBand!.Value,
                    AccreditationApplicationId = applicationId,
                    // Never sent, so Case Management can't hold it.
                    CaseManagementMayHold = false,
                },
            };
            return await services.Requests.InsertAsync(draft, services.CancellationToken)
                ? Results.Created(string.Empty, ChangeRequestRules.ToView(draft, accreditation))
                : Results.Conflict(ConcurrentEditMessage);
        }

        var item = draft.TonnageBandUpgrade!;
        if (draft.IsFixed(item))
            return Results.Conflict(ItemFixedMessage);
        draft.ApplicationId = applicationId;
        draft.AccreditationReference = accreditation.AccreditationReference;
        draft.Year = accreditation.Year;
        item.AccreditationApplicationId = applicationId;
        item.FromBand = eligible.CurrentBand;
        item.RequestedBand = body.RequestedBand!.Value;
        return await SaveAndViewAsync(draft, accreditation, services);
    }

    private static async Task<IResult> SetBand(
        string organisationId,
        string applicationId,
        TonnageBandUpgradeBody body,
        [AsParameters] ChangeServices services,
        [AsParameters] EligibilityServices eligibility
    )
    {
        var (error, eligible) = await LoadEligibleAsync(organisationId, applicationId, services, eligibility);
        if (error is not null)
            return error;
        var draft = DraftOf(await TonnageRequestsAsync(organisationId, eligible!, services), applicationId);
        if (draft is null)
            return Results.NotFound();
        if (BandProblem(eligible!, body) is { } bandProblem)
            return bandProblem;
        var item = draft.TonnageBandUpgrade!;
        // RA-739: Case Management may hold the upgrade as first sent and would replay it, ignoring a new band.
        if (draft.IsFixed(item))
            return Results.Conflict(ItemFixedMessage);
        item.FromBand = eligible!.CurrentBand;
        item.RequestedBand = body.RequestedBand!.Value;
        return await SaveAndViewAsync(draft, eligible.Accreditation, services);
    }

    // 409 on the top band, where no band is higher; 400 for a band that isn't higher than the current one (AC2).
    private static IResult? BandProblem(Eligible eligible, TonnageBandUpgradeBody body)
    {
        if (eligible.OnTopBand)
            return Results.Conflict(TopBandMessage);
        return body.RequestedBand is { } band && TonnageUpgradeCharges.IsUpgrade(eligible.CurrentBand, band)
            ? null
            : InvalidBand();
    }

    private static async Task<IResult> Cancel(
        string organisationId,
        string applicationId,
        [AsParameters] ChangeServices services,
        [AsParameters] EligibilityServices eligibility
    )
    {
        var (error, eligible) = await LoadEligibleAsync(
            organisationId,
            applicationId,
            services,
            eligibility,
            requireModel: false
        );
        if (error is not null)
            return error;
        var draft = DraftOf(await TonnageRequestsAsync(organisationId, eligible!, services), applicationId);
        if (draft is null)
            return Results.NotFound();
        if (draft.IsFixed(draft.TonnageBandUpgrade!))
            return Results.Conflict(ItemFixedMessage);
        return await services.Requests.DeleteDraftAsync(draft, services.CancellationToken)
            ? Results.NoContent()
            : Results.Conflict(ConcurrentEditMessage);
    }

    // Submits the draft as ORS submit does (SubmitDraftAsync): saved as Submitted, sent to Case Management as one
    // upgrade-tonnage-band work item, reopened with a 503 if that fails. The charge is worked out from the band now.
    private static async Task<IResult> Submit(
        string organisationId,
        string applicationId,
        SubmitRequest body,
        [AsParameters] ChangeServices services,
        [AsParameters] SubmitServices submit,
        [AsParameters] EligibilityServices eligibility
    )
    {
        var validation = await submit.Validator.ValidateAsync(body, services.CancellationToken);
        if (!validation.IsValid)
            return Results.ValidationProblem(validation.ToDictionary());

        var (error, eligible) = await LoadEligibleAsync(organisationId, applicationId, services, eligibility);
        if (error is not null)
            return error;
        var requests = await TonnageRequestsAsync(organisationId, eligible!, services);
        var draft = DraftOf(requests, applicationId);
        if (draft is null)
            return Results.NotFound();
        if (AwaitingDecision(requests, applicationId) is not null)
            return Results.Conflict(AwaitingDecisionMessage);

        // The band may have changed since the draft was started (another upgrade granted). An upgrade Case Management
        // may hold is replayed as first sent, so it keeps the band it was sent with.
        var item = draft.TonnageBandUpgrade!;
        if (!draft.IsFixed(item))
        {
            if (!TonnageUpgradeCharges.IsUpgrade(eligible!.CurrentBand, item.RequestedBand))
                return Results.Conflict(NoLongerHigherMessage);
            item.FromBand = eligible.CurrentBand;
        }

        return await SubmitDraftAsync(
            new DraftSubmission(
                draft,
                ChangeRequestApplicant.From(eligible!.Accreditation),
                [],
                eligible.RegistrationId,
                false
            ),
            body,
            services,
            submit
        );
    }
}

/// <summary>RA-497: the band chosen on the selection page.</summary>
public sealed record TonnageBandUpgradeBody(PlannedTonnageBand? RequestedBand);

/// <summary>RA-497: what the landing page's "Upgrade tonnage" link opens (AC6).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum TonnageBandUpgradeState
{
    /// <summary>No upgrade in progress: the band selection page.</summary>
    None,

    /// <summary>A draft: its review page.</summary>
    Draft,

    /// <summary>Submitted and not yet paid for: its pay page.</summary>
    Unpaid,

    /// <summary>Submitted, paid for, awaiting the regulator's decision: the change list filtered to tonnage.</summary>
    Pending,

    /// <summary>Nothing in progress and no higher band: the highest-band page.</summary>
    TopBand,
}

/// <summary>
/// RA-497: the accreditation's tonnage band upgrade state for the landing link, with the request it is about (null for
/// None and TopBand), the current band, whether it was assumed (AC17: none is recorded, so it is "Up to 500 tonnes")
/// and every band higher than it (empty on the top band).
/// </summary>
public sealed record TonnageBandUpgradeStatusView(
    TonnageBandUpgradeState State,
    string? RequestId,
    PlannedTonnageBand CurrentBand,
    bool CurrentBandAssumed,
    List<PlannedTonnageBand> HigherBands
);
