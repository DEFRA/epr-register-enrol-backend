using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.Payments;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.DevSeed;

// RA-600: one payment scenario org per regulator, so each agency's routing can be checked by hand.
public sealed class PaymentAgencyScenarioTests
{
    private const int Year = 2026;

    public static TheoryData<int, Nation, string, string?> Agencies =>
        new()
        {
            { 50038, Nation.England, "R26EX0500380001PL", "EA" },
            { 50039, Nation.Wales, "R26WX0500390001PL", "NRW" },
            { 50040, Nation.Scotland, "R26SX0500400001PL", null },
            { 50041, Nation.NorthernIreland, "R26NX0500410001PL", null },
        };

    [Theory]
    [MemberData(nameof(Agencies))]
    public void Each_agency_org_is_seeded_in_its_nation(int orgId, Nation nation, string registration, string? cardRegulator)
    {
        var org = DevExporterOrg.PaymentScenarios.Single(s => s.Org.OrgId == orgId).Org;

        org.Nation.Should().Be(nation);
        org.RegistrationNumberFor(Year).Should().Be(registration);
        DevExporterAccreditationSeedService.ExporterAccreditation(org, Year).Nation.Should().Be(nation);
        DevExporterAccreditationSeedService.ExporterRegistration(org, Year).Nation.Should().Be(nation);
        PaymentRules.RegulatorFor(nation)?.Code.Should().Be(cardRegulator);
        if (cardRegulator is null)
            PaymentRules.RegulatorFor(nation).Should().BeNull();
    }

    [Fact]
    public void The_other_dev_orgs_stay_English() =>
        DevExporterOrg.All.Where(o => o.OrgId < 50038).Should().OnlyContain(o => o.Nation == Nation.England);

    // RA-932: fe-tests' resume-to-pay spec has its own Scotland org, which takes no card payments, so the operator
    // goes straight to bank transfer. Not a payment scenario, so payment-test-data.sh never resets it.
    [Fact]
    public async Task The_resume_pay_org_is_seeded_in_Scotland_and_named_for_SEPA_in_the_stub_registry()
    {
        var org = DevExporterOrg.Find(50051)!;

        org.Name.Should().Be("Resume Pay Scotland Ltd");
        org.Nation.Should().Be(Nation.Scotland);
        org.RegistrationNumberFor(Year).Should().Be("R26SX0500510001PL");
        org.AccreditationNumberFor(Year).Should().Be("A26SX0500510001PL");
        PaymentRules.RegulatorFor(org.Nation).Should().BeNull();
        DevExporterOrg.PaymentScenarios.Should().NotContain(s => s.Org.OrgId == 50051);

        var stub = await new FakeOrganisationPersistence(TimeProvider.System, includeDevExporters: true)
            .GetByOrgIdAsync(50051);
        stub!.SubmittedToRegulator.Should().Be("sepa");
        stub.ReprocessingNations.Should().Equal("scotland");
    }
}
