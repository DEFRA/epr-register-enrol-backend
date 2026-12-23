using EprRegisterEnrolBackend.AccreditationApplication.Validators;
using EprRegisterEnrolBackend.Utils;
using FluentValidation;

namespace EprRegisterEnrolBackend.AccreditationChanges;

// RA-492: format rules for the values an operator supplies for a registered ORS - the same rules
// the ORS journey applies (OverseasSiteRequestValidatorBase). Whether a field may be supplied at
// all (it is locked once the ORS holds a value) needs the ORS itself, so the endpoint checks that.
public class PatchChangeRequestSiteRequestValidator
    : AbstractValidator<PatchChangeRequestSiteRequest>
{
    public PatchChangeRequestSiteRequestValidator()
    {
        RuleFor(r => r.Country)
            .OverseasSiteCountry()
            .When(r => r.Country is not null)
            .OverridePropertyName(ChangeRequestRules.Country);
        RuleFor(r => r.Coordinates)
            .NotEmpty()
            .When(r => r.Coordinates is not null)
            .OverridePropertyName(ChangeRequestRules.Coordinates);
        RuleFor(r => r.Coordinates)
            .ValidCoordinates()
            .When(r => !string.IsNullOrWhiteSpace(r.Coordinates))
            .OverridePropertyName(ChangeRequestRules.Coordinates);
        RuleFor(r => r.OperationCodes)
            .ChangeRequestOperationCodes()
            .When(r => r.OperationCodes is not null)
            .OverridePropertyName(ChangeRequestRules.OperationCodes);

        // RA-667: the application journey's Basel/OECD code and rejected-loads rules (OverseasSiteRequestValidatorBase):
        // one to three approved codes without duplicates, and the arrangements given.
        RuleFor(r => r.BaselCodes)
            .ChangeRequestBaselCodes()
            .When(r => r.BaselCodes is not null)
            .OverridePropertyName(ChangeRequestRules.BaselCodes);
        RuleFor(r => r.RejectedLoadsArrangements)
            .OverseasSiteRepatriatedLoads()
            .When(r => r.RejectedLoadsArrangements is not null)
            .OverridePropertyName(ChangeRequestRules.RejectedLoadsArrangements);

        // RA-682: an update's editable details, with the ORS journey's rules (OverseasSiteFieldRules). Each is checked
        // only when sent; absent means unchanged.
        RuleFor(r => r.SiteName).OverseasSiteName().When(r => r.SiteName is not null);
        RuleFor(r => r.AddressLine1).OverseasSiteAddressLine1().When(r => r.AddressLine1 is not null);
        RuleFor(r => r.AddressLine2).OverseasSiteAddressLine2();
        RuleFor(r => r.TownOrCity).OverseasSiteTownOrCity().When(r => r.TownOrCity is not null);
        RuleFor(r => r.ContactName).OverseasSiteContactName().When(r => r.ContactName is not null);
        RuleFor(r => r.ContactEmail).OverseasSiteContactEmail().When(r => r.ContactEmail is not null);
        RuleFor(r => r.ContactPhone).OverseasSiteContactPhone();
        RuleFor(r => r.RepatriatedLoads).OverseasSiteRepatriatedLoads().When(r => r.RepatriatedLoads is not null);
    }
}

/// <summary>
/// RA-667: the application journey's Basel/OECD code rules (OverseasSiteRequestValidatorBase), shared by the in-year
/// flows that collect them: RA-492's add and a new approved ORS. One to three approved codes, without duplicates.
/// RA-935: and the ORS journey's recycling operations rules, shared likewise and by a response to a query on an update.
/// </summary>
internal static class ChangeRequestAnswerRules
{
    /// <summary>
    /// RA-935: the ORS journey's recycling operations rules (OverseasSiteRequestValidatorBase): at least one known
    /// code, including one of the material codes.
    /// </summary>
    public static IRuleBuilderOptions<T, List<string>?> ChangeRequestOperationCodes<T>(
        this IRuleBuilder<T, List<string>?> rule
    ) =>
        rule.NotEmpty()
            .WithMessage("OperationCodes must not be empty.")
            .Must(codes => codes!.All(RecyclingOperationCodes.AllCodes.Contains))
            .WithMessage($"OperationCodes must each be one of: {string.Join(", ", RecyclingOperationCodes.AllCodes)}.")
            .Must(codes => RecyclingOperationCodes.HasMandatoryOrsCode(codes!))
            .WithMessage(
                $"OperationCodes must include at least one of: {string.Join(", ", RecyclingOperationCodes.MaterialCodes)}."
            );

    public static IRuleBuilderOptions<T, List<string>?> ChangeRequestBaselCodes<T>(
        this IRuleBuilder<T, List<string>?> rule
    ) =>
        rule.NotEmpty()
            .WithMessage("Enter at least one Basel Convention or OECD code.")
            .Must(codes => codes!.Count <= ChangeRequestRules.MaxBaselCodes)
            .WithMessage($"Enter no more than {ChangeRequestRules.MaxBaselCodes} Basel Convention or OECD codes.")
            .Must(codes => codes!.All(c => c is not null && BaselOecdCodes.ApprovedCodes.Contains(c.Trim())))
            .WithMessage("Each code must be a valid Basel Convention or OECD code (e.g. A1181 or GC030).")
            .Must(codes => codes!.Select(c => c?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == codes!.Count)
            .WithMessage("The Basel Convention and OECD codes must not contain duplicate codes.");
}
