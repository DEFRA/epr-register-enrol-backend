using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of one pass of the interim site renumbering sender (RA-872).</summary>
public sealed record InterimSiteRenumberingSendResult(int Done, int NeedsAttention, int StillPending);

/// <summary>
/// RA-872: asks Case Management to renumber its work items for each pending interim site renumbering, outside the
/// migration's transaction, and records what came of it.
/// <list type="bullet">
///   <item>The work items are worked out when it is sent, from the holding legacy applications and their change
///   requests (<see cref="InterimSiteRenumberingWorkItems"/>), so it names the work items as they are then.</item>
///   <item>Every work item settled (renumbered, already right, or closed and left alone by Case Management's setting):
///   Done. None holds the site: Done, as there is nothing to renumber.</item>
///   <item>Case Management answered but could not settle a work item (missing, or holding some other number):
///   NeedsAttention, for a person, as sending it again would not change that.</item>
///   <item>Case Management could not be asked, or a read failed: still Pending, and sent again on a later pass.</item>
/// </list>
/// Case Management changes nothing on a resend, so two instances sending the same renumbering is harmless.
/// </summary>
public sealed class InterimSiteRenumberingSender(
    ApplicationGroupStores stores,
    IAccreditationApplicationPersistence applications,
    ICaseWorkingApiAdapter caseWorking,
    IMongoDbClientFactory clientFactory,
    TimeProvider clock,
    ILogger<InterimSiteRenumberingSender> logger,
    IChangeRequestPersistence? changeRequests = null
)
{
    public const string Reason = "The domain model migration renumbered the interim site";
    public const string Source = "Domain model migration";

    /// <summary>
    /// After this many sends that did not reach Case Management, a renumbering needs attention: it is no longer a
    /// passing outage (passes run every minute, least recently tried first) and a person must look. High enough that a
    /// Case Management deploy or short outage does not turn every row over to a person.
    /// </summary>
    public const int MaxAttemptsBeforeAttention = 50;

    /// <summary>How many pending renumberings one pass sends.</summary>
    internal int BatchSize { get; init; } = 50;

    public async Task<InterimSiteRenumberingSendResult> SendPendingAsync(CancellationToken cancellationToken)
    {
        var pending = await stores.Renumberings.ListPendingAsync(BatchSize, cancellationToken);
        if (pending.Count == 0)
        {
            return new InterimSiteRenumberingSendResult(0, 0, 0);
        }

        var done = 0;
        var attention = 0;
        var stillPending = 0;
        using var session = await clientFactory.GetClient().StartSessionAsync(cancellationToken: cancellationToken);
        foreach (var renumbering in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (status, lastError) = GiveUpAfterTheLastAttempt(
                renumbering,
                await SendAsync(renumbering, session, cancellationToken)
            );
            await stores.Renumberings.RecordSendAsync(
                renumbering,
                status,
                lastError,
                clock.GetUtcNow().UtcDateTime,
                cancellationToken
            );
            switch (status)
            {
                case InterimSiteRenumberingStatus.Done:
                    done++;
                    break;
                case InterimSiteRenumberingStatus.NeedsAttention:
                    attention++;
                    // Ids and outcomes only: no personal data. A person settles it in Case Management.
                    logger.LogError(
                        "Case Management could not renumber interim site {OldSiteNumber} on ORS {OrsId} (renumbering {RenumberingId}): {LastError}",
                        renumbering.OldSiteNumber,
                        renumbering.OrsId,
                        renumbering.Id,
                        lastError
                    );
                    break;
                default:
                    stillPending++;
                    break;
            }
        }

        logger.LogInformation(
            "InterimSiteRenumberingSender pass: {Done} done, {NeedsAttention} need attention, {StillPending} still pending",
            done,
            attention,
            stillPending
        );
        return new InterimSiteRenumberingSendResult(done, attention, stillPending);
    }

    /// <summary>
    /// The final resend before phase 5 (<see cref="InterimSiteRenumberingOptions.ResendDoneBefore"/>): puts every
    /// renumbering done before <paramref name="cutoff"/> back to pending, for the next pass to send. One that needs
    /// attention is left for a person. A cutoff still in the future is ignored, as what it finished meanwhile would
    /// otherwise be sent again on every pass until it passed. Returns how many were put back.
    /// </summary>
    public async Task<long> ResendDoneBeforeAsync(DateTimeOffset? cutoff, CancellationToken cancellationToken)
    {
        if (cutoff is not { } at)
        {
            return 0;
        }
        if (at > clock.GetUtcNow())
        {
            logger.LogWarning(
                "InterimSiteRenumbering ResendDoneBefore {Cutoff} is in the future; nothing is resent until it has passed",
                at
            );
            return 0;
        }

        var requeued = await stores.Renumberings.RequeueDoneBeforeAsync(at.UtcDateTime, cancellationToken);
        if (requeued > 0)
        {
            logger.LogInformation(
                "Resending {Count} interim site renumbering(s) done before {Cutoff} to Case Management",
                requeued,
                at
            );
        }
        return requeued;
    }

    /// <summary>How many renumberings Case Management has still to be told about, for readiness.</summary>
    public Task<(long Pending, long NeedsAttention)> CountUnsettledAsync(CancellationToken cancellationToken) =>
        stores.Renumberings.CountUnsettledAsync(cancellationToken);

    private async Task<(InterimSiteRenumberingStatus Status, string? LastError)> SendAsync(
        InterimSiteRenumbering renumbering,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        List<CaseManagementInterimSiteWorkItem> workItems;
        try
        {
            var holders = await HoldersAsync(renumbering, session, cancellationToken);
            workItems = InterimSiteRenumberingWorkItems.For(
                renumbering,
                holders,
                await ModelOrsSiteIdsAsync(renumbering, session, cancellationToken),
                await ChangeRequestsAsync(holders, cancellationToken)
            );
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "InterimSiteRenumberingSender could not read renumbering {RenumberingId}'s work items: error {Error}",
                renumbering.Id,
                MongoErrors.Describe(ex)
            );
            return (InterimSiteRenumberingStatus.Pending, MongoErrors.Kind(ex));
        }

        if (workItems.Count == 0)
        {
            return (InterimSiteRenumberingStatus.Done, null);
        }

        var result = await caseWorking.RenumberInterimSitesAsync(
            new CaseManagementInterimSiteRenumbering(Reason, Source, renumbering.Id.ToString(), workItems),
            cancellationToken
        );
        if (!result.Reached)
        {
            return (InterimSiteRenumberingStatus.Pending, result.Detail);
        }
        LogSitesNotHeld(renumbering, result);
        if (result.Settled)
        {
            return (InterimSiteRenumberingStatus.Done, null);
        }

        var unsettled = result.Outcomes.Where(o => o.Outcome is not ("updated" or "unchanged" or "skipped-closed"));
        return (InterimSiteRenumberingStatus.NeedsAttention, string.Join("; ", unsettled.Select(o => $"{o.Outcome}: {o.WorkItemId}")));
    }

    // Work items are snapshots, so one not holding a site the ORS has now is expected: logged for the record (ids and
    // numbers only), never a reason to stop the renumbering settling.
    private void LogSitesNotHeld(InterimSiteRenumbering renumbering, CaseManagementInterimSiteRenumberingResult result)
    {
        foreach (var outcome in result.Outcomes.Where(o => o.NotHeldSiteIds.Count > 0))
        {
            logger.LogInformation(
                "Case Management work item {WorkItemId} does not hold interim site(s) {SiteIds} of renumbering {RenumberingId} ({OldSiteNumber} to {NewSiteNumber}); left alone",
                outcome.WorkItemId,
                string.Join(", ", outcome.NotHeldSiteIds),
                renumbering.Id,
                renumbering.OldSiteNumber,
                renumbering.NewSiteNumber
            );
        }
    }

    // A send that did not reach Case Management, on the last allowed attempt, is handed to a person.
    private static (InterimSiteRenumberingStatus Status, string? LastError) GiveUpAfterTheLastAttempt(
        InterimSiteRenumbering renumbering,
        (InterimSiteRenumberingStatus Status, string? LastError) sent
    ) =>
        sent.Status == InterimSiteRenumberingStatus.Pending && renumbering.Attempts + 1 >= MaxAttemptsBeforeAttention
            ? (
                InterimSiteRenumberingStatus.NeedsAttention,
                $"gave up after {MaxAttemptsBeforeAttention} attempts: {sent.LastError}"
            )
            : sent;

    // For each holding application, the legacy site ids its model Application maps to the renumbering's ORS: how a
    // legacy ORS without an ORS ID (never stamped with its model ORS) is told from another without one.
    private async Task<Dictionary<ObjectId, IReadOnlySet<int>>> ModelOrsSiteIdsAsync(
        InterimSiteRenumbering renumbering,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var versions = await stores.Applications.Versions.FindAllCurrentAsync(
            Builders<ApplicationEntity>.Filter.In(a => a.EntityId, renumbering.ApplicationIds),
            session,
            cancellationToken
        );
        return versions.ToDictionary(
            a => a.EntityId,
            a =>
                (IReadOnlySet<int>)(
                    (a.Details as AccreditationDetails)
                        ?.ApplicationOverseasSites.Where(e => e.OverseasSiteId == renumbering.OverseasSiteId)
                        .Select(e => e.SiteId)
                        .ToHashSet()
                    ?? []
                )
        );
    }

    private async Task<List<AccreditationApplicationModel>> HoldersAsync(
        InterimSiteRenumbering renumbering,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var holders = new List<AccreditationApplicationModel>();
        foreach (var id in renumbering.ApplicationIds)
        {
            if (await applications.GetByObjectIdAsync(id, session, cancellationToken) is { } application)
            {
                holders.Add(application);
            }
        }
        return holders;
    }

    // With in-year changes off there are no change requests, so only the applications' own work items hold the site.
    private async Task<List<AccreditationChangeRequest>> ChangeRequestsAsync(
        List<AccreditationApplicationModel> holders,
        CancellationToken cancellationToken
    )
    {
        if (changeRequests is null)
        {
            return [];
        }

        var requests = new Dictionary<string, AccreditationChangeRequest>();
        foreach (var application in holders)
        {
            var found = application.RegistrationId is { } registrationId
                ? await changeRequests.ListForRegistrationAsync(
                    application.OrganisationId,
                    registrationId,
                    application.MaterialType,
                    cancellationToken
                )
                : await changeRequests.ListAsync(application.OrganisationId, application.Id!.Value.ToString(), cancellationToken);
            foreach (var request in found)
            {
                requests.TryAdd(request.RequestId, request);
            }
        }
        return [.. requests.Values];
    }
}

/// <summary>
/// RA-872: sends pending interim site renumberings to Case Management in the background, every
/// <see cref="Interval"/>. A failed pass does not stop the backend or the loop: what it did not settle stays pending.
/// </summary>
public sealed class InterimSiteRenumberingSenderService(
    IServiceProvider services,
    TimeProvider clock,
    IOptions<InterimSiteRenumberingOptions> options,
    InterimSiteRenumberingHealth health,
    ILogger<InterimSiteRenumberingSenderService> logger
) : BackgroundService
{
    internal TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var sender = services.GetRequiredService<InterimSiteRenumberingSender>();
                await sender.ResendDoneBeforeAsync(options.Value.ResendDoneBefore, stoppingToken);
                await sender.SendPendingAsync(stoppingToken);
                var (pending, needsAttention) = await sender.CountUnsettledAsync(stoppingToken);
                health.Record(pending, needsAttention);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("InterimSiteRenumberingSender pass stopped: error {Error}", MongoErrors.Describe(ex));
                // Readiness must not keep an earlier Healthy while passes are failing.
                health.RecordFailure(MongoErrors.Kind(ex));
            }

            try
            {
                await Task.Delay(Interval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
