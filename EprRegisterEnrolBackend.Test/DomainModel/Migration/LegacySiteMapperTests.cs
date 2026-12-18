using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

public class LegacySiteMapperTests
{
    private static readonly ObjectId RegistrationId = ObjectId.GenerateNewId();

    private static OverseasSiteModel Site() =>
        new()
        {
            SiteId = 1,
            OrsId = "001",
            SiteName = "Site One",
            SiteAddress = "1 Rue, Paris, France",
            AddressLine1 = "1 Rue",
            TownOrCity = "Paris",
            Country = "France",
            IsOecd = true,
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            OperationCodes = ["R3"],
            Code1 = "B3011",
            Code3 = "B3020",
            RepatriatedLoads = "returned",
            ConditionsOfExport = true,
        };

    [Fact]
    public void NewOverseasSite_CopiesTheSitesDetails()
    {
        var site = LegacySiteMapper.NewOverseasSite(RegistrationId, Site());

        Assert.Equal(RegistrationId, site.RegistrationId);
        Assert.Equal("001", site.OrsId);
        Assert.Equal("Site One", site.SiteName);
        Assert.Equal("1 Rue, Paris, France", site.FormattedAddress);
        Assert.Equal("Paris", site.Address!.TownOrCity);
        Assert.True(site.IsOecd);
        Assert.Equal("contact@example.com", site.Contact!.Email);
        Assert.Equal(["R3"], site.OperationCodes);
        Assert.Equal(["B3011", "B3020"], site.BaselOecdCodes);
        Assert.Equal("returned", site.RepatriatedLoads);
        Assert.True(site.ConditionsOfExport);
        Assert.Empty(site.InterimSites);
    }

    [Fact]
    public void NewOverseasSite_NoContactDetails_HasNoContact()
    {
        var legacy = Site();
        legacy.ContactName = null;
        legacy.ContactEmail = " ";

        Assert.Null(LegacySiteMapper.NewOverseasSite(RegistrationId, legacy).Contact);
    }

    [Fact]
    public void ToInterimSite_UsesTheGivenNumberAndKeepsItsDates()
    {
        var removed = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var interim = new InterimSiteModel
        {
            SiteId = 2,
            SiteNumber = "SN-0001",
            Country = "Belgium",
            SiteName = "Interim",
            AddressLine1 = "1 Quai",
            TownOrCity = "Antwerp",
            StateOrRegion = "Flanders",
            Postcode = "2000",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            ContactPhone = "000",
            RemovedAt = removed,
        };

        var entry = LegacySiteMapper.ToInterimSite(interim, "004");

        Assert.Equal("004", entry.SiteNumber);
        Assert.Equal("Flanders", entry.Address!.Region);
        Assert.Equal("2000", entry.Address.Postcode);
        Assert.Equal("000", entry.Contact!.Phone);
        Assert.Null(entry.CreatedAt);
        Assert.Equal(removed, entry.RemovedAt);
    }

    [Fact]
    public void ProposedChanges_SameDetails_IsNull()
    {
        var ors = LegacySiteMapper.NewOverseasSite(RegistrationId, Site());
        ors.Status = OverseasSiteStatus.Active;

        Assert.Null(LegacySiteMapper.ProposedChanges(ors, Site()));
    }

    [Fact]
    public void ProposedChanges_OrsStoredWithOverLongCoordinates_SameAsApplicationCopy_IsNull()
    {
        // RA-914: the application's copy trims to 10 d.p. as it is set; an ORS stored before that rule still holds the
        // longer text, which must not count as a proposed change (or an OrsDetailsDiffer conflict).
        const string overLong = "51.123456789012345, -0.123456789012345";
        var ors = LegacySiteMapper.NewOverseasSite(RegistrationId, Site());
        ors.Coordinates = overLong;
        var site = Site();
        site.Coordinates = overLong;

        Assert.Null(LegacySiteMapper.ProposedChanges(ors, site));
    }

    [Fact]
    public void ProposedChanges_OrsStoredWithOverLongCoordinates_ApplicationCopyMoved_HoldsTheTrimmedCopy()
    {
        var ors = LegacySiteMapper.NewOverseasSite(RegistrationId, Site());
        ors.Coordinates = "51.123456789012345, -0.123456789012345";
        var site = Site();
        site.Coordinates = "52.123456789012345, -0.123456789012345";

        var changes = LegacySiteMapper.ProposedChanges(ors, site)!;

        Assert.Equal(["coordinates"], changes.Names);
        Assert.Equal("52.1234567890, -0.1234567890", changes["coordinates"].AsString);
    }

    [Fact]
    public void ProposedChanges_HoldsOnlyTheFieldsThatDiffer()
    {
        var ors = LegacySiteMapper.NewOverseasSite(RegistrationId, Site());
        var edited = Site();
        edited.SiteName = "Renamed";
        edited.Code2 = "B3030";

        var changes = LegacySiteMapper.ProposedChanges(ors, edited)!;

        Assert.Equal(["siteName", "baselOecdCodes"], changes.Names);
        Assert.Equal("Renamed", changes["siteName"].AsString);
        Assert.Equal(
            ["B3011", "B3030", "B3020"],
            changes["baselOecdCodes"].AsBsonArray.Select(v => v.AsString)
        );
    }

    [Theory]
    [InlineData("001", true)]
    [InlineData("999", true)]
    [InlineData("SN-0001", false)]
    [InlineData("01", false)]
    [InlineData("0001", false)]
    [InlineData("0a1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsThreeDigitNumber_AcceptsOnlyThreeDigits(string? siteNumber, bool expected) =>
        Assert.Equal(expected, LegacySiteMapper.IsThreeDigitNumber(siteNumber));

    private static readonly DateTime WithdrawnOn = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static OverseasSiteModel SiteWithdrawing(params int[] withdrawnInterimSiteIds)
    {
        var site = Site();
        site.WithdrawnInterimSiteIds = [.. withdrawnInterimSiteIds];
        return site;
    }

    private static InterimSiteModel Interim(int siteId, DateTime? removedAt) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = "001",
            Country = "Belgium",
            SiteName = "Interim",
            AddressLine1 = "1 Quai",
            TownOrCity = "Antwerp",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            ContactPhone = "000",
            RemovedAt = removedAt,
        };

    [Fact]
    public void WithdrawalCause_ActiveInterimSite_IsNone() =>
        // Not withdrawn, so the parent ORS's WithdrawnInterimSiteIds is irrelevant.
        Assert.Equal(
            InterimWithdrawalCause.None,
            LegacySiteMapper.WithdrawalCause(SiteWithdrawing(5), Interim(5, removedAt: null))
        );

    [Fact]
    public void WithdrawalCause_WithdrawnByItsOrssWithdrawal_IsWithParentOrs() =>
        Assert.Equal(
            InterimWithdrawalCause.WithParentOrs,
            LegacySiteMapper.WithdrawalCause(SiteWithdrawing(5), Interim(5, WithdrawnOn))
        );

    [Fact]
    public void WithdrawalCause_WithdrawnOnItsOwn_IsIndependent() =>
        Assert.Equal(
            InterimWithdrawalCause.Independent,
            LegacySiteMapper.WithdrawalCause(SiteWithdrawing(99), Interim(5, WithdrawnOn))
        );

    // RA-676: an interim site an update withdrew is Independent even when it was withdrawn on the very date the ORS
    // was, so a re-add leaves it withdrawn. Membership of WithdrawnInterimSiteIds decides this, never the date — the
    // distinction a date-based heuristic could not make.
    [Fact]
    public void WithdrawalCause_SameDateButNotTakenByTheOrs_IsIndependent()
    {
        var site = SiteWithdrawing(5);

        Assert.Equal(
            InterimWithdrawalCause.WithParentOrs,
            LegacySiteMapper.WithdrawalCause(site, Interim(5, WithdrawnOn))
        );
        Assert.Equal(
            InterimWithdrawalCause.Independent,
            LegacySiteMapper.WithdrawalCause(site, Interim(6, WithdrawnOn))
        );
    }
}
