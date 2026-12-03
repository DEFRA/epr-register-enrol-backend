using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-659 (user, 2026-12-03): a new ORS needs every detail re-accreditation's add-ORS asks for before it is submitted.
public class NewOverseasSiteRulesTests
{
    private static ChangeRequestSite NewOrs(bool? conditionsOfExport = null) =>
        new()
        {
            ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
            SiteId = -1,
            SiteName = "Lisbon Metals",
            Answers = new ChangeRequestSiteAnswers
            {
                SiteName = "Lisbon Metals",
                AddressLine1 = "1 Rua Nova",
                TownOrCity = "Lisbon",
                Country = "Portugal",
                Coordinates = "38.7223, -9.1393",
                ContactName = "Ana Silva",
                ContactEmail = "ana@example.com",
                OperationCodes = ["R4"],
                BaselOecdCodes = ["B1010"],
                RejectedLoadsArrangements = "Returned to the UK.",
                ConditionsOfExport = conditionsOfExport,
            },
        };

    [Theory]
    [InlineData(MaterialType.Steel)]
    [InlineData(MaterialType.Aluminium)]
    public void MissingFields_SteelOrAluminiumWithoutConditionsOfExport_NeedsThem(MaterialType material)
    {
        NewOverseasSiteRules.MissingFields(NewOrs(), material).Should().Equal(ChangeRequestRules.ConditionsOfExport);
        NewOverseasSiteRules.MissingFields(NewOrs(conditionsOfExport: false), material).Should().BeEmpty();
    }

    [Fact]
    public void MissingFields_OtherMaterials_DoNotNeedConditionsOfExport() =>
        NewOverseasSiteRules.MissingFields(NewOrs(), MaterialType.Plastic).Should().BeEmpty();

    [Fact]
    public void MissingFields_WithoutBaselCodesOrRejectedLoads_NeedsThem()
    {
        var item = NewOrs();
        item.Answers.BaselOecdCodes = [];
        item.Answers.RejectedLoadsArrangements = " ";

        NewOverseasSiteRules
            .MissingFields(item, MaterialType.Plastic)
            .Should()
            .Equal(NewOverseasSiteRules.BaselOecdCodes, NewOverseasSiteRules.RepatriatedLoads);
    }
}
