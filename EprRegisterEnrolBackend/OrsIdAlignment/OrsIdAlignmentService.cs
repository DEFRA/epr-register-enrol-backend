using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>An ORS ID alignment request as Re/Ex sends it.</summary>
public sealed record OrsIdAlignmentRequest(string? RequestId, IReadOnlyList<OrsIdPair?>? Pairs, string? Reason);

/// <summary>The Re/Ex admin user the request is made for, from the signed headers.</summary>
public sealed record OrsIdAlignmentUser(string UserId, string? UserName);

/// <summary>Where an alignment writes: legacy, open change requests (with in-year changes on), the model, and its record.</summary>
/// <param name="ChangeRequests">Null with in-year changes off.</param>
/// <param name="ModelWriter">Null unless the domain model is expanded; dual-write is then off and the alignment refused.</param>
public sealed record OrsIdAlignmentWriters(
    IAccreditationApplicationPersistence Applications,
    IChangeRequestPersistence? ChangeRequests,
    OrsIdModelWriter? ModelWriter,
    OrsIdAlignmentRecordStore Records
);

/// <summary>
/// RA-867: applies an ORS ID alignment to a registration: all of it or none of it.
///
/// <list type="number">
///   <item>A malformed request is 400. A request id already applied answers with the result it got, marked
///   <c>changed: false</c>, or is refused (422 <c>request_id_reused</c>) if the body differs.</item>
///   <item>A dry run reads the registration, runs every check (<see cref="OrsIdAlignmentPlanner"/>, then the domain
///   model's: <see cref="OrsIdModelWriter.CheckAsync"/>) and answers with what would change. Nothing is written and
///   nothing is sent.</item>
///   <item>A real run needs dual-write on and legacy writes on, so legacy and the model change in one transaction;
///   otherwise it is 503 <c>alignment_unavailable</c>. In the dual-write unit of work it reads and checks again, then
///   writes legacy (<see cref="OrsIdLegacyWriter"/>), the model (<see cref="OrsIdModelWriter"/>) and the open change
///   requests (<see cref="OrsIdChangeRequestWriter"/>), asks Case Management to correct its copies last, and keeps the
///   request (<see cref="OrsIdAlignmentRecordStore"/>). If Case Management refuses, everything rolls back and the
///   answer is 502 <c>case_management_update_failed</c>; any work items it changed anyway are put back.</item>
///   <item>If the commit itself fails after Case Management applied its part, Case Management is put back too. A
///   put-back names the call it undoes, so Case Management never applies that call to a work item afterwards, even if
///   it is still in flight. Each call has its own id (<see cref="CaseManagementOrsIdCorrection.CallId"/>), so a resend
///   of the same request is a new call that Case Management applies.</item>
///   <item>A registration whose applications hold no Re/Ex registration id cannot be matched to the domain model, so
///   with the model on the alignment is refused (409 <c>registration_id_missing</c>) rather than changing legacy and
///   Case Management alone.</item>
/// </list>
/// </summary>
public sealed class OrsIdAlignmentService(
    OrsIdRegistrationReader reader,
    IDualWriteUnitOfWork unitOfWork,
    OrsIdAlignmentWriters writers,
    ICaseWorkingApiAdapter caseWorking,
    IOptions<DomainModelConfig> domainModel,
    TimeProvider clock,
    ILogger<OrsIdAlignmentService> logger
)
{
    public const string Operation = "OrsIdAlignment";
    public const string Source = "Re/Ex admin";
    public const int MaxReasonLength = 500;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    public async Task<IResult> AlignAsync(
        string registrationNumber,
        OrsIdAlignmentRequest request,
        OrsIdAlignmentUser user,
        bool dryRun,
        CancellationToken cancellationToken
    )
    {
        if (Malformed(request) is { } malformed)
        {
            return Refuse(StatusCodes.Status400BadRequest, malformed);
        }
        var pairs = request.Pairs!.Select(p => p!).ToList();
        var bodyHash = BodyHash(registrationNumber, pairs, request.Reason!);

        if (!dryRun)
        {
            if (!domainModel.Value.DualWrite || !domainModel.Value.LegacyWrites)
            {
                return Refuse(
                    StatusCodes.Status503ServiceUnavailable,
                    Problem(
                        OrsIdProblemKind.Unprocessable,
                        "alignment_unavailable",
                        "ORS IDs can only be corrected while legacy and the domain model are written together."
                    )
                );
            }
            if (await AlreadyAppliedAsync(request.RequestId!, bodyHash, null, cancellationToken) is { } answered)
            {
                return answered;
            }
        }

        var lookup = await reader.ReadAsync(registrationNumber, null, cancellationToken);
        if (NotFoundOrAmbiguous(lookup) is { } unreadable)
        {
            return unreadable;
        }
        var registration = lookup.Registration!;
        var checkedPlan = OrsIdAlignmentPlanner.Plan(registration.Holdings, pairs);
        if (!checkedPlan.IsValid)
        {
            return OrsIdAlignmentProblems.Response(OrsIdAlignmentProblems.StatusFor(checkedPlan.Errors), checkedPlan.Errors);
        }
        if (dryRun)
        {
            try
            {
                await CheckModelAsync(registration, checkedPlan.Plan!, cancellationToken);
            }
            catch (OrsIdAlignmentRefusedException refused)
            {
                return refused.Result;
            }
            return Results.Json(Body(request.RequestId!, registration, checkedPlan.Plan!, dryRun: true), s_json);
        }

        return await ApplyAsync(new Alignment(registrationNumber, request, user, pairs, bodyHash), registration, cancellationToken);
    }

    /// <summary>One checked alignment request: what each attempt of the transaction applies.</summary>
    private sealed record Alignment(
        string RegistrationNumber,
        OrsIdAlignmentRequest Request,
        OrsIdAlignmentUser User,
        List<OrsIdPair> Pairs,
        string Hash
    );

    private async Task<IResult> ApplyAsync(Alignment alignment, OrsIdRegistration readBefore, CancellationToken cancellationToken)
    {
        // Every correction sent to Case Management, kept across the transaction's retries. If the alignment does not
        // commit, for any reason, each is sent back reversed: always safe, as Case Management leaves a site already
        // holding the ID it is asked for unchanged.
        var sentToCaseManagement = new List<CaseManagementOrsIdCorrection>();
        var committed = false;
        var latest = readBefore.Applications[^1];

        try
        {
            var result = await unitOfWork.RunAsync(
                Operation,
                latest.Id.ToString()!,
                (session, token) => ApplyInTransactionAsync(alignment, sentToCaseManagement, session, token),
                cancellationToken
            );
            committed = result is IStatusCodeHttpResult { StatusCode: null or < 300 };
            return result;
        }
        finally
        {
            if (!committed)
            {
                foreach (var correction in sentToCaseManagement)
                {
                    await PutBackAsync(correction, alignment.User);
                }
            }
        }
    }

    private async Task<IResult> ApplyInTransactionAsync(
        Alignment alignment,
        List<CaseManagementOrsIdCorrection> sentToCaseManagement,
        IClientSessionHandle? session,
        CancellationToken token
    )
    {
        var (registrationNumber, request, user, pairs, bodyHash) = alignment;
        if (await AlreadyAppliedAsync(request.RequestId!, bodyHash, session, token) is { } answered)
        {
            return answered;
        }

        var lookup = await reader.ReadAsync(registrationNumber, session, token);
        if (NotFoundOrAmbiguous(lookup) is not null)
        {
            throw OrsIdAlignmentRefusedException.ConcurrentChange(
                "The registration changed while its ORS IDs were being corrected."
            );
        }
        var registration = lookup.Registration!;
        var checkedPlan = OrsIdAlignmentPlanner.Plan(registration.Holdings, pairs);
        if (!checkedPlan.IsValid)
        {
            throw new OrsIdAlignmentRefusedException(OrsIdAlignmentProblems.StatusFor(checkedPlan.Errors), checkedPlan.Errors);
        }
        var plan = checkedPlan.Plan!;
        var newIds = NewIds(plan);

        // Built before the change requests are rewritten: Case Management holds the sites as they were.
        // A fresh id for each call: a put-back marks the call it undoes, and a resend must not look like that call.
        var correction = CaseManagementCorrection(
            registration,
            newIds,
            request.Reason!,
            CaseManagementOrsIdCorrection.CallId(request.RequestId!)
        );

        await OrsIdLegacyWriter.WriteAsync(writers.Applications, registration.Applications, newIds, session, token);
        if (writers.ModelWriter is not null)
        {
            await writers.ModelWriter.WriteAsync(
                RequireRegistrationId(registration),
                newIds,
                plan.Released,
                new OrsIdChangeContext(user.UserId, request.Reason!),
                session ?? throw new InvalidOperationException("The domain model is written inside a transaction."),
                token
            );
        }
        if (writers.ChangeRequests is not null)
        {
            await OrsIdChangeRequestWriter.WriteAsync(writers.ChangeRequests, registration.ChangeRequests, newIds, session, token);
        }

        if (correction.WorkItems.Count > 0)
        {
            sentToCaseManagement.Add(correction);
            var answer = await caseWorking.CorrectOrsIdsAsync(correction, user.UserId, user.UserName, token);
            if (!answer.Applied)
            {
                throw new OrsIdAlignmentRefusedException(
                    StatusCodes.Status502BadGateway,
                    Problem(
                        OrsIdProblemKind.Unprocessable,
                        "case_management_update_failed",
                        "Case Management could not be updated, so nothing was changed. Send the same request again."
                    )
                );
            }
        }

        var body = Body(request.RequestId!, registration, plan, dryRun: false);
        await writers.Records.InsertAsync(
            new OrsIdAlignmentRecord
            {
                RequestId = request.RequestId!,
                RegistrationNumber = registrationNumber,
                BodyHash = bodyHash,
                ResultJson = JsonSerializer.Serialize(body, s_json),
                AppliedAt = clock.GetUtcNow().UtcDateTime,
                AppliedBy = user.UserId,
            },
            session,
            token
        );
        logger.LogInformation(
            "ORS IDs corrected on registration {RegistrationNumber}: {Pairs} pairs, request {RequestId}",
            registrationNumber,
            pairs.Count,
            request.RequestId
        );
        return Results.Json(body, s_json);
    }

    // The model's own checks, for a dry run, so it answers as the real run would.
    private async Task CheckModelAsync(OrsIdRegistration registration, OrsIdAlignmentPlan plan, CancellationToken cancellationToken)
    {
        if (writers.ModelWriter is null)
        {
            return;
        }
        await writers.ModelWriter.CheckAsync(RequireRegistrationId(registration), NewIds(plan), plan.Released, null, cancellationToken);
    }

    // With the domain model on, an application with no Re/Ex registration id cannot be matched to it.
    private static string RequireRegistrationId(OrsIdRegistration registration) =>
        registration.RegistrationId
        ?? throw new OrsIdAlignmentRefusedException(
            StatusCodes.Status409Conflict,
            Problem(
                OrsIdProblemKind.Conflict,
                "registration_id_missing",
                "The applications with this registration number hold no Re/Ex registration id, so the domain model cannot be corrected with them. Fix it by hand."
            )
        );

    // Best effort, and never cancelled: the caller may have given up, but Case Management must not keep a correction
    // Reg-Accred rolled back. A failure is logged; a resend of the same request brings everything into line.
    private async Task PutBackAsync(CaseManagementOrsIdCorrection correction, OrsIdAlignmentUser user)
    {
        var reversed = await caseWorking.CorrectOrsIdsAsync(
            correction.Reversed([.. correction.WorkItems.Select(w => w.WorkItemId)]),
            user.UserId,
            user.UserName,
            CancellationToken.None
        );
        if (!reversed.Applied)
        {
            logger.LogError(
                "Case Management may keep ORS ID corrections on {Count} work items that Reg-Accred rolled back; a resend of the same request brings them into line",
                correction.WorkItems.Count
            );
        }
    }

    private async Task<IResult?> AlreadyAppliedAsync(
        string requestId,
        string bodyHash,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var record = await writers.Records.GetAsync(requestId, session, cancellationToken);
        if (record is null)
        {
            return null;
        }
        if (record.BodyHash != bodyHash)
        {
            return Refuse(
                StatusCodes.Status422UnprocessableEntity,
                Problem(
                    OrsIdProblemKind.Unprocessable,
                    "request_id_reused",
                    "This request id was already applied with a different body."
                )
            );
        }
        var replay = JsonNode.Parse(record.ResultJson)!.AsObject();
        replay["changed"] = false;
        return Results.Json(replay, s_json);
    }

    private static IResult? NotFoundOrAmbiguous(OrsIdRegistrationLookup lookup) =>
        lookup.Outcome switch
        {
            OrsIdRegistrationLookupOutcome.NotFound => Refuse(
                StatusCodes.Status404NotFound,
                Problem(OrsIdProblemKind.Unprocessable, "registration_not_found", "No registration has this as its current number.")
            ),
            OrsIdRegistrationLookupOutcome.Ambiguous => Refuse(
                StatusCodes.Status409Conflict,
                Problem(
                    OrsIdProblemKind.Conflict,
                    "registration_ambiguous",
                    "Applications with this registration number belong to more than one registration. Fix it by hand."
                )
            ),
            _ => null,
        };

    private static OrsIdProblem? Malformed(OrsIdAlignmentRequest request)
    {
        if (!Guid.TryParse(request.RequestId, out _))
        {
            return Problem(OrsIdProblemKind.Invalid, "invalid_request_id", "requestId must be a UUID.");
        }
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Problem(OrsIdProblemKind.Invalid, "reason_required", "A reason is required.");
        }
        if (request.Reason.Length > MaxReasonLength)
        {
            return Problem(OrsIdProblemKind.Invalid, "reason_too_long", $"The reason must be {MaxReasonLength} characters or fewer.");
        }
        if (request.Pairs is null || request.Pairs.Count == 0 || request.Pairs.Any(p => p is null))
        {
            return Problem(OrsIdProblemKind.Invalid, "pairs_required", "At least one from/to pair is required.");
        }
        return null;
    }

    private static Dictionary<string, string> NewIds(OrsIdAlignmentPlan plan) =>
        plan.Pairs.Where(p => p.To != p.From).ToDictionary(p => p.From, p => p.To, StringComparer.Ordinal);

    /// <summary>
    /// Every Case Management work item holding a corrected ORS, as Case Management holds its sites: a live application's
    /// work item under its legacy site ids, and every change request item's own work item (closed ones included) under
    /// the item's site id. A new ORS's item still in flight is left out: it is pending and not rewritten here.
    /// </summary>
    private static CaseManagementOrsIdCorrection CaseManagementCorrection(
        OrsIdRegistration registration,
        IReadOnlyDictionary<string, string> newIds,
        string reason,
        string callId
    )
    {
        var workItems = new List<CaseManagementOrsIdWorkItem>();
        foreach (var application in registration.LiveApplications)
        {
            if (application.CaseManagementWorkItemId is not { } workItemId)
            {
                continue;
            }
            // Case Management was sent only the application's selected sites (HttpCaseWorkingApiAdapter).
            var sites = (application.OverseasSites?.Sites ?? [])
                .Where(s => s.Selected && s.OrsId is not null && newIds.ContainsKey(s.OrsId))
                .Select(s => new CaseManagementOrsIdSite(s.SiteId.ToString(System.Globalization.CultureInfo.InvariantCulture), s.OrsId!, newIds[s.OrsId!]))
                .ToList();
            if (sites.Count > 0)
            {
                workItems.Add(new CaseManagementOrsIdWorkItem(workItemId, sites));
            }
        }
        foreach (var item in registration.ChangeRequests.SelectMany(r => r.Sites))
        {
            if (
                item.CaseManagementWorkItemId is { } workItemId
                && OrsIdChangeRequestWriter.FollowsItsOrs(item)
                && item.OrsId is { } orsId
                && newIds.TryGetValue(orsId, out var to)
            )
            {
                workItems.Add(
                    new CaseManagementOrsIdWorkItem(
                        workItemId,
                        [new CaseManagementOrsIdSite(item.SiteId.ToString(System.Globalization.CultureInfo.InvariantCulture), orsId, to)]
                    )
                );
            }
        }
        return new CaseManagementOrsIdCorrection(reason, Source, MergeByWorkItem(workItems), callId);
    }

    // Case Management takes each work item once. Every change-request item has its own work item, so a repeat is not
    // expected; if one happens, its sites are merged rather than dropped, so no site goes uncorrected.
    private static List<CaseManagementOrsIdWorkItem> MergeByWorkItem(List<CaseManagementOrsIdWorkItem> workItems) =>
        [
            .. workItems
                .GroupBy(w => w.WorkItemId)
                .Select(g => new CaseManagementOrsIdWorkItem(g.Key, [.. g.SelectMany(w => w.Sites).Distinct()])),
        ];

    private static object Body(string requestId, OrsIdRegistration registration, OrsIdAlignmentPlan plan, bool dryRun)
    {
        var changedOldIds = plan.SiteChanges.Select(c => c.Site.OrsId).ToHashSet(StringComparer.Ordinal);
        return new
        {
            requestId,
            dryRun,
            changed = plan.Changed,
            registrationNumber = registration.RegistrationNumber,
            pairs = plan.Pairs.Select(p => new
            {
                from = p.From,
                to = p.To,
                outcome = p.Outcome.ToString().ToLowerInvariant(),
                siteName = p.SiteName,
                country = p.Country,
                years = p.Years,
            }),
            released = plan.Released.Select(d => d.OrsId),
            warnings = plan.Warnings.Select(OrsIdAlignmentProblems.Item),
            applications = registration
                .LiveApplications.Where(a => (a.OverseasSites?.Sites ?? []).Any(s => changedOldIds.Contains(s.OrsId)))
                .Select(a => new
                {
                    applicationReference = a.ApplicationReference,
                    accreditationNumber = a.AccreditationReference,
                    year = a.Year,
                }),
        };
    }

    // The registration number is part of it, so a request id applied for one registration is not an answer for another.
    private static string BodyHash(string registrationNumber, IEnumerable<OrsIdPair> pairs, string reason)
    {
        var canonical = JsonSerializer.Serialize(
            new
            {
                registrationNumber,
                pairs = pairs.Select(p => new { from = p.From, to = string.IsNullOrWhiteSpace(p.To) ? null : p.To }),
                reason,
            }
        );
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static OrsIdProblem Problem(OrsIdProblemKind kind, string code, string detail) => new(kind, code, detail, []);

    private static IResult Refuse(int statusCode, OrsIdProblem problem) =>
        OrsIdAlignmentProblems.Response(statusCode, [problem]);
}
