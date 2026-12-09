namespace EprRegisterEnrolBackend.Utils.Http;

/// <summary>
/// RA-720: copies the CDP trace header (<c>TraceHeader</c> in config) from the request being handled onto an outgoing
/// call, so one operator action can be followed across services' logs. Outside a request (a background job, such as
/// the card payment follow-up) there is nothing to copy and the call goes as it is. ASP.NET's own header propagation
/// throws there instead, which stopped every background call to Case Management.
/// </summary>
public sealed class TraceHeaderHandler(IHttpContextAccessor httpContextAccessor, IConfiguration configuration)
    : DelegatingHandler
{
    public const string ConfigKey = "TraceHeader";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var header = configuration.GetValue<string>(ConfigKey);
        if (
            !string.IsNullOrWhiteSpace(header)
            && !request.Headers.Contains(header)
            && httpContextAccessor.HttpContext?.Request.Headers.TryGetValue(header, out var values) == true
            && values.Count > 0
        )
        {
            request.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)values);
        }
        return base.SendAsync(request, cancellationToken);
    }
}
