using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace EprRegisterEnrolBackend.AccreditationApi;

/// <summary>
/// RA-778: the opaque <c>page[after]</c> cursor of a <c>/v2</c> fetch. It holds the position only, and is signed
/// together with the resource and filters it was issued for, so an altered cursor, or one sent with other filters,
/// is refused. The key is derived from the client's own HMAC secret, so no environment needs another secret.
/// </summary>
public static class FetchCursor
{
    private const char Separator = '.';
    private static readonly byte[] KeyPurpose = "accreditation-api:fetch-cursor"u8.ToArray();

    /// <summary>The cursor for <paramref name="position"/> within <paramref name="scope"/>.</summary>
    public static string Create(string secret, string scope, string position) =>
        string.Concat(
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(position)),
            Separator.ToString(),
            Base64Url.EncodeToString(Sign(secret, scope, position))
        );

    /// <summary>
    /// The position held by <paramref name="cursor"/>, or null when it wasn't issued for this
    /// <paramref name="scope"/> with one of <paramref name="secrets"/> (both are accepted during a rotation).
    /// </summary>
    public static string? Read(IReadOnlyList<string> secrets, string scope, string cursor)
    {
        var parts = cursor.Split(Separator);
        if (parts.Length != 2 || !Base64Url.IsValid(parts[0]) || !Base64Url.IsValid(parts[1]))
            return null;

        var position = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0]));
        var signature = Base64Url.DecodeFromChars(parts[1]);

        // Every secret is compared, with no early exit, as for the request signature.
        var valid = false;
        foreach (var secret in secrets)
        {
            valid |= CryptographicOperations.FixedTimeEquals(signature, Sign(secret, scope, position));
        }

        return valid ? position : null;
    }

    private static byte[] Sign(string secret, string scope, string position)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), KeyPurpose);
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{scope}\n{position}"));
    }
}
