using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-844: the payments dashboard and alerts count card successes and bank transfers from Information lines. CDP
// defaults to Warning, so without this override those lines are written in dev and test (which log at Debug) but
// not in ext-test, perf-test or prod.
public class PaymentLoggingConfigurationTests
{
    [Fact]
    public void The_shipped_appsettings_logs_payments_at_information()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();

        configuration["Serilog:MinimumLevel:Override:EprRegisterEnrolBackend.Payments"].Should().Be("Information");
    }
}
