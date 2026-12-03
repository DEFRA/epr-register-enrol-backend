namespace EprRegisterEnrolBackend.Payments;

/// <summary>RA-600: GOV.UK Pay settings, from the <c>GovPay</c> section. The API key is the CDP secret GOV_PAY__API_KEY.</summary>
public class GovPayConfig
{
    public const string SectionName = "GovPay";
    public const string ApiKeyConfigKey = "GOV_PAY:API_KEY";

    /// <summary>The same for test and live; the key decides which account is used.</summary>
    public string BaseUrl { get; set; } = "https://publicapi.payments.service.gov.uk";

    /// <summary>The operator frontend's public base URL, to build the return URL from. Not secret.</summary>
    public string FrontendBaseUrl { get; set; } = "";

    /// <summary>
    /// The most that may be paid by card, in pence (EA and NRW both £5,000). The only setting for it: the frontend
    /// reads it from the payment status rather than keeping its own.
    /// </summary>
    public int CardLimitPence { get; set; } = 500_000;

    /// <summary>Recorded on each payment: test or live.</summary>
    public string Account { get; set; } = "test";

    public string ApiKey { get; set; } = "";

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
