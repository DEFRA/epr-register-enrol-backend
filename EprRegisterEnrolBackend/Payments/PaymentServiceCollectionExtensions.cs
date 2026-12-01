namespace EprRegisterEnrolBackend.Payments;

public static class PaymentServiceCollectionExtensions
{
    /// <summary>
    /// RA-834: the payments collection and the GOV.UK Pay client. The API key comes from the flat CDP secret
    /// GOV_PAY__API_KEY (config key GOV_PAY:API_KEY), never from cdp-app-config.
    /// </summary>
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GovPayConfig>(config =>
        {
            configuration.GetSection(GovPayConfig.SectionName).Bind(config);
            config.ApiKey = configuration.GetValue<string>(GovPayConfig.ApiKeyConfigKey) ?? string.Empty;
        });
        services.AddSingleton<IPaymentPersistence, PaymentPersistence>();
        services.AddHttpClient<IGovPayClient, GovPayClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
        return services;
    }
}
