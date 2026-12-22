namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-600: GOV.UK Pay settings, from the <c>GovPay</c> section. RA-860: each agency has its own GOV.UK Pay service,
/// so its own API key, from the CDP secret GOV_PAY__{service}__API_KEY (for example GOV_PAY__NRW__API_KEY).
/// </summary>
public class GovPayConfig
{
    public const string SectionName = "GovPay";

    /// <summary>The CDP secret holding a service's API key.</summary>
    public static string ApiKeySecretName(string service) => $"GOV_PAY__{service}__API_KEY";

    /// <summary>The secret's configuration key: .NET reads each double underscore as a section.</summary>
    public static string ApiKeyConfigKey(string service) => $"GOV_PAY:{service}:API_KEY";

    /// <summary>The same for test and live, and for every service; the key decides which service and account is used.</summary>
    public string BaseUrl { get; set; } = "https://publicapi.payments.service.gov.uk";

    /// <summary>The operator frontend's public base URL, to build the return URL from. Not secret.</summary>
    public string FrontendBaseUrl { get; set; } = "";

    /// <summary>
    /// The most that may be paid by card, in pence (EA and NRW both £50,000, RA-934). The only setting for it: the
    /// frontend reads it from the payment status rather than keeping its own.
    /// </summary>
    public int CardLimitPence { get; set; } = 5_000_000;

    /// <summary>Recorded on each payment: test or live.</summary>
    public string Account { get; set; } = "test";

    /// <summary>RA-860: each service's API key, by service, read through <see cref="ApiKeyFor"/>.</summary>
    public Dictionary<string, string> ApiKeys { get; set; } = [];

    /// <summary>The service's API key, or null when it has none or it is blank.</summary>
    public string? ApiKeyFor(string service) =>
        ApiKeys.TryGetValue(service, out var key) && !string.IsNullOrWhiteSpace(key) ? key : null;

    /// <summary>
    /// RA-891: a temporary flag per service (GovPay__CardPaymentsEnabled__EA, GovPay__CardPaymentsEnabled__NRW), to
    /// turn card payments on one agency at a time. Off when unset. Delete it once card payments are on for every
    /// agency.
    /// </summary>
    public Dictionary<string, bool> CardPaymentsEnabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// RA-718, RA-860, RA-891: whether card payment is offered, and may be started, for a regulator: one GOV.UK Pay
    /// takes cards for (see <see cref="PaymentRules.RegulatorFor"/>) whose service is turned on and whose key is set.
    /// Payments already started are unaffected: they are checked with <see cref="ApiKeyFor"/>.
    /// </summary>
    public bool TakesCardsFor(PaymentRegulator? regulator) =>
        regulator is not null
        && CardPaymentsEnabled.GetValueOrDefault(regulator.Code)
        && ApiKeyFor(regulator.Code) is not null;

    /// <summary>
    /// RA-720 (F29): how often <see cref="OpenPaymentFollowUpService"/> follows up payments the operator didn't come
    /// back to finish. Zero or less turns it off.
    /// </summary>
    public TimeSpan FollowUpInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an open attempt is left alone first, so it isn't checked while the operator is still paying.</summary>
    public TimeSpan FollowUpAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The most payments followed up in one go. At least 1.</summary>
    public int FollowUpBatchSize { get; set; } = 100;
}
