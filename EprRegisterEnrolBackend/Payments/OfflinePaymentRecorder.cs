using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-723: an offline payment (bank transfer) is only known once a regulator duly makes the application in Case
/// Management with the date it was paid. Each duly making records its own payment for that one application, unless
/// the application has already been paid (by GOV.UK Pay, or a repeat of the same push).
/// </summary>
public sealed class OfflinePaymentRecorder(
    IPaymentPersistence payments,
    IAccreditationApplicationPersistence applications,
    TimeProvider clock,
    ILogger<OfflinePaymentRecorder> logger
)
{
    public async Task RecordFromDulyMadeAsync(
        AccreditationChangeRequest request,
        DulyMadePayment dulyMade,
        CancellationToken cancellationToken
    )
    {
        var (workItemId, paymentDate, recordedById, recordedByName) = dulyMade;
        var item = request.Sites.SingleOrDefault(s => s.CaseManagementWorkItemId == workItemId);
        if (item?.ChargePence is not > 0)
            return;

        var previous = await payments.ListForItemsAsync([item.ItemId], cancellationToken);
        if (previous.Exists(p => p.Paid))
        {
            logger.LogInformation(
                "Duly made work item {WorkItemId} is already paid; no offline payment recorded",
                workItemId
            );
            return;
        }

        var accreditation = request.ApplicationId is null
            ? null
            : await applications.GetByIdAsync(request.OrganisationId, request.ApplicationId);
        var regulator =
            PaymentRules.RegulatorFor(accreditation?.Nation)
            ?? new PaymentRegulator { Code = "Other", Nation = accreditation?.Nation?.ToString() ?? "Unknown" };

        var now = clock.GetUtcNow().UtcDateTime;
        var paidAt = paymentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var payment = PaymentRecords.New(
            request,
            [item],
            regulator,
            previous.Count + 1,
            new NewPayment(PaymentMethod.Offline, PaymentStatus.Received, request.PaymentReference),
            now
        );
        payment.Finished = true;
        payment.Paid = true;
        payment.PaidAmountPence = item.ChargePence.Value;
        payment.PaidAt = paidAt;
        payment.Offline = new OfflinePaymentDetails
        {
            Channel = "BankTransfer",
            ReceivedDate = paidAt,
            RecordedBy = recordedById,
            RecordedByName = recordedByName,
            RecordedVia = "RegulatorFrontend",
            DulyMadeAt = now,
        };
        payment.History =
        [
            new PaymentHistoryEntry
            {
                At = now,
                Source = PaymentHistorySources.DulyMade,
                Status = PaymentStatus.Received,
            },
        ];
        payment.InitiatedBy = recordedById;

        // The one-paid-payment-per-item index refuses a second, so a retried push writes nothing new. RA-844: the
        // payments dashboard counts bank transfers from this line's wording (see docs/monitoring.md).
        if (await payments.InsertAsync(payment, cancellationToken))
            logger.LogInformation(
                "Offline payment {PaymentId} recorded for duly made work item {WorkItemId}",
                payment.PaymentId,
                workItemId
            );
    }
}

/// <summary>What Case Management's duly-made push says about the payment: its date and who recorded it.</summary>
public sealed record DulyMadePayment(
    Guid WorkItemId,
    DateOnly PaymentDate,
    string? RecordedById,
    string? RecordedByName
);
