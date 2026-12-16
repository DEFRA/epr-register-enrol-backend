using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.Test.AccreditationApplication.Endpoints;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// AccreditationApplicationTestFactory (fake application persistence, fake uploads, substituted
// adapters) plus an in-memory change-request store. The substituted adapter accepts every change request,
// giving each site a work item and an in-year change reference, unless a test says otherwise.
// inYearChangesEnabled is the feature flag that maps the routes at all.
// RA-739: with caseManagement given, the real HttpCaseWorkingApiAdapter replaces the substitute
// and sends its HTTP calls to that handler, which stands in for ManagementBe.
public class AccreditationChangeTestFactory : AccreditationApplicationTestFactory
{
    public const string CaseManagementUrl = "http://management-be.test";

    public FakeChangeRequestPersistence FakeChangeRequests { get; } = new();

    private readonly bool _inYearChangesEnabled;
    private readonly HttpMessageHandler? _caseManagement;

    // The default answer is set here, not in ConfigureWebHost: that runs when the host starts, so it would replace an
    // answer a test had already configured.
    public AccreditationChangeTestFactory(bool inYearChangesEnabled = true, HttpMessageHandler? caseManagement = null)
    {
        _inYearChangesEnabled = inYearChangesEnabled;
        _caseManagement = caseManagement;
        AcceptChangeRequests(MockCaseWorkingAdapter);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting(FeatureFlags.InYearChangesEnabledKey, _inYearChangesEnabled ? "true" : "false");
        // As in Program, the change-request store exists only with the flag on.
        if (_inYearChangesEnabled)
        {
            builder.ConfigureServices(services =>
                services.AddSingleton<IChangeRequestPersistence>(FakeChangeRequests)
            );
        }
        if (_caseManagement is not null)
        {
            builder.UseSetting("CaseWorking:Url", CaseManagementUrl);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ICaseWorkingApiAdapter, HttpCaseWorkingApiAdapter>();
                services
                    .AddHttpClient("DefaultClient")
                    .ConfigurePrimaryHttpMessageHandler(() => new NonDisposingHandler(_caseManagement));
            });
        }
    }

    private static void AcceptChangeRequests(ICaseWorkingApiAdapter adapter) =>
        adapter
            .SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Any<ChangeRequestApplicant>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                // Null while a test configures its own answer over this one: NSubstitute runs this callback then.
                var request = call.Arg<AccreditationChangeRequest>();
                var sites = request?.Sites ?? [];
                return new ChangeRequestSubmissionResult(
                    [
                        .. sites.Select(
                            (site, index) =>
                                new SiteWorkItemResult(site.SiteId, $"IYC-ORS-2026-{index + 1:D5}", Guid.NewGuid())
                        ),
                    ],
                    ["SUB-2026-0001"],
                    // RA-497: a tonnage band upgrade is one work item of its own.
                    request?.TonnageBandUpgrade is null ? null : new("IYC-TON-2026-0001", Guid.NewGuid())
                );
            });

    // The client factory disposes the handlers it builds; the caller owns the fake.
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing) { }
    }
}
