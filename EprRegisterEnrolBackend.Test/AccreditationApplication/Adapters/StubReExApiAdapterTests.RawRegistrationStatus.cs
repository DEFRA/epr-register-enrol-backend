using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

public partial class StubReExApiAdapterTests
{
    private static StubReExApiAdapter RawStatusStub() =>
        new(new FakeOrganisationPersistence(), NullLogger<StubReExApiAdapter>.Instance);

    // RA-816: the raw value maps to the status GetAccreditationAsync gives for the same registration.
    [Theory]
    [InlineData("50023")]
    [InlineData("50024")]
    [InlineData("e2e-ra816")]
    public async Task GetRawRegistrationStatusAsync_AgreesWithGetAccreditationAsync(string organisationId)
    {
        var registrationId = organisationId switch
        {
            "50023" => FakeOrganisationPersistence.Reg50023.ToString(),
            "50024" => FakeOrganisationPersistence.Reg50024.ToString(),
            _ => ObjectId.GenerateNewId().ToString(),
        };
        var accreditation = await StubAccreditationAsync(organisationId, registrationId);

        var raw = await RawStatusStub()
            .GetRawRegistrationStatusAsync(
                organisationId,
                registrationId,
                TestContext.Current.CancellationToken
            );

        ReExRegistrationStatusMapper
            .Map(raw.Value, organisationId, registrationId, NullLogger.Instance)
            .Value.Should()
            .Be(accreditation.RegistrationStatus);
    }

    [Fact]
    public async Task GetRawRegistrationStatusAsync_UnknownFixtureRegistration_IsNotFound()
    {
        var result = await RawStatusStub()
            .GetRawRegistrationStatusAsync(
                "50023",
                "does-not-exist",
                TestContext.Current.CancellationToken
            );

        result.IsNotFound.Should().BeTrue();
    }
}
