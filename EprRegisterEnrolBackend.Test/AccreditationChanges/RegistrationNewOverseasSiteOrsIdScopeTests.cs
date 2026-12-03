using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-659: both ORS id allocators read one scope. A new registered ORS's id sits only on its change request until the
// grant, so the operator's own add on an accreditation application must not hand it out again.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    [Fact]
    public async Task AddOverseasSite_OnAnAccreditation_SkipsTheOrsIdASubmittedNewOrsHolds()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Active"));
        var submitted = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics", "005"));
        submitted.Status = ChangeRequestStatus.Submitted;
        submitted.Sites[0].Status = ChangeItemStatus.Submitted;
        await SeedRequests(factory, submitted);
        var reaccreditation = await factory
            .Services.GetRequiredService<IAccreditationApplicationPersistence>()
            .CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = Org,
                    OrganisationName = "Delta Green Ltd",
                    RegistrationId = RegistrationId,
                    IsExporter = true,
                    WasteProcessingType = "exporter",
                    Nation = Nation.England,
                    MaterialType = MaterialType.Plastic,
                    Year = Year + 1,
                    ApplicationStatus = ApplicationStatus.Started,
                }
            );

        var response = await client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/{Org}/{reaccreditation!.Id}/overseas-sites",
            new AddOverseasSiteRequest
            {
                SiteName = "Hamburg Recycling",
                AddressLine1 = "Industriestrasse 42",
                TownOrCity = "Hamburg",
                Country = "Germany",
                ContactName = "Hans Muller",
                ContactEmail = "hans@example.com",
                OperationCodes = ["R3"],
                Code1 = "A1181",
                RepatriatedLoads = "Rejected loads returned within 30 days.",
            },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<OverseasSiteModel>(Ct);
        created!.OrsId.Should().Be("006");
    }
}
