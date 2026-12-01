namespace EprRegisterEnrolBackend.Payments;

public static class PaymentServiceCollectionExtensions
{
    /// <summary>
    /// RA-834: the payments collection and the GOV.UK Pay client. The API key comes from the flat CDP secret
    /// GOV_PAY__API_KEY (config key GOV_PAY:API_KEY), never from cdp-app-config.
    /// </summary>
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<GovPayConfig>()
            .Configure(config =>
            {
                configuration.GetSection(GovPayConfig.SectionName).Bind(config);
                config.ApiKey = configuration.GetValue<string>(GovPayConfig.ApiKeyConfigKey) ?? string.Empty;
            })
            // RA-718 AC04: the card limit is set in config; one below a penny would refuse every card payment.
            .Validate(config => config.CardLimitPence >= 1, "GovPay:CardLimitPence must be at least 1")
            .ValidateOnStart();
        services.AddSingleton<IPaymentPersistence, PaymentPersistence>();
        services.AddHttpClient<IGovPayClient, GovPayClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        return services;
    }
}
