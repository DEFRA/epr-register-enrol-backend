using EprRegisterEnrolBackend.Utils.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EprRegisterEnrolBackend.Payments;

public static class PaymentServiceCollectionExtensions
{
    /// <summary>
    /// RA-600: the payments collection and the GOV.UK Pay client. RA-860: each service's API key comes from its flat
    /// CDP secret, GOV_PAY__{service}__API_KEY (config key GOV_PAY:{service}:API_KEY), never from cdp-app-config.
    /// </summary>
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<GovPayConfig>()
            .Configure(config =>
            {
                configuration.GetSection(GovPayConfig.SectionName).Bind(config);
                // RA-891: matched whatever the case of the service in config.
                config.CardPaymentsEnabled = new(config.CardPaymentsEnabled, StringComparer.OrdinalIgnoreCase);
                // Replaced, not added to: a GovPay:ApiKeys section Bind picked up (from cdp-app-config) is dropped,
                // so keys only ever come from the secrets.
                config.ApiKeys = [];
                foreach (var service in PaymentRules.CardRegulatorCodes)
                    if (configuration.GetValue<string>(GovPayConfig.ApiKeyConfigKey(service)) is { } key)
                        config.ApiKeys[service] = key;
            })
            // RA-718 AC04: the card limit is set in config; one below a penny would refuse every card payment.
            .Validate(config => config.CardLimitPence >= 1, "GovPay:CardLimitPence must be at least 1")
            // RA-720 (F29): Mongo reads Limit(0) as no limit, so a zero would read every payment needing follow-up at once.
            .Validate(config => config.FollowUpBatchSize >= 1, "GovPay:FollowUpBatchSize must be at least 1")
            // Unset is warned about at startup (some test stacks never take a card payment); set, it must be usable.
            .Validate(
                config =>
                    string.IsNullOrWhiteSpace(config.FrontendBaseUrl)
                    || (
                        Uri.TryCreate(config.FrontendBaseUrl, UriKind.Absolute, out var url)
                        && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
                    ),
                "GovPay:FrontendBaseUrl must be an absolute http(s) URL"
            )
            .ValidateOnStart();
        services.AddSingleton<IPaymentPersistence, PaymentPersistence>();
        services.AddScoped<PaymentLifecycle>();
        services.AddScoped<OfflinePaymentRecorder>();
        services.AddHostedService<OpenPaymentFollowUpService>();
        // RA-860: one-off backfill of the GOV.UK Pay service on card payments made before it was recorded. Off by
        // default; Enabled alone is a dry run (logs, writes nothing).
        services.Configure<GovUkPayServiceBackfillOptions>(
            configuration.GetSection(GovUkPayServiceBackfillOptions.SectionName)
        );
        services.AddHostedService<GovUkPayServiceBackfill>();
        // GOV.UK Pay is on the internet, so in CDP it is reached through the platform's outbound proxy (HTTP_PROXY);
        // with none set, as locally, it is called directly.
        services.TryAddTransient<ProxyHttpMessageHandler>();
        services.TryAddSingleton(TimeProvider.System);
        services
            .AddHttpClient<IGovPayClient, GovPayClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler<ProxyHttpMessageHandler>();
        return services;
    }
}
