using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-834: an offline payment (bank transfer) is only known once a regulator duly makes the application in Case
/// Management with the date it was paid. Each duly making records its own payment for that one application, unless
/// the application has already been paid (by GOV.UK Pay, or a repeat of the same push).
/// </summary>
public static class OfflinePaymentRecorder
{
    public static async Task RecordFromDulyMadeAsync(
        IServiceProvider services,
        AccreditationChangeRequest request,
        DulyMadePayment dulyMade,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var (workItemId, paymentDate, recordedById, recordedByName) = dulyMade;
        if (services.GetService<IPaymentPersistence>() is not { } payments)
            return;
        var item = request.Sites.SingleOrDefault(s => s.CaseManagementWorkItemId == workItemId);
        if (item?.ChargePence is not > 0)
            return;

        var previous = await payments.ListForItemAsync(item.ItemId, cancellationToken);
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
            : await services
                .GetRequiredService<IAccreditationApplicationPersistence>()
                .GetByIdAsync(request.OrganisationId, request.ApplicationId);
        var regulator =
            PaymentEndpoints.RegulatorFor(accreditation?.Nation)
            ?? new PaymentRegulator { Code = "Other", Nation = accreditation?.Nation?.ToString() ?? "Unknown" };

        var now = DateTime.UtcNow;
        var paidAt = paymentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var payment = new PaymentRecord
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = request.OrganisationId,
            Purpose = "OrsChange",
            Regulator = regulator,
            SubmissionReference = request.SubmissionReference,
            Attempt = previous.Count + 1,
            Applications =
            [
                new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink
                    {
                        RequestId = request.RequestId,
                        ItemId = item.ItemId,
                        RequestVersion = request.Version,
                    },
                    ApplicationReference = item.CaseManagementReference,
                    WorkItemId = workItemId,
                    Label = item.OrsId is null ? item.SiteName : $"{item.SiteName} ({item.OrsId})",
                    ChargePence = item.ChargePence.Value,
                },
            ],
            AmountPence = item.ChargePence.Value,
            PaymentReference = request.PaymentReference,
            Method = PaymentMethod.Offline,
            Status = PaymentStatus.Received,
            Finished = true,
            Paid = true,
            PaidAmountPence = item.ChargePence.Value,
            PaidAt = paidAt,
            Offline = new OfflinePaymentDetails
            {
                Channel = "BankTransfer",
                ReceivedDate = paidAt,
                RecordedBy = recordedById,
                RecordedByName = recordedByName,
                RecordedVia = "RegulatorFrontend",
                DulyMadeAt = now,
            },
            History =
            [
                new PaymentHistoryEntry
                {
                    At = now,
                    Source = PaymentHistorySources.DulyMade,
                    Status = PaymentStatus.Received,
                },
            ],
            InitiatedBy = recordedById,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // The one-paid-payment-per-item index refuses a second, so a retried push writes nothing new.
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