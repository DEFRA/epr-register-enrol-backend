using EprRegisterEnrolBackend.AdminApi.ModelComparison;
using FluentAssertions;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-931: the model comparison's copy of the Admin UI's personal-data rule (epr-register-enrol-admin,
// src/server/common/helpers/mask-personal-data.js). The lists below are that file's, as of its main at ed4bf99. This
// test catches an edit to the backend's copy only. A change to the Admin UI's list is caught by the matching pin in
// the Admin UI's own tests, which names PersonalData.cs: change both together.
public class PersonalDataTests
{
    [Fact]
    public void Lists_MatchTheAdminUisMaskPersonalData()
    {
        PersonalData
            .AddressFields.Should()
            .Equal(
                "address",
                "noticeAddress",
                "formattedAddress",
                "siteAddress",
                "siteAddressPostcode",
                "addressLine1",
                "addressLine2",
                "townOrCity",
                "stateOrRegion",
                "postcode"
            );
        PersonalData
            .PersonalFields.Should()
            .Equal(
                "fullName",
                "contactName",
                "assignedToName",
                "createdByName",
                "assigneeName",
                "previousAssigneeName",
                "responderFullName",
                "respondedBy",
                "uploadedBy",
                "recyclingOperationsUpdatedBy",
                "spotCheckConfirmedBy",
                "recordedByName",
                "name",
                "tradingName",
                "changedBy",
                "submittedBy",
                "signatories",
                "samplingPlanFiles",
                "contactDetails",
                "managementContactDetails",
                "submitterContactDetails",
                "contact"
            );
        PersonalData
            .PersonalTopLevelFields.Should()
            .Equal(
                "lastChange",
                "query",
                "details",
                "site",
                "users",
                "partnership",
                "prns",
                "samplingPlan",
                "overseasSites",
                "besEvidence"
            );
        PersonalData
            .CompaniesHouseAddressFields.Should()
            .Equal(
                "registeredAddress",
                "formattedRegisteredAddress",
                "companyRegisteredAddress",
                "companyRegisterAddressPostcode"
            );
    }

    [Theory]
    [InlineData("submitterContactDetails")]
    [InlineData("submitterContactDetails.phone")]
    [InlineData("siteAddress")]
    [InlineData("prns.plannedTonnageBand")]
    [InlineData("overseasSites.sites[].siteName")]
    [InlineData("query.querySubmissions[].querySubmitterContactDetails.role")]
    [InlineData("secondaryEmail")]
    [InlineData("SubmitterContactDetails")]
    public void IsPersonal_APersonalField_IsTrue(string path) => PersonalData.IsPersonal(path).Should().BeTrue();

    [Theory]
    [InlineData("permitNumbers")]
    [InlineData("companiesHouseNumber")]
    [InlineData("companyRegisteredAddress")]
    [InlineData("companyRegisterAddressPostcode")]
    [InlineData("nation")]
    [InlineData("organisationName")]
    public void IsPersonal_AFieldThatIsNotPersonal_IsFalse(string path) =>
        PersonalData.IsPersonal(path).Should().BeFalse();

    [Fact]
    public void MayShow_AnEmailAddressInAFieldThatIsNotPersonal_IsFalse()
    {
        PersonalData.MayShow("permitNumbers", new BsonArray { "EPR/1", "someone@example.com" }).Should().BeFalse();
        PersonalData.MayShow("notes", new BsonDocument("by", "someone@example.com")).Should().BeFalse();
        PersonalData.MayShow("nation", new BsonString("someone@example.com")).Should().BeFalse();
    }

    [Fact]
    public void MayShow_APersonalFieldNestedUnderAPathThatIsNotPersonal_IsFalse()
    {
        PersonalData
            .MayShow("businessPlan", new BsonDocument("contact", new BsonDocument("fullName", "Ann Other")))
            .Should()
            .BeFalse();
        PersonalData.MayShow("notes", new BsonDocument("name", "Ann Other")).Should().BeFalse();
        PersonalData
            .MayShow("history", new BsonArray { new BsonDocument("submittedBy", "Ann Other") })
            .Should()
            .BeFalse();
        PersonalData.MayShow("details", new BsonDocument("phoneEmail", "x")).Should().BeFalse();
    }

    [Fact]
    public void MayShow_ADocumentWithNoPersonalKeyInside_IsTrue() =>
        PersonalData
            .MayShow("businessPlan", new BsonDocument { { "newInfrastructurePercent", 40 }, { "sectionStatus", "Completed" } })
            .Should()
            .BeTrue();

    [Fact]
    public void MayShow_AValueThatIsNotPersonal_IsTrue()
    {
        PersonalData.MayShow("permitNumbers", new BsonArray { "EPR/1" }).Should().BeTrue();
        PersonalData.MayShow("orgId", new BsonInt32(500500)).Should().BeTrue();
    }
}
