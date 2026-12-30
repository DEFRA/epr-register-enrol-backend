using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AdminApi.ModelComparison;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-931: the comparison must read the Legacy collection itself in every phase. After the cut (LegacyWrites off),
// IAccreditationApplicationPersistence is the model-backed one, so a comparer reading through it would compare the
// model with its own projection and call every application matching.
public class ModelComparisonRegistrationTests
{
    private static readonly Dictionary<string, string?> s_cut = new()
    {
        ["DomainModel:ExpandEnabled"] = "true",
        ["DomainModel:DualWriteSeed"] = "true",
        ["DomainModel:DualWrite"] = "true",
        ["DomainModel:ReadFromModel"] = "true",
        ["DomainModel:LegacyWrites"] = "false",
    };

    private static ServiceCollection Register(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddDomainModel(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services;
    }

    [Fact]
    public void AfterTheCut_TheComparisonIsRegisteredAndReadsLegacyNotTheModelBackedPersistence()
    {
        var services = Register(s_cut);

        // The cut has replaced the interface...
        services
            .Single(d => d.ServiceType == typeof(IAccreditationApplicationPersistence))
            .ImplementationType.Should()
            .NotBe(typeof(AccreditationApplicationPersistence));
        // ...the comparison is still there...
        services.Should().Contain(d => d.ServiceType == typeof(ModelComparisonService));
        services.Should().Contain(d => d.ServiceType == typeof(ApplicationComparer));
        // ...and its Legacy side is the Legacy collection's own persistence, not the replaced interface.
        typeof(ApplicationComparer)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(p => p.ParameterType)
            .Should()
            .Contain(typeof(AccreditationApplicationPersistence))
            .And.NotContain(typeof(IAccreditationApplicationPersistence));
    }
}
