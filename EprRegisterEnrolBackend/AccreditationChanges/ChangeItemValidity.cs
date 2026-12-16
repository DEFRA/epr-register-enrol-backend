namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// What an in-year change item's <c>validFrom</c> and <c>validTo</c> mean, for every change type (an ORS add, update
/// or withdrawal, and a tonnage band upgrade). Both are dates, stored as 00:00 UTC of the UK date, and both are
/// inclusive: the item holds for the whole of its <c>validFrom</c> day and the whole of its <c>validTo</c> day, and
/// stops at the start of the day after <c>validTo</c> (RA-497 review BE F8, which replaced RA-812's "valid up to the
/// start of that day"). So a withdrawn ORS is still accredited on the date the caseworker entered, and an upgraded
/// band holds to the end of 31 December. Anything that compares a date with an item's validity goes through here.
/// </summary>
public static class ChangeItemValidity
{
    /// <summary>Whether the item holds on <paramref name="day"/>. A missing date leaves that end open.</summary>
    public static bool IsValidOn(DateTime? validFrom, DateTime? validTo, DateOnly day) =>
        (validFrom is not { } from || DateOnly.FromDateTime(from) <= day)
        && (validTo is not { } to || day <= DateOnly.FromDateTime(to));

    /// <summary>The instant the item stops holding: the start (00:00 UTC) of the day after <paramref name="validTo"/>.</summary>
    public static DateTime EndsAt(DateTime validTo) =>
        DateTime.SpecifyKind(validTo.Date, DateTimeKind.Utc).AddDays(1);
}
