using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Utils;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

public class ChangeRequestRulesTests
{
    private static OverseasSiteModel Site(
        string? country = null,
        string? coordinates = null,
        List<string>? operationCodes = null,
        bool? conditionsOfExport = null,
        bool isEu = false,
        bool isOecd = false,
        bool wasteDetails = true
    ) =>
        new()
        {
            SiteId = 1,
            OrsId = "001",
            SiteName = "Site",
            Country = country,
            Coordinates = coordinates,
            OperationCodes = operationCodes ?? [],
            ConditionsOfExport = conditionsOfExport,
            // RA-667: the Basel/OECD code and rejected-loads arrangements RA-492 also requires.
            Code1 = wasteDetails ? "B3011" : null,
            RepatriatedLoads = wasteDetails ? "Returned to the UK." : null,
            IsEu = isEu,
            IsOecd = isOecd,
            Selected = false,
        };

    // AC04: £328 per ORS, no tonnage fee.
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 32800)]
    [InlineData(3, 98400)]
    public void Charge_Is328PoundsPerSite(int sites, int expectedPence)
    {
        var charge = ChangeRequestRules.Charge(sites);

        charge.ChargeableSites.Should().Be(sites);
        charge.ChargePerSitePence.Should().Be(AccreditationChargeCalculator.OverseasSiteFeePounds * 100);
        charge.TotalPence.Should().Be(expectedPence);
    }

    [Fact]
    public void CalculateInYearOverseasSitesChargePence_NegativeCount_Throws()
    {
        var act = () => AccreditationChargeCalculator.CalculateInYearOverseasSitesChargePence(-1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // RA-425's partition: selected is Accredited whether or not it was a new site; an unselected
    // site added on a reaccreditation application and never registered is neither.
    [Theory]
    [InlineData(true, false, SiteAccreditationStatus.Approved)]
    [InlineData(true, true, SiteAccreditationStatus.Approved)]
    [InlineData(false, false, SiteAccreditationStatus.Registered)]
    [InlineData(false, true, null)]
    public void AccreditationStatus_FollowsRa425sPartition(
        bool selected,
        bool isNewSite,
        SiteAccreditationStatus? expected
    )
    {
        var site = Site();
        site.Selected = selected;
        site.IsNewSite = isNewSite;

        ChangeRequestRules.AccreditationStatus(site).Should().Be(expected);
    }

    // RA-739: Case Management needs an add-ORS site's ORS id, so an unselected site without one is neither;
    // an accredited site keeps its status.
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(false, "", null)]
    [InlineData(false, " ", null)]
    [InlineData(true, null, SiteAccreditationStatus.Approved)]
    public void AccreditationStatus_SiteWithoutAnOrsId_IsOnlyEverAccredited(
        bool selected,
        string? orsId,
        SiteAccreditationStatus? expected
    )
    {
        var site = Site();
        site.Selected = selected;
        site.OrsId = orsId;

        ChangeRequestRules.AccreditationStatus(site).Should().Be(expected);
    }

    [Fact]
    public void LockedFields_AreTheTicketFieldsTheOrsAlreadyHolds()
    {
        ChangeRequestRules.LockedFields(Site(wasteDetails: false)).Should().BeEmpty();
        ChangeRequestRules
            .LockedFields(Site("India", "13.0827, 80.2707", ["R3"], false))
            .Should()
            .Equal("country", "coordinates", "operationCodes", "baselCodes", "rejectedLoadsArrangements", "conditionsOfExport");
        ChangeRequestRules.LockedFields(Site(country: "  ", wasteDetails: false)).Should().BeEmpty();
        ChangeRequestRules.LockedFields(null).Should().BeEmpty();
    }

    [Fact]
    public void Effective_PrefersTheOrsValueOverAnAnswer()
    {
        var effective = ChangeRequestRules.Effective(
            Site(country: "India"),
            new ChangeRequestSiteAnswers { Country = "Nepal", Coordinates = "1.0000, 2.0000" }
        );

        effective.Country.Should().Be("India");
        effective.Coordinates.Should().Be("1.0000, 2.0000");
    }

    [Theory]
    [InlineData(false, false, null, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, null, false)]
    public void BesEvidence_RequiredOutsideEuAndOecdUnlessConditionsOfExportMet(
        bool isEu,
        bool isOecd,
        bool? conditionsOfExport,
        bool required
    )
    {
        var site = Site(isEu: isEu, isOecd: isOecd);

        ChangeRequestRules
            .IsBesEvidenceRequired(
                site,
                new ChangeRequestSiteAnswers { ConditionsOfExport = conditionsOfExport },
                MaterialType.Steel
            )
            .Should()
            .Be(required);
    }

    // RA-676: a withdrawn ORS added again may change its country, and the grant reclassifies it, so the rule
    // classifies the country the request leaves it in, not the stored flags.
    [Theory]
    [InlineData("Germany", "India", true)]
    [InlineData("India", "Germany", false)]
    [InlineData("India", "India", true)]
    [InlineData("India", null, true)]
    public void BesEvidence_ClassifiesTheCountryTheRequestLeavesTheSiteIn(
        string heldCountry,
        string? answered,
        bool required
    )
    {
        var site = Site(
            heldCountry,
            isEu: CountryClassifications.IsEu(heldCountry),
            isOecd: CountryClassifications.IsOecd(heldCountry)
        );

        ChangeRequestRules
            .IsBesEvidenceRequired(site, new ChangeRequestSiteAnswers { Country = answered }, MaterialType.Steel)
            .Should()
            .Be(required);
    }

    [Fact]
    public void MissingFields_BesEvidenceNeedsEveryFileClean()
    {
        var site = Site("India", "13.0827, 80.2707", ["R3"], false);
        var requestSite = new ChangeRequestSite
        {
            SiteId = 1,
            SiteName = "Site",
            BesEvidence = new BesEvidenceModel
            {
                BesEvidenceUploads =
                [
                    new BesEvidenceFileModel { FileId = "a", Filename = "a.pdf", S3Key = "a", ScanStatus = "Clean" },
                    new BesEvidenceFileModel { FileId = "b", Filename = "b.pdf", S3Key = "b", ScanStatus = "Infected" },
                ],
            },
        };

        ChangeRequestRules.MissingFields(site, requestSite, MaterialType.Steel).Should().Equal("besEvidence");
        requestSite.BesEvidence.BesEvidenceUploads.RemoveAt(1);
        ChangeRequestRules.MissingFields(site, requestSite, MaterialType.Steel).Should().BeEmpty();
    }

    // RA-667: conditions of export apply to steel and aluminium only.
    [Theory]
    [InlineData(MaterialType.Steel, true)]
    [InlineData(MaterialType.Aluminium, true)]
    [InlineData(MaterialType.Plastic, false)]
    [InlineData(MaterialType.Glass, false)]
    [InlineData(MaterialType.Paper, false)]
    [InlineData(MaterialType.Fibre, false)]
    [InlineData(MaterialType.Wood, false)]
    public void ConditionsOfExport_AppliesToSteelAndAluminiumOnly(MaterialType material, bool applies)
    {
        ConditionsOfExportRule.AppliesTo(material).Should().Be(applies);
        ConditionsOfExportRule.IsMet(material, true).Should().Be(applies);
        ConditionsOfExportRule.IsMet(material, false).Should().BeFalse();
        ConditionsOfExportRule.IsMet(material, null).Should().BeFalse();
    }

    // RA-667: for another material conditions of export aren't required, and an answer held for them can't excuse a
    // site outside the EU and OECD from BES evidence.
    [Theory]
    [InlineData(MaterialType.Steel, true)]
    [InlineData(MaterialType.Aluminium, true)]
    [InlineData(MaterialType.Plastic, false)]
    public void MissingFields_ConditionsOfExportRequiredOnlyWhenTheMaterialAsksIt(MaterialType material, bool asked)
    {
        var site = Site("India", "13.0827, 80.2707", ["R3"]);
        var requestSite = new ChangeRequestSite { SiteId = 1, SiteName = "Site" };

        var missing = ChangeRequestRules.MissingFields(site, requestSite, material);

        missing.Contains("conditionsOfExport").Should().Be(asked);
        missing.Should().Contain("besEvidence");
    }

    [Theory]
    [InlineData(MaterialType.Steel, false)]
    [InlineData(MaterialType.Plastic, true)]
    public void BesEvidence_ConditionsOfExportOnlyExcuseItWhenTheMaterialAsksThem(MaterialType material, bool required)
    {
        var site = Site("India", conditionsOfExport: true);

        ChangeRequestRules
            .IsBesEvidenceRequired(site, ChangeRequestRules.Effective(site, new ChangeRequestSiteAnswers()), material)
            .Should()
            .Be(required);
    }

    // RA-902: BES evidence is offered on an add to the accreditation and a new ORS answered Yes, never on an update, a
    // withdrawal or a new ORS not added to the accreditation.
    [Theory]
    [InlineData(Add, null, true)]
    [InlineData(NewSite, true, true)]
    [InlineData(NewSite, false, false)]
    [InlineData(NewSite, null, false)]
    [InlineData(Update, null, false)]
    [InlineData(Withdraw, null, false)]
    public void BesEvidenceOffered_OnlyForAnAddOrANewOrsAddedToTheAccreditation(
        string changeType,
        bool? selected,
        bool offered
    )
    {
        var item = Item(changeType);
        item.Selected = selected;

        ChangeRequestRules.BesEvidenceOffered(item).Should().Be(offered);
    }

    // RA-697: granted, refused and withdrawn are final; every other item status is still in flight.
    [Theory]
    [InlineData(ChangeItemStatus.InProgress, true)]
    [InlineData(ChangeItemStatus.Submitted, true)]
    [InlineData(ChangeItemStatus.Queried, true)]
    [InlineData(ChangeItemStatus.Updated, true)]
    [InlineData(ChangeItemStatus.DulyMade, true)]
    [InlineData(ChangeItemStatus.Approved, false)]
    [InlineData(ChangeItemStatus.Rejected, false)]
    [InlineData(ChangeItemStatus.Withdrawn, false)]
    public void ItemStatus_IsActiveUnlessFinal(ChangeItemStatus status, bool active)
    {
        status.IsActive().Should().Be(active);
    }

    // --- RA-676: withdrawing an approved ORS ---------------------------------------------------------------------

    private static ChangeRequestSite Item(string changeType) =>
        new()
        {
            ChangeType = changeType,
            SiteId = 1,
            OrsId = "001",
            SiteName = "Site",
        };

    private static AccreditationChangeRequest RequestOf(params string[] changeTypes) =>
        new()
        {
            OrganisationId = "org",
            ApplicationId = "app",
            MaterialType = MaterialType.Steel,
            Year = 2026,
            Sites = [.. changeTypes.Select(Item)],
        };

    private const string Add = AccreditationChangeRequest.AddOverseasSiteChangeType;
    private const string Update = AccreditationChangeRequest.UpdateOverseasSiteChangeType;
    private const string Withdraw = AccreditationChangeRequest.WithdrawOverseasSiteChangeType;
    private const string NewSite = AccreditationChangeRequest.AddNewOverseasSiteChangeType;

    [Theory]
    [InlineData(Withdraw, Withdraw)]
    [InlineData(Update, Withdraw, Update)]
    [InlineData(Update, Update, Update)]
    [InlineData(Add, Add, Withdraw, Update)]
    [InlineData(Add, Add, Withdraw)]
    // RA-659: a new ORS is free, so a request mixing it with updates or withdrawals is an update, whatever it started as.
    [InlineData(Update, Update, NewSite)]
    [InlineData(Update, Withdraw, NewSite)]
    [InlineData(Add, Add, NewSite)]
    [InlineData(NewSite, NewSite)]
    public void SitesChangeType_FollowsTheItems(string expected, params string[] items)
    {
        ChangeRequestRules.SitesChangeType(RequestOf(items).Sites).Should().Be(expected);
    }

    // RA-667: a new ORS added to the accreditation (selected, "New approved ORS") is charged as an add; a new
    // registered one is free.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public void IsChargeable_ANewOrsOnlyWhenSelected(bool? selected, bool chargeable)
    {
        var item = Item(NewSite);
        item.Selected = selected;

        ChangeRequestRules.IsChargeable(item).Should().Be(chargeable);
    }

    // RA-667: a request of new ORSs stays a new-ORS submission when one is approved; each site names its own type and
    // charge. Only a registered ORS's add makes it an add-ORS submission.
    [Fact]
    public void SitesChangeType_NewOrssWithAnApprovedOne_IsANewOrsSubmission()
    {
        var request = RequestOf(NewSite, NewSite);
        request.Sites[0].Selected = true;

        ChangeRequestRules.SitesChangeType(request.Sites).Should().Be(NewSite);
        ChangeRequestRules.ChargeableSites(request).Should().Be(1);
    }

    [Fact]
    public void IsChargeable_AWithdrawalIsFree()
    {
        ChangeRequestRules.IsChargeable(Item(Withdraw)).Should().BeFalse();
        ChangeRequestRules.ChargeableSites(RequestOf(Withdraw, Withdraw)).Should().Be(0);
    }

    [Fact]
    public void MissingFields_AWithdrawalOnlyNeedsItsOrsStillAccredited()
    {
        var accredited = Site(country: "France");
        accredited.Selected = true;
        var registered = Site(country: "France");

        ChangeRequestRules.MissingFields(accredited, Item(Withdraw), MaterialType.Plastic).Should().BeEmpty();
        ChangeRequestRules.MissingFields(registered, Item(Withdraw), MaterialType.Plastic).Should().Equal("withdrawSite");
        ChangeRequestRules.MissingFields(null, Item(Withdraw), MaterialType.Plastic).Should().Equal("withdrawSite");
        ChangeRequestRules.MissingFieldMessages.Should().ContainKey("withdrawSite");
    }

    // Q9: a withdrawn ORS is added again with its old answers pre-filled and editable.
    [Fact]
    public void LockedFields_AWithdrawnOrsLocksNothing()
    {
        var withdrawn = Site(country: "France", coordinates: "1,2", operationCodes: ["R4"], conditionsOfExport: true);
        withdrawn.ValidTo = "2026-03-01T00:00:00.000Z";

        ChangeRequestRules.IsWithdrawn(withdrawn).Should().BeTrue();
        ChangeRequestRules.LockedFields(withdrawn).Should().BeEmpty();
        withdrawn.Selected = true;
        ChangeRequestRules.IsWithdrawn(withdrawn).Should().BeFalse();
        ChangeRequestRules.LockedFields(withdrawn).Should().HaveCount(6);
    }

    [Fact]
    public void Effective_AWithdrawnOrsOffersItsAnswersAsDefaultsThatTheOperatorsOwnWin()
    {
        var withdrawn = Site(country: "France", coordinates: "1,2", operationCodes: ["R4"], conditionsOfExport: true);
        withdrawn.ValidTo = "2026-03-01T00:00:00.000Z";

        var defaults = ChangeRequestRules.Effective(withdrawn, new ChangeRequestSiteAnswers());
        defaults.Country.Should().Be("France");
        defaults.Coordinates.Should().Be("1,2");
        defaults.OperationCodes.Should().Equal("R4");
        defaults.ConditionsOfExport.Should().BeTrue();

        var edited = ChangeRequestRules.Effective(
            withdrawn,
            new ChangeRequestSiteAnswers
            {
                Country = "Spain",
                Coordinates = "3,4",
                OperationCodes = ["R3"],
                ConditionsOfExport = false,
            }
        );
        edited.Country.Should().Be("Spain");
        edited.Coordinates.Should().Be("3,4");
        edited.OperationCodes.Should().Equal("R3");
        edited.ConditionsOfExport.Should().BeFalse();
    }

    [Fact]
    public void Effective_ARegisteredOrsStillKeepsItsLockedValues()
    {
        var registered = Site(country: "France", conditionsOfExport: true);

        var effective = ChangeRequestRules.Effective(registered, new ChangeRequestSiteAnswers { Country = "Spain", ConditionsOfExport = false });

        effective.Country.Should().Be("France");
        effective.ConditionsOfExport.Should().BeTrue();
    }
}
