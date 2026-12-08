using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Validators;
using EprRegisterEnrolBackend.Utils;
using FluentValidation;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: the rules for a new ORS added to a registration: which details it needs before it can be submitted, and
/// how a step's details are kept. The details are those of the ORS journey's add-overseas-site steps that Figma's
/// new-ORS journey asks for. RA-667: a new ORS the operator adds to their accreditation (selected, a "New approved
/// ORS") also needs RA-492's accreditation answers: Basel codes, rejected loads, conditions of export (steel and
/// aluminium only) and BES evidence when its site needs it.
/// </summary>
public static class NewOverseasSiteRules
{
    public const string SiteName = "siteName";
    public const string AddressLine1 = "addressLine1";
    public const string TownOrCity = "townOrCity";
    public const string ContactName = "contactName";
    public const string ContactEmail = "contactEmail";

    /// <summary>RA-667 po9.19: the answer to "add it to an existing accreditation?".</summary>
    public const string AddToAccreditation = "addToAccreditation";

    public static readonly IReadOnlyDictionary<string, string> MissingFieldMessages = new Dictionary<string, string>
    {
        [SiteName] = "Enter the name of the overseas reprocessing site.",
        [AddressLine1] = "Enter the first line of the overseas reprocessing site's address.",
        [TownOrCity] = "Enter the town or city of the overseas reprocessing site.",
        [ContactName] = "Enter the name of the contact at the overseas reprocessing site.",
        [ContactEmail] = "Enter the email address of the contact at the overseas reprocessing site.",
        [AddToAccreditation] = "Select whether to add the overseas reprocessing site to an existing accreditation.",
    };

    public const string NotSelectedMessage =
        "Only an overseas reprocessing site being added to the accreditation takes accreditation answers.";

    public const string NotSelectedInterimMessage =
        "Only an overseas reprocessing site being added to the accreditation takes interim sites.";

    public const string NoAccreditationMessage =
        "The registration has no current approved accreditation to add the overseas reprocessing site to.";

    /// <summary>RA-667: whether the new ORS is to be approved on the accreditation rather than only registered.</summary>
    public static bool IsSelected(ChangeRequestSite item) => item.Selected == true;

    /// <summary>
    /// RA-667 po9.19: whether "add it to an existing accreditation?" has been answered. A draft stored before the
    /// answer was kept has only its selected: true was a Yes, false may never have been asked.
    /// </summary>
    public static bool IsAnswered(ChangeRequestSite item) => item.AccreditationAnswered || IsSelected(item);

    /// <summary>RA-667 po9.19: a new ORS in a draft whose operator has still to answer the question, where asked.</summary>
    public static bool IsUnanswered(ChangeRequestSite item) =>
        item.IsNewSite && item.Status == ChangeItemStatus.InProgress && !IsAnswered(item);

    /// <summary>
    /// RA-667: the application's BES rule (as <see cref="ChangeRequestRules.IsBesEvidenceRequired"/>) for a new approved
    /// ORS, which has no ORS to read the country's flags from: a country outside the EU and OECD whose conditions of
    /// export aren't met. A registered-only one never takes BES evidence.
    /// </summary>
    public static bool IsBesEvidenceRequired(ChangeRequestSite item, MaterialType material)
    {
        var country = item.Answers.Country;
        return IsSelected(item)
            && !string.IsNullOrWhiteSpace(country)
            && !CountryClassifications.IsEu(country)
            && !CountryClassifications.IsOecd(country)
            && !ConditionsOfExportRule.IsMet(material, item.Answers.ConditionsOfExport);
    }

    /// <summary>
    /// The required details the new ORS does not have yet, in the journey's order. RA-667 po9.19: with
    /// <paramref name="accreditationQuestionApplies"/> (the registration has a current-year approved accreditation),
    /// the answer to "add it to an existing accreditation?" too.
    /// </summary>
    public static List<string> MissingFields(
        ChangeRequestSite item,
        MaterialType material,
        bool accreditationQuestionApplies = false
    )
    {
        var answers = item.Answers;
        var selected = IsSelected(item);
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
            (AddToAccreditation, accreditationQuestionApplies && IsUnanswered(item)),
            // RA-667: as RA-492 requires of an ORS added to the accreditation.
            (ChangeRequestRules.BaselCodes, selected && answers.BaselCodes is not { Count: > 0 }),
            (
                ChangeRequestRules.RejectedLoadsArrangements,
                selected && string.IsNullOrWhiteSpace(answers.RejectedLoadsArrangements)
            ),
            (
                ChangeRequestRules.ConditionsOfExport,
                selected && ConditionsOfExportRule.AppliesTo(material) && answers.ConditionsOfExport is null
            ),
            (
                ChangeRequestRules.BesEvidence,
                IsBesEvidenceRequired(item, material) && !ChangeRequestRules.HasCleanBesEvidence(item.BesEvidence)
            ),
        }
            .Where(f => f.Missing)
            .Select(f => f.Field)
            .ToList();
    }

    /// <summary>
    /// Keeps what a step sent: each value trimmed, a blank optional one cleared, and anything not sent unchanged. The
    /// name is the item's own too, as it is how the item is listed.
    /// </summary>
    public static void Apply(ChangeRequestSite item, NewOverseasSiteRequest body)
    {
        var answers = item.Answers;
        static string? Required(string? sent, string? current) => sent is null ? current : sent.Trim();
        static string? Optional(string? sent, string? current)
        {
            if (sent is null)
                return current;
            return string.IsNullOrWhiteSpace(sent) ? null : sent.Trim();
        }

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

        // RA-667: the answer to "add it to the accreditation?", then the accreditation answers. Answering No drops
        // them, and its interim sites (task 012), so a registered-only ORS carries none.
        if (body.Selected is { } selected)
        {
            item.Selected = selected;
            item.AccreditationAnswered = true;
        }
        if (!IsSelected(item))
        {
            answers.BaselCodes = null;
            answers.RejectedLoadsArrangements = null;
            answers.ConditionsOfExport = null;
            item.BesEvidence = null;
            item.InterimSiteChanges.Clear();
            return;
        }
        answers.BaselCodes = body.BaselCodes is null ? answers.BaselCodes : [.. body.BaselCodes.Select(c => c.Trim())];
        answers.RejectedLoadsArrangements = Required(body.RejectedLoadsArrangements, answers.RejectedLoadsArrangements);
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
        // RA-667: the accreditation answers, with RA-492's rules.
        RuleFor(r => r.BaselCodes)
            .ChangeRequestBaselCodes()
            .When(r => r.BaselCodes is not null)
            .OverridePropertyName(ChangeRequestRules.BaselCodes);
        RuleFor(r => r.RejectedLoadsArrangements)
            .OverseasSiteRepatriatedLoads()
            .When(r => r.RejectedLoadsArrangements is not null)
            .OverridePropertyName(ChangeRequestRules.RejectedLoadsArrangements);
    }
}
