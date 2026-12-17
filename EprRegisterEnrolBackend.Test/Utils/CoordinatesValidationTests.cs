using EprRegisterEnrolBackend.Utils;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.Utils;

// RA-914: coordinates with more than 10 decimal places are trimmed to 10 (the string is cut, never
// rounded) rather than refused.
public class CoordinatesValidationTests
{
    [Theory]
    [InlineData("51.12345678901234, -0.12345678901234", "51.1234567890, -0.1234567890")]
    [InlineData("51.99999999999999,-0.99999999999999", "51.9999999999, -0.9999999999")] // no rounding up
    [InlineData("-33.86881234567891 , 151.2092", "-33.8688123456, 151.2092")]
    [InlineData(
        "51.123456789012345678901234567890, -0.123456789012345678901234567890",
        "51.1234567890, -0.1234567890"
    )] // over MaximumLength(50) before trimming
    public void TrimToMaxDecimalPlaces_CutsEachPartToTenDecimalPlaces(string coordinates, string expected)
    {
        CoordinatesValidation.TrimToMaxDecimalPlaces(coordinates).Should().Be(expected);
    }

    [Theory]
    [InlineData("51.5034, -0.1275")]
    [InlineData("52.520008,13.404954")] // spacing left alone when nothing is trimmed
    [InlineData("51.5033999999, -0.1274999999")]
    [InlineData("not-valid")]
    [InlineData("51.5034")]
    [InlineData("51.12345678901234, north")] // a part that isn't a number is left for validation to refuse
    [InlineData("")]
    [InlineData(null)]
    public void TrimToMaxDecimalPlaces_LeavesAnythingElseUnchanged(string? coordinates)
    {
        CoordinatesValidation.TrimToMaxDecimalPlaces(coordinates).Should().Be(coordinates);
    }
}
