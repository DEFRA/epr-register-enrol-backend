using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-497: the charge is held per item, so a tonnage band upgrade carries its own charge as a site does. A site's
/// charge, stored before the charge moved to the item, reads back unchanged.
/// </summary>
public class ChangeRequestItemChargeTests
{
    static ChangeRequestItemChargeTests()
    {
        // Hand-built documents are camelCase, as the store writes them.
        MongoDbClientFactory.EnsureConventionRegistered();
    }

    private static AccreditationChangeRequest TonnageRequest() =>
        new()
        {
            OrganisationId = "50026",
            MaterialType = MaterialType.Plastic,
            Year = 2026,
            TonnageBandUpgrade = new TonnageBandUpgradeItem { RequestedBand = PlannedTonnageBand.UpTo5000 },
        };

    [Fact]
    public void A_tonnage_upgrade_is_charged_its_total_as_the_request_is()
    {
        var request = TonnageRequest();

        request.SetCharge(
            ChangeRequestRules.Charge(0),
            TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000, 10000)
        );

        request.TonnageBandUpgrade!.ChargePence.Should().Be(173800);
        request.ChargePence.Should().Be(173800);
    }

    [Fact]
    public void A_tonnage_upgrade_is_always_chargeable() =>
        ChangeRequestRules.IsChargeable(TonnageRequest().TonnageBandUpgrade!).Should().BeTrue();

    [Fact]
    public void A_tonnage_upgrade_cannot_be_submitted_without_its_charge()
    {
        var act = () => TonnageRequest().SetCharge(ChangeRequestRules.Charge(0));

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Clearing_the_charge_clears_the_tonnage_upgrades_too()
    {
        var request = TonnageRequest();
        request.SetCharge(
            ChangeRequestRules.Charge(0),
            TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000, 10000)
        );

        request.ClearCharge();

        request.TonnageBandUpgrade!.ChargePence.Should().BeNull();
        request.ChargePence.Should().BeNull();
    }

    [Fact]
    public void A_site_request_is_charged_per_site_as_before()
    {
        var request = TonnageRequest();
        request.TonnageBandUpgrade = null;
        request.Sites =
        [
            new ChangeRequestSite { SiteId = 1, SiteName = "Added" },
            new ChangeRequestSite
            {
                ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                SiteId = 2,
                SiteName = "Updated",
            },
        ];

        request.SetCharge(new ChargeView(1, 32800, 32800));

        request.Sites.Select(s => s.ChargePence).Should().Equal(32800, 0);
        request.ChargePence.Should().Be(32800);
    }

    [Fact]
    public void A_site_charge_stored_before_it_moved_to_the_item_reads_back()
    {
        var stored = new BsonDocument
        {
            { "_id", "request-1" },
            { "organisationId", "50026" },
            { "materialType", "Plastic" },
            { "year", 2026 },
            { "status", "Submitted" },
            { "chargePence", 32800 },
            {
                "sites",
                new BsonArray
                {
                    new BsonDocument
                    {
                        { "itemId", new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard) },
                        { "changeType", "add-overseas-site" },
                        { "status", "Submitted" },
                        { "siteId", 1 },
                        { "orsId", "005" },
                        { "siteName", "Site 1" },
                        { "chargePence", 32800 },
                    },
                }
            },
        };

        var read = BsonSerializer.Deserialize<AccreditationChangeRequest>(stored);

        read.ChargePence.Should().Be(32800);
        read.Sites.Single().ChargePence.Should().Be(32800);
        read.Items.Single().ChargePence.Should().Be(32800);
    }

    [Fact]
    public void A_tonnage_upgrades_charge_round_trips()
    {
        var request = TonnageRequest();
        request.TonnageBandUpgrade!.ChargePence = 173800;

        var document = request.ToBsonDocument();
        var read = BsonSerializer.Deserialize<AccreditationChangeRequest>(document);

        document["tonnageBandUpgrade"]["chargePence"].AsInt32.Should().Be(173800);
        read.TonnageBandUpgrade!.ChargePence.Should().Be(173800);
    }
}
