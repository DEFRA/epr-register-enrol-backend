using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using FluentAssertions;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Reconciliation;

/// <summary>
/// RA-905: a value only the model holds is labelled explained (a sibling application, or the flag, accounts for it) or
/// not. Every "explained" case has a twin that must stay unexplained, so a classifier that says yes to everything fails.
/// </summary>
public sealed class ModelOnlyClassifierTests
{
    private const string Org = "org-1";
    private const string Registration = "reg-1";

    private static BsonDocument Application(
        string registration,
        params (string Name, BsonValue Value)[] fields
    )
    {
        var document = new BsonDocument { ["organisationId"] = Org, ["registrationId"] = registration };
        foreach (var (name, value) in fields)
        {
            document[name] = value;
        }

        return document;
    }

    private static ModelOnlyReason Classify(
        BsonDocument legacy,
        BsonDocument projected,
        string path,
        params BsonDocument[] siblings
    ) => ModelOnlyClassifier.Classify(legacy, projected, siblings, [path]).Single().Reason;

    private static ModelOnlyReason ClassifyFrom(
        ModelOnlyOrigin origin,
        BsonDocument legacy,
        BsonDocument projected,
        string path,
        params BsonDocument[] siblings
    ) => ModelOnlyClassifier.Classify(legacy, projected, siblings, [path], origin).Single().Reason;

    // Chris, PR 373: an application with no registrationId is a group of one (the migrator's rule), so a sibling
    // that also has none is not in its registration.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARegistrationValueWhenTheApplicationHasNoRegistrationId_IsNotExplainedByAnotherWithNone(
        bool explicitNull
    )
    {
        var legacy = new BsonDocument { ["organisationId"] = Org };
        var sibling = new BsonDocument { ["organisationId"] = Org, ["nation"] = "England" };
        if (explicitNull)
        {
            legacy["registrationId"] = BsonNull.Value;
            sibling["registrationId"] = BsonNull.Value;
        }

        var projected = new BsonDocument { ["organisationId"] = Org, ["nation"] = "England" };

        Classify(legacy, projected, "nation", sibling).Should().Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void AnOrganisationValueStillHasItsSiblingsWhenTheApplicationHasNoRegistrationId()
    {
        var legacy = new BsonDocument { ["organisationId"] = Org };
        var projected = new BsonDocument { ["companiesHouseNumber"] = "123" };
        var sibling = Application("reg-2", ("companiesHouseNumber", "123"));

        Classify(legacy, projected, "companiesHouseNumber", sibling)
            .Should()
            .Be(ModelOnlyReason.SiblingHoldsValue);
    }

    // Chris, PR 373: a value the entity took from a ReEx seed is told apart from one nothing accounts for.
    [Fact]
    public void AnOrganisationValueFromAReExSeededOrganisation_IsSeededFromReEx()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("companiesHouseNumber", "123"));

        ClassifyFrom(new ModelOnlyOrigin(true, false), legacy, projected, "companiesHouseNumber")
            .Should()
            .Be(ModelOnlyReason.SeededFromReEx);
    }

    [Fact]
    public void ARegistrationValueFromAReExSeededRegistration_IsSeededFromReEx()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("nation", "England"));

        ClassifyFrom(new ModelOnlyOrigin(false, true), legacy, projected, "nation")
            .Should()
            .Be(ModelOnlyReason.SeededFromReEx);
    }

    [Fact]
    public void ARegistrationValueWhenOnlyTheOrganisationWasSeededFromReEx_IsNotExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("nation", "England"));

        ClassifyFrom(new ModelOnlyOrigin(true, false), legacy, projected, "nation")
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void AnOrganisationValueWhenOnlyTheRegistrationWasSeededFromReEx_IsNotExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("companiesHouseNumber", "123"));

        ClassifyFrom(new ModelOnlyOrigin(false, true), legacy, projected, "companiesHouseNumber")
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void ASiblingHoldingTheValue_WinsOverAReExSeed()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("companiesHouseNumber", "123"));
        var sibling = Application("reg-2", ("companiesHouseNumber", "123"));

        ClassifyFrom(new ModelOnlyOrigin(true, true), legacy, projected, "companiesHouseNumber", sibling)
            .Should()
            .Be(ModelOnlyReason.SiblingHoldsValue);
    }

    // Chris, PR 373 (approval note): every field the projection takes from the Registration is registration-level.
    [Theory]
    [InlineData("siteAddress")]
    [InlineData("registrationReference")]
    [InlineData("isExporter")]
    [InlineData("materialType")]
    public void ARegistrationFieldOnlyAnotherRegistrationHolds_IsNotExplained(string field)
    {
        var value = field == "isExporter" ? (BsonValue)true : "x";
        var legacy = Application(Registration);
        var projected = Application(Registration, (field, value));
        var sibling = Application("reg-2", (field, value));

        Classify(legacy, projected, field, sibling).Should().Be(ModelOnlyReason.NoSource);
    }

    [Theory]
    [InlineData("siteAddress")]
    [InlineData("registrationReference")]
    public void ARegistrationFieldASiblingInTheSameRegistrationHolds_IsExplained(string field)
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, (field, "x"));
        var sibling = Application(Registration, (field, "x"));

        Classify(legacy, projected, field, sibling).Should().Be(ModelOnlyReason.SiblingHoldsValue);
    }

    [Theory]
    [InlineData("siteAddress")]
    [InlineData("registrationReference")]
    public void ARegistrationFieldIsSeededFromReExOnlyWhenTheRegistrationWas(string field)
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, (field, "x"));

        ClassifyFrom(new ModelOnlyOrigin(false, true), legacy, projected, field)
            .Should()
            .Be(ModelOnlyReason.SeededFromReEx);
        ClassifyFrom(new ModelOnlyOrigin(true, false), legacy, projected, field)
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void APathInsideAList_IsNotExplainedEvenFromAReExSeed()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration);

        ClassifyFrom(new ModelOnlyOrigin(true, true), legacy, projected, "overseasSites.sites[].siteName")
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void AnOrganisationValueASiblingHolds_IsExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("companiesHouseNumber", "123"));
        var sibling = Application("reg-2", ("companiesHouseNumber", "123"));

        Classify(legacy, projected, "companiesHouseNumber", sibling)
            .Should()
            .Be(ModelOnlyReason.SiblingHoldsValue);
    }

    [Fact]
    public void AnOrganisationValueNoSiblingHolds_IsNotExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("companiesHouseNumber", "123"));
        var sibling = Application("reg-2", ("companiesHouseNumber", "999"));

        Classify(legacy, projected, "companiesHouseNumber", sibling)
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void ANestedContactValueASiblingHolds_IsExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(
            Registration,
            ("submitterContactDetails", new BsonDocument("fullName", "A Person"))
        );
        var sibling = Application(
            "reg-2",
            ("submitterContactDetails", new BsonDocument("fullName", "A Person"))
        );

        Classify(legacy, projected, "submitterContactDetails.fullName", sibling)
            .Should()
            .Be(ModelOnlyReason.SiblingHoldsValue);
    }

    [Fact]
    public void ARegistrationValueASiblingInTheSameRegistrationHolds_IsExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("nation", "England"));
        var sibling = Application(Registration, ("nation", "England"));

        Classify(legacy, projected, "nation", sibling)
            .Should()
            .Be(ModelOnlyReason.SiblingHoldsValue);
    }

    [Fact]
    public void ARegistrationValueOnlyAnotherRegistrationHolds_IsNotExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration, ("nation", "England"));
        var sibling = Application("reg-2", ("nation", "England"));

        Classify(legacy, projected, "nation", sibling).Should().Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void PreviousNumbersThatAreSiblingsReferences_AreExplained()
    {
        var legacy = Application(Registration, ("registrationReference", "R1"));
        var projected = Application(
            Registration,
            ("registrationReference", "R2"),
            ("previousRegistrationNumbers", new BsonArray { "R1", "R0" })
        );
        var sibling = Application(
            Registration,
            ("registrationReference", "R2"),
            ("previousRegistrationNumbers", new BsonArray { "R0" })
        );

        Classify(legacy, projected, "previousRegistrationNumbers", sibling)
            .Should()
            .Be(ModelOnlyReason.PreviousNumberOfSibling);
    }

    [Fact]
    public void APreviousNumberNoApplicationEverHeld_IsNotExplained()
    {
        var legacy = Application(Registration, ("registrationReference", "R1"));
        var projected = Application(
            Registration,
            ("previousRegistrationNumbers", new BsonArray { "R1", "R9" })
        );
        var sibling = Application(Registration, ("registrationReference", "R2"));

        Classify(legacy, projected, "previousRegistrationNumbers", sibling)
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void AProcessingTypeTheExporterFlagGives_IsExplained()
    {
        var legacy = Application(Registration, ("isExporter", true));
        var projected = Application(Registration, ("wasteProcessingType", "exporter"));

        Classify(legacy, projected, "wasteProcessingType")
            .Should()
            .Be(ModelOnlyReason.DerivedFromFlag);
    }

    [Fact]
    public void AProcessingTypeTheExporterFlagContradicts_IsNotExplained()
    {
        var legacy = Application(Registration, ("isExporter", true));
        var projected = Application(Registration, ("wasteProcessingType", "reprocessor"));

        Classify(legacy, projected, "wasteProcessingType").Should().Be(ModelOnlyReason.NoSource);
    }

    [Fact]
    public void APathInsideAList_IsNotExplained()
    {
        var legacy = Application(Registration);
        var projected = Application(Registration);

        Classify(legacy, projected, "overseasSites.sites[].siteName")
            .Should()
            .Be(ModelOnlyReason.NoSource);
    }

    [Theory]
    [InlineData("SiblingHoldsValue", true)]
    [InlineData("PreviousNumberOfSibling", true)]
    [InlineData("DerivedFromFlag", true)]
    [InlineData("SeededFromReEx", true)]
    [InlineData("NoSource", false)]
    public void OnlyNoSourceIsUnexplained(string reason, bool explained) =>
        ModelOnlyClassifier.IsExplained(Enum.Parse<ModelOnlyReason>(reason)).Should().Be(explained);
}
