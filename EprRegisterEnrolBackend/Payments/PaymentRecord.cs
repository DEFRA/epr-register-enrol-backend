using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-600: one payment attempt in the <c>payments</c> collection. A GOV.UK Pay attempt covers every application in
/// the submission; an offline payment (recorded when an application is duly made) covers exactly one. See the
/// "GOV.UK Pay: payments collection (draft schema)" Confluence page.
/// </summary>
[BsonIgnoreExtraElements]
public class PaymentRecord
{
    public const int CurrentSchemaVersion = 1;

    [BsonId]
    public ObjectId Id { get; set; }

    /// <summary>Our id for the payment. Never put in a URL.</summary>
    public required string PaymentId { get; set; }

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Concurrency check: bumped on every update, which is refused if it moved since the read.</summary>
    public long Version { get; set; }

    public required string OrganisationId { get; set; }

    /// <summary>The ApplicationType being paid for, such as OrsChange.</summary>
    public required string Purpose { get; set; }

    public required PaymentRegulator Regulator { get; set; }

    /// <summary>The batch: Case Management's submission reference. Null while submission to Case Management is off.</summary>
    public string? SubmissionReference { get; set; }

    public int Attempt { get; set; } = 1;

    public List<PaymentApplication> Applications { get; set; } = [];

    public int AmountPence { get; set; }
    public string Currency { get; set; } = "GBP";
    public string? PaymentReference { get; set; }
    public string? Description { get; set; }

    [BsonRepresentation(BsonType.String)]
    public PaymentMethod Method { get; set; }

    [BsonRepresentation(BsonType.String)]
    public PaymentStatus Status { get; set; }

    public bool Finished { get; set; }

    /// <summary>
    /// An unfinished attempt GOV.UK Pay has given an id: one it can be asked about, or asked to cancel. Not stored.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool IsOpenInGovPay => !Finished && GovUkPay?.PaymentId is not null;

    /// <summary>True for Succeeded and Received, for the one-payment-per-application index.</summary>
    public bool Paid { get; set; }

    public int? PaidAmountPence { get; set; }
    public DateTime? PaidAt { get; set; }

    public GovUkPayDetails? GovUkPay { get; set; }
    public OfflinePaymentDetails? Offline { get; set; }

    public List<PaymentHistoryEntry> History { get; set; } = [];

    public string? InitiatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class PaymentRegulator
{
    public required string Code { get; set; }
    public required string Nation { get; set; }
}

public class PaymentApplication
{
    public required PaymentLegacyLink Legacy { get; set; }

    /// <summary>The application in the new domain model. Null until change requests are written to it.</summary>
    public PaymentModelLink? Model { get; set; }

    public string? ApplicationReference { get; set; }

    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid? WorkItemId { get; set; }

    public string? Label { get; set; }
    public int ChargePence { get; set; }

    /// <summary>When Case Management was told this work item has been paid by card. Null until then.</summary>
    public DateTime? CaseManagementNotifiedAt { get; set; }

    /// <summary>
    /// When Case Management refused the card payment notice as invalid (400). It is not sent again: the work item
    /// needs marking as paid by hand. Null unless refused.
    /// </summary>
    public DateTime? CaseManagementRejectedAt { get; set; }
}

public class PaymentLegacyLink
{
    public required string RequestId { get; set; }

    [BsonGuidRepresentation(GuidRepresentation.Standard)]
    public Guid ItemId { get; set; }

    public long RequestVersion { get; set; }
}

public class PaymentModelLink
{
    public ObjectId EntityId { get; set; }
    public long Version { get; set; }
}

public class GovUkPayDetails
{
    public string? PaymentId { get; set; }

    /// <summary>
    /// RA-860: the GOV.UK Pay service, by agency (EA or NRW), the attempt was sent to; its status is asked of the same
    /// one. Null on payments made before it was recorded, until <see cref="GovUkPayServiceBackfill"/> sets it.
    /// </summary>
    public string? Service { get; set; }

    /// <summary>test or live: which kind of key created the payment.</summary>
    public required string Account { get; set; }

    public required string ReturnTokenHash { get; set; }
    public DateTime? CreatedDate { get; set; }
    public GovUkPayState? State { get; set; }
    public string? WalletType { get; set; }

    /// <summary>The last body GOV.UK Pay sent, redacted.</summary>
    public BsonDocument? LastResponse { get; set; }

    public DateTime? LastCheckedAt { get; set; }

    /// <summary>
    /// RA-920: when the service asked GOV.UK Pay to cancel this attempt so the operator could start a new one; saved
    /// before GOV.UK Pay is asked. Whichever check then records it as CancelledByService logs it as cancelled to start
    /// a new payment, not as a failure. Null unless the service cancelled it.
    /// </summary>
    public DateTime? CancelRequestedAt { get; set; }

    /// <summary>
    /// RA-920: why the service cancelled this attempt, saved with <see cref="CancelRequestedAt"/>: so the operator could
    /// start a new card payment, or because they chose to pay by bank transfer instead. Null on a cancel saved before
    /// the reason was recorded, which was always for a new payment.
    /// </summary>
    [BsonRepresentation(BsonType.String)]
    public CancelReason? CancelReason { get; set; }
}

public class GovUkPayState
{
    public string? Status { get; set; }
    public bool Finished { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }
}

public class OfflinePaymentDetails
{
    public string Channel { get; set; } = "BankTransfer";
    public DateTime ReceivedDate { get; set; }
    public string? Comments { get; set; }
    public string? RecordedBy { get; set; }
    public string? RecordedByName { get; set; }
    public string? RecordedVia { get; set; }
    public DateTime DulyMadeAt { get; set; }
}

public class PaymentHistoryEntry
{
    public DateTime At { get; set; }
    public required string Source { get; set; }

    [BsonRepresentation(BsonType.String)]
    public PaymentStatus Status { get; set; }

    public PaymentHistoryGovUkPay? GovUkPay { get; set; }
}

public class PaymentHistoryGovUkPay
{
    public int HttpStatus { get; set; }
    public BsonDocument? Body { get; set; }
}

public enum PaymentMethod
{
    GovUkPay,
    Offline,
}

/// <summary>RA-920: why the service asked GOV.UK Pay to cancel an unfinished attempt.</summary>
public enum CancelReason
{
    /// <summary>The operator chose Pay by card again, so a new attempt could start.</summary>
    NewPayment,

    /// <summary>The operator chose to pay by bank transfer instead.</summary>
    BankTransfer,
}

public enum PaymentStatus
{
    Created,
    InProgress,
    Succeeded,
    Declined,
    Expired,
    CancelledByUser,
    CancelledByService,
    Error,
    Unknown,
    Received,
}

public static class PaymentHistorySources
{
    public const string Create = "Create";
    public const string Return = "Return";
    public const string Recheck = "Recheck";
    public const string DulyMade = "DulyMade";

    /// <summary>An attempt saved but never given a GOV.UK Pay id, closed so the operator can try again.</summary>
    public const string Orphaned = "Orphaned";

    /// <summary>RA-720 (F29): checked by <see cref="OpenPaymentFollowUpService"/>, not by the operator coming back.</summary>
    public const string FollowUp = "FollowUp";

    /// <summary>
    /// RA-920: read after the service asked GOV.UK Pay to cancel an unfinished attempt so the operator could start a new
    /// one.
    /// </summary>
    public const string Cancel = "Cancel";
}
