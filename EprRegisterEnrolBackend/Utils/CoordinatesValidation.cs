using System.Globalization;
using System.Text.RegularExpressions;
using FluentValidation;

namespace EprRegisterEnrolBackend.Utils;

// RA-479: the frontend hint promises latitude/longitude to at least 4 decimal places
// (~11m accuracy), so the backend enforces the same shape as a defence-in-depth check
// rather than trusting the frontend to have validated it. Single source of truth shared
// by AddOverseasSiteRequestValidator and PromoteOverseasSiteRequestValidator — both
// endpoints can persist Coordinates onto the same site, so both must enforce the rule.
// The FluentValidation rule chain itself lives here too (not just the regex/range check),
// so the two validators share one implementation rather than pasting the same
// Cascade/MaximumLength/Must chain into both files.
public static partial class CoordinatesValidation
{
    // S6444: Coordinates arrives straight off a client request body, so the match is given
    // an explicit timeout rather than being left to run unbounded on the request thread.
    // ValidCoordinates() below caps length (MaximumLength) ahead of this with
    // CascadeMode.Stop so the regex never sees unbounded input.
    // RA-580-2: widened from an unbounded "4+ dp" floor to a 4-10 dp inclusive range — 4 dp
    // remains the required minimum accuracy (~11m, per RA-479), 10 dp is the new ceiling.
    // RA-939: source-generated, not RegexOptions.Compiled. Compiled builds and JITs its matcher during the first match,
    // which took over 100 ms on a busy machine and so ran out the timeout on a well-formed value.
    public static Regex FormatRegex => FormatPattern();

    [GeneratedRegex(@"^-?\d+\.\d{4,10}\s*,\s*-?\d+\.\d{4,10}$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex FormatPattern();

    private const int MaxDecimalPlaces = 10;

    // RA-914: a value with more than 10 decimal places (old saved data, a value pasted from a
    // map, a Re/Ex import) is trimmed to 10 rather than refused. The string is cut, never
    // rounded, and a trimmed value is rebuilt in the usual "lat, lng" form. Anything that isn't
    // two decimal numbers, or needs no trimming, comes back unchanged for validation to judge.
    // Plain string handling rather than a regex, so it is safe on unbounded input and can run
    // ahead of ValidCoordinates' MaximumLength.
    public static string? TrimToMaxDecimalPlaces(string? coordinates)
    {
        if (string.IsNullOrWhiteSpace(coordinates))
            return coordinates;

        var parts = coordinates.Split(',');
        if (parts.Length != 2)
            return coordinates;

        if (
            TrimPart(parts[0].Trim()) is not { } latitude
            || TrimPart(parts[1].Trim()) is not { } longitude
            || (!latitude.Trimmed && !longitude.Trimmed)
        )
            return coordinates;

        return $"{latitude.Text}, {longitude.Text}";
    }

    private static (string Text, bool Trimmed)? TrimPart(string part)
    {
        var point = part.IndexOf('.');
        if (point < 0)
            return null;
        var whole = part.StartsWith('-') ? part[1..point] : part[..point];
        var fraction = part[(point + 1)..];
        if (
            whole.Length == 0
            || fraction.Length == 0
            || !whole.All(char.IsAsciiDigit)
            || !fraction.All(char.IsAsciiDigit)
        )
            return null;
        return fraction.Length > MaxDecimalPlaces
            ? (part[..(point + 1 + MaxDecimalPlaces)], true)
            : (part, false);
    }

    public static bool IsWithinRange(string coordinates)
    {
        var parts = coordinates.Split(',');
        var latitude = double.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
        var longitude = double.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
        return latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
    }

    // RA-914: the request models trim Coordinates with TrimToMaxDecimalPlaces as they are set, so
    // by the time this runs a value with more than 10 d.p. has already been cut to 10 (and so also
    // fits MaximumLength). The 10 d.p. ceiling in FormatRegex therefore never refuses anything
    // from a request; only the 4 d.p. minimum, the shape and the range still can.
    public static IRuleBuilderOptions<T, string?> ValidCoordinates<T>(
        this IRuleBuilderInitial<T, string?> ruleBuilder
    ) =>
        ruleBuilder
            .Cascade(CascadeMode.Stop)
            .MaximumLength(50)
            .Must(c => FormatRegex.IsMatch(c!))
            .WithMessage(
                "Coordinates must be latitude and longitude to between 4 and 10 decimal places, separated by a comma, e.g. 51.5034, -0.1275."
            )
            .Must(c => IsWithinRange(c!))
            .WithMessage(
                "Coordinates latitude must be between -90 and 90 and longitude must be between -180 and 180."
            );
}
