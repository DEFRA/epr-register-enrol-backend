using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Validators;
using EprRegisterEnrolBackend.Utils;
using FluentValidation;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: the rules for a new ORS added to a registration: which details it needs before it can be submitted, and
/// how a step's details are kept. The details are every one re-accreditation's add-overseas-site steps ask for (user,
/// 2026-12-03, replacing Figma's shorter journey): Basel/OECD codes, rejected or returned loads and, for Steel and
/// Aluminium, conditions of export included. Its interim sites are added interim site changes
/// (<see cref="ChangeRequestSite.InterimSiteChanges"/>). It needs no BES evidence: re-accreditation asks for that only
/// on an approved (selected) ORS.
/// </summary>
public static class NewOverseasSiteRules
{
    public const string SiteName = "siteName";
    public const string AddressLine1 = "addressLine1";
    public const string TownOrCity = "townOrCity";
    public const string ContactName = "contactName";
    public const string ContactEmail = "contactEmail";
    public const string BaselOecdCodes = "baselOecdCodes";
    public const string RepatriatedLoads = "repatriatedLoads";
    public const int MaxBaselOecdCodes = 3;

    public static readonly IReadOnlyDictionary<string, string> MissingFieldMessages = new Dictionary<string, string>
    {
        [SiteName] = "Enter the name of the overseas reprocessing site.",
        [AddressLine1] = "Enter the first line of the overseas reprocessing site's address.",
        [TownOrCity] = "Enter the town or city of the overseas reprocessing site.",
        [ContactName] = "Enter the name of the contact at the overseas reprocessing site.",
        [ContactEmail] = "Enter the email address of the contact at the overseas reprocessing site.",
        [BaselOecdCodes] = "Enter at least one Basel Convention or OECD code for the overseas reprocessing site.",
        [RepatriatedLoads] = "Enter the arrangements for rejected or returned loads at the overseas reprocessing site.",
    };

    /// <summary>The required details the new ORS does not have yet, in the journey's order.</summary>
    public static List<string> MissingFields(ChangeRequestSite item, MaterialType materialType)
    {
        var answers = item.Answers;
        return new (string Field, bool Missing)[]
        {
            (SiteName, string.IsNullOrWhiteSpace(item.SiteName)),
            (AddressLine1, string.IsNullOrWhiteSpace(answers.AddressLine1)),
            (TownOrCity, string.IsNullOrWhiteSpace(answers.TownOrCity)),
            (ChangeRequestRules.Country, string.IsNullOrWhiteSpace(answers.Country)),
            (ChangeRequestRules.Coordinates, string.IsNullOrWhiteSpace(answers.Coordinates)),
            (ContactName, string.IsNullOrWhiteSpace(answers.ContactName)),
            (ContactEmail, string.IsNullOrWhiteSpace(answers.ContactEmail)),
            (ChangeRequestRules.OperationCodes, answers.OperationCodes is not { Count: > 0 }),
            (BaselOecdCodes, answers.BaselOecdCodes is not { Count: > 0 }),
            (RepatriatedLoads, string.IsNullOrWhiteSpace(answers.RejectedLoadsArrangements)),
            (
                ChangeRequestRules.ConditionsOfExport,
                RequiresConditionsOfExport(materialType) && answers.ConditionsOfExport is null
            ),
        }
            .Where(f => f.Missing)
            .Select(f => f.Field)
            .ToList();
    }

    /// <summary>Re-accreditation asks Steel and Aluminium ORSs only whether the conditions of export are met.</summary>
    public static bool RequiresConditionsOfExport(MaterialType materialType) =>
        materialType is MaterialType.Steel or MaterialType.Aluminium;

    /// <summary>
    /// Keeps what a step sent: each value trimmed, a blank optional one cleared, and anything not sent unchanged. The
    /// name is the item's own too, as it is how the item is listed.
    /// </summary>
    public static void Apply(ChangeRequestSite item, NewOverseasSiteRequest body)
    {
        var answers = item.Answers;
        static string? Required(string? sent, string? current) => sent is null ? current : sent.Trim();
        static string? Optional(string? sent, string? current) =>
            sent is null ? current
            : string.IsNullOrWhiteSpace(sent) ? null
            : sent.Trim();

        answers.SiteName = Required(body.SiteName, answers.SiteName);
        item.SiteName = answers.SiteName ?? item.SiteName;
        answers.AddressLine1 = Required(body.AddressLine1, answers.AddressLine1);
        answers.AddressLine2 = Optional(body.AddressLine2, answers.AddressLine2);
        answers.TownOrCity = Required(body.TownOrCity, answers.TownOrCity);
        answers.StateOrRegion = Optional(body.StateOrRegion, answers.StateOrRegion);
        answers.Postcode = Optional(body.Postcode, answers.Postcode);
        answers.Country = Required(body.Country, answers.Country);
        answers.Coordinates = Required(body.Coordinates, answers.Coordinates);
        answers.ContactName = Required(body.ContactName, answers.ContactName);
        answers.ContactEmail = Required(body.ContactEmail, answers.ContactEmail);
        answers.ContactPhone = Optional(body.ContactPhone, answers.ContactPhone);
        answers.OperationCodes = body.OperationCodes is null ? answers.OperationCodes : [.. body.OperationCodes];
        answers.BaselOecdCodes = body.BaselOecdCodes is null
            ? answers.BaselOecdCodes
            : [.. body.BaselOecdCodes.Select(c => c.Trim().ToUpperInvariant())];
        answers.RejectedLoadsArrangements = Required(body.RepatriatedLoads, answers.RejectedLoadsArrangements);
        answers.ConditionsOfExport = body.ConditionsOfExport ?? answers.ConditionsOfExport;
    }
}

/// <summary>
/// RA-659: a new ORS's details, with the ORS journey's rules (<see cref="OverseasSiteFieldRules"/>), each checked only
/// when sent. Whether the name must be sent (to start the ORS) is the endpoint's to check.
/// </summary>
public class NewOverseasSiteRequestValidator : AbstractValidator<NewOverseasSiteRequest>
{
    private const int StateOrRegionMaxLength = 100;
    private const int PostcodeMaxLength = 20;

    public NewOverseasSiteRequestValidator()
    {
        RuleFor(r => r.SiteName).OverseasSiteName().When(r => r.SiteName is not null);
        RuleFor(r => r.AddressLine1).OverseasSiteAddressLine1().When(r => r.AddressLine1 is not null);
        RuleFor(r => r.AddressLine2).OverseasSiteAddressLine2();
        RuleFor(r => r.TownOrCity).OverseasSiteTownOrCity().When(r => r.TownOrCity is not null);
        RuleFor(r => r.StateOrRegion).MaximumLength(StateOrRegionMaxLength);
        RuleFor(r => r.Postcode).MaximumLength(PostcodeMaxLength);
        RuleFor(r => r.Country).OverseasSiteCountry().When(r => r.Country is not null);
        RuleFor(r => r.Coordinates).NotEmpty().When(r => r.Coordinates is not null);
        RuleFor(r => r.Coordinates).ValidCoordinates().When(r => !string.IsNullOrWhiteSpace(r.Coordinates));
        RuleFor(r => r.ContactName).OverseasSiteContactName().When(r => r.ContactName is not null);
        RuleFor(r => r.ContactEmail).OverseasSiteContactEmail().When(r => r.ContactEmail is not null);
        RuleFor(r => r.ContactPhone).OverseasSiteContactPhone();
        RuleFor(r => r.OperationCodes)
            .NotEmpty()
            .WithMessage("OperationCodes must not be empty.")
            .Must(codes => codes!.All(RecyclingOperationCodes.AllCodes.Contains))
            .WithMessage(
                $"OperationCodes must each be one of: {string.Join(", ", RecyclingOperationCodes.AllCodes)}."
            )
            .Must(codes => RecyclingOperationCodes.HasMandatoryOrsCode(codes!))
            .WithMessage(
                $"OperationCodes must include at least one of: {string.Join(", ", RecyclingOperationCodes.MaterialCodes)}."
            )
            .When(r => r.OperationCodes is not null);
        RuleFor(r => r.BaselOecdCodes)
            .NotEmpty()
            .WithMessage("BaselOecdCodes must not be empty.")
            .Must(codes => codes!.Count <= NewOverseasSiteRules.MaxBaselOecdCodes)
            .WithMessage($"BaselOecdCodes must have at most {NewOverseasSiteRules.MaxBaselOecdCodes} codes.")
            .Must(codes => codes!.All(c => BaselOecdCodes.ApprovedCodes.Contains(c?.Trim().ToUpperInvariant() ?? "")))
            .WithMessage("BaselOecdCodes must each be a valid Basel Convention or OECD code (e.g. A1181 or GC030).")
            .Must(codes =>
                codes!.Select(c => c?.Trim().ToUpperInvariant()).Distinct().Count() == codes!.Count
            )
            .WithMessage("BaselOecdCodes must not contain duplicate codes.")
            .When(r => r.BaselOecdCodes is not null);
        RuleFor(r => r.RepatriatedLoads).OverseasSiteRepatriatedLoads().When(r => r.RepatriatedLoads is not null);
    }
}
