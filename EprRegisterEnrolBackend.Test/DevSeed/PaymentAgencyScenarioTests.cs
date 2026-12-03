using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DevSeed;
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
}
