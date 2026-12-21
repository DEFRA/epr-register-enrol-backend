using EprRegisterEnrolBackend.AccreditationApplication.Models;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

// RA-928: ReEx keeps one accreditation per registration, so a re-accreditation seeds from it
// whichever earlier year it is from, and the result carries that year, not the one asked for.
public partial class HttpReExApiAdapterTests
{
    [Theory]
    [InlineData(2027)]
    [InlineData(2028)]
    [InlineData(2031)]
    public async Task GetAccreditationBeforeAsync_AccreditationFromAnEarlierYear_ReturnsItWithItsOwnYear(
        int beforeYear
    )
    {
        // OrganisationJson's accreditations are valid from 2026.
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationBeforeAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            beforeYear
        );

        result.IsSuccess.Should().BeTrue(because: result.Error?.Message);
        result.Value!.Year.Should().Be(2026);
        result.Value.AccreditationId.Should().Be("acc-reprocessor-1");
        result.Value.AccreditationNumber.Should().Be("A26ER5000000912AL");
    }

    [Theory]
    [InlineData(2026)]
    [InlineData(2025)]
    public async Task GetAccreditationBeforeAsync_AccreditationNotFromAnEarlierYear_ReturnsNotFound(
        int beforeYear
    )
    {
        var sut = BuildSut(OrganisationJson);

        var result = await sut.GetAccreditationBeforeAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            beforeYear
        );

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(404);
    }

    // The exact-year lookup the IsNewSite scanner and first applications use is unchanged.
    [Fact]
    public async Task GetAccreditationAsync_StillNeedsTheExactYear()
    {
        var sut = BuildSut(OrganisationJson);

        var exact = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2026
        );
        var later = await sut.GetAccreditationAsync(
            "6a2fcd74e16883c137d01188",
            "reg-reprocessor-1",
            MaterialType.Aluminium,
            2027
        );

        exact.IsSuccess.Should().BeTrue(because: exact.Error?.Message);
        exact.Value!.Year.Should().Be(2026);
        later.StatusCode.Should().Be(404);
    }
}
