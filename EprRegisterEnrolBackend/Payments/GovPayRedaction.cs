using System.Text.Json.Nodes;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-719: what we keep of a GOV.UK Pay response. Personal data, card numbers, our return token and the single-use
/// pay links are removed; everything else is kept as sent. Anything new under <c>card_details</c> is dropped unless
/// it is on the allow list, so a new card field is never stored by accident.
/// </summary>
public static class GovPayRedaction
{
    private static readonly string[] RemovedTopLevel = ["email"];
    // RA-719: no card details are stored; brand, type and wallet only say how it was paid, for support.
    private static readonly HashSet<string> CardDetailsKept = ["card_brand", "card_type", "wallet_type"];
    private static readonly string[] RemovedLinks = ["next_url", "next_url_post"];

    public static JsonObject Redact(JsonObject body)
    {
        var copy = (JsonObject)body.DeepClone();

        foreach (var key in RemovedTopLevel)
            copy.Remove(key);

        if (copy["card_details"] is JsonObject card)
        {
            foreach (var key in card.Select(p => p.Key).Where(k => !CardDetailsKept.Contains(k)).ToList())
                card.Remove(key);
        }

        if (copy["return_url"] is JsonValue returnUrl && returnUrl.TryGetValue(out string? url))
            copy["return_url"] = WithoutToken(url);

        if (copy["_links"] is JsonObject links)
        {
            foreach (var key in RemovedLinks)
                links.Remove(key);
        }

        return copy;
    }

    // The token is the last path segment of our return URL; it works like a password, so only the path before it stays.
    private static string WithoutToken(string url)
    {
        var slash = url.LastIndexOf('/');
        return slash < 0 ? "[redacted]" : url[..(slash + 1)] + "[redacted]";
    }
}
