namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-860: an agency's GOV.UK Pay service has no API key set, so it can't be asked. A configuration fault, not an
/// outage, so callers log it as an error rather than retry it as a network failure.
/// </summary>
public sealed class GovPayNotConfiguredException(string service)
    : Exception($"GOV.UK Pay is not configured for {service}: {GovPayConfig.ApiKeySecretName(service)} is not set.")
{
    public string Service { get; } = service;
}
