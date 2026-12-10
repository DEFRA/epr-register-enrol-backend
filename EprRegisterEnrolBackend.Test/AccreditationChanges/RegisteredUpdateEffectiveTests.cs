using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-683: the view reports a registered ORS update's effective details as the operator proposed them, and every other
/// item's as it always did.
/// </summary>
public sealed class RegisteredUpdateEffectiveTests
{
    private const int SiteId = 902501;

    private static readonly AccreditationApplicationModel Accreditation =
        DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, 2026);

    private static OverseasSiteModel Ors => ChangeRequestRules.FindSite(Accreditation, SiteId)!;

    private static ChangeRequestSite Update(bool? selected, Func<OverseasSiteDetails, OverseasSiteDetails>? change = null)
    {
        var details = OverseasSiteDetails.FromRegistered(Ors);
        return new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
            SiteId = SiteId,
            OrsId = Ors.OrsId!,
            SiteName = details.SiteName ?? "",
            Selected = selected,
            Previous = details,
            Proposed = change?.Invoke(details) ?? details,
        };
    }

    private static ChangeRequestSiteView View(ChangeRequestSite item) =>
        ChangeRequestRules
            .ToView(
                new AccreditationChangeRequest
                {
                    OrganisationId = Accreditation.OrganisationId,
                    RegistrationId = Accreditation.RegistrationId,
                    MaterialType = Accreditation.MaterialType,
                    Year = 2026,
                    Sites = [item],
                },
                Accreditation
            )
            .Sites.Single();

    [Fact]
    public void A_registered_update_reports_the_proposed_details_as_effective()
    {
        var item = Update(
            selected: false,
            details =>
                details with
                {
                    SiteName = "Renamed Recycling",
                    AddressLine1 = "9 New Road",
                    TownOrCity = "New Town",
                    ContactName = "New Contact",
                    ContactEmail = "new.contact@example.com",
                    ContactPhone = "+44 7700 900123",
                    OperationCodes = ["R3", "R12"],
                    RepatriatedLoads = "Returned by road",
                }
        );

        var effective = View(item).Effective;

        effective.SiteName.Should().Be("Renamed Recycling");
        effective.AddressLine1.Should().Be("9 New Road");
        effective.TownOrCity.Should().Be("New Town");
        effective.ContactName.Should().Be("New Contact");
        effective.ContactEmail.Should().Be("new.contact@example.com");
        effective.ContactPhone.Should().Be("+44 7700 900123");
        effective.OperationCodes.Should().BeEquivalentTo(["R3", "R12"]);
        effective.RejectedLoadsArrangements.Should().Be("Returned by road");
    }

    [Fact]
    public void A_registered_update_reports_a_value_the_operator_cleared_as_cleared()
    {
        var item = Update(
            selected: false,
            details => details with { ContactPhone = null, Postcode = null, AddressLine2 = null }
        );

        var effective = View(item).Effective;

        effective.ContactPhone.Should().BeNull();
        effective.Postcode.Should().BeNull();
        effective.AddressLine2.Should().BeNull();
    }

    [Fact]
    public void A_registered_update_keeps_the_ORSs_own_codes_and_conditions_of_export()
    {
        var item = Update(selected: false);
        var own = ChangeRequestRules.Effective(Ors, item.Answers);

        var effective = View(item).Effective;

        effective.ConditionsOfExport.Should().Be(own.ConditionsOfExport);
        effective.BaselCodes.Should().BeEquivalentTo(own.BaselCodes);
    }

    [Fact]
    public void An_update_of_an_approved_ORS_reports_the_effective_details_it_always_did()
    {
        var item = Update(selected: true, details => details with { ContactName = "Not what is reported" });

        var effective = View(item).Effective;

        effective.Should().BeEquivalentTo(ChangeRequestRules.Effective(Ors, item.Answers));
    }

    [Fact]
    public void An_update_with_no_proposed_details_reports_the_effective_details_it_always_did()
    {
        var item = Update(selected: false);
        item.Proposed = null;

        var effective = View(item).Effective;

        effective.Should().BeEquivalentTo(ChangeRequestRules.Effective(Ors, item.Answers));
    }

    [Fact]
    public void An_add_reports_the_effective_details_it_always_did()
    {
        var item = new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.AddOverseasSiteChangeType,
            SiteId = SiteId,
            OrsId = Ors.OrsId!,
            SiteName = Ors.SiteName ?? "",
            Selected = false,
            Proposed = OverseasSiteDetails.FromRegistered(Ors) with { ContactName = "Not what is reported" },
        };

        var effective = View(item).Effective;

        effective.Should().BeEquivalentTo(ChangeRequestRules.Effective(Ors, item.Answers));
    }

    [Fact]
    public void The_completeness_of_a_registered_update_is_still_worked_out_from_the_ORSs_own_details()
    {
        var item = Update(selected: false, details => details with { ContactName = "New Contact" });
        var own = ChangeRequestRules.Effective(Ors, item.Answers);

        var view = View(item);

        view.MissingFields.Should().BeEquivalentTo(ChangeRequestRules.MissingFields(Ors, item, Accreditation.MaterialType));
        view.BesEvidenceRequired.Should().BeFalse();
        own.ContactName.Should().NotBe("New Contact");
    }
}
