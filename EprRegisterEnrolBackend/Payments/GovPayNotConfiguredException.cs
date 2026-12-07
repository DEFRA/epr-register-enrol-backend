namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-860: an agency's GOV.UK Pay service has no API key set, so it can't be asked. A configuration fault, not an
/// outage: a status check logs it as an error and leaves the payment unknown, to be asked again once the key is set.
/// Card payment isn't offered for that agency, so a create doesn't get this far.
/// </summary>
public sealed class GovPayNotConfiguredException(string service)
    : Exception($"GOV.UK Pay is not configured for {service}: {GovPayConfig.ApiKeySecretName(service)} is not set.");
