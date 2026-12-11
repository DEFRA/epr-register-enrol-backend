using EprRegisterEnrolBackend.AccreditationApplication.Models;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-667: the conditions-of-export question applies to steel and aluminium only, in every in-year flow (RA-492 now,
/// RA-667 and RA-682 to follow). For any other material it isn't asked, an answer is refused, and none is required,
/// so it can never excuse a site outside the EU and OECD from BES evidence.
/// </summary>
public static class ConditionsOfExportRule
{
    public const string NotApplicableMessage =
        "Conditions of export only apply to steel and aluminium, so can't be answered for this material.";

    public static bool AppliesTo(MaterialType material) =>
        material is MaterialType.Steel or MaterialType.Aluminium;

    /// <summary>Whether the site meets the conditions of export: only ever when the material asks the question.</summary>
    public static bool IsMet(MaterialType material, bool? answer) => AppliesTo(material) && answer == true;
}
