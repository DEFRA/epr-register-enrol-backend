using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Reconciliation;

public class DomainModelReconciliationServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly CapturingLogger<DomainModelReconciliationService> _logger = new();

    private DomainModelReconciliationService Service(string? environment, TimeSpan? interval = null)
    {
        var schema = new DomainModelSchemaStatus();
        schema.Record(HealthCheckResult.Healthy());
        return new DomainModelReconciliationService(
            new ServiceCollection().BuildServiceProvider(),
            schema,
            new TestClock(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc)),
            _logger
        )
        {
            CdpEnvironment = () => environment,
            Interval = interval ?? TimeSpan.FromHours(6),
        };
    }

    [Theory]
    [InlineData("prod")]
    [InlineData("PROD")]
    [InlineData(" prod ")]
    public async Task Start_InLive_NeverRuns(string environment)
    {
        using var service = Service(environment);

        await service.StartAsync(Ct);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var line = _logger.Entries.Should().ContainSingle().Subject;
        line.Message.Should().Contain("never runs in live");
        line.LogLevel.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void Log_ModelOnlyValues_ReportsReasonsAndEachApplicationWithoutValues()
    {
        using var service = Service("test");
        var explained = ObjectId.GenerateNewId();
        var unexplained = ObjectId.GenerateNewId();
        var report = new ReconciliationReport(
            2, 0, 2, 0, 0, 0,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long> { ["permitNumbers"] = 2 },
            [explained, unexplained]
        )
        {
            ModelOnlyExplained = 1,
            ModelOnlyUnexplained = 1,
            ModelOnlyReasons =
            [
                new ModelOnlyReasonCount("permitNumbers", "NoSource", 1),
                new ModelOnlyReasonCount("permitNumbers", "SiblingHoldsValue", 1),
            ],
            ModelOnlyApplications =
            [
                new ModelOnlyApplication(explained, [new ModelOnlyPathReason("permitNumbers", "SiblingHoldsValue")]),
                new ModelOnlyApplication(unexplained, [new ModelOnlyPathReason("permitNumbers", "NoSource")]),
            ],
        };

        service.Log(report);

        var messages = _logger.Entries.Select(e => e.Message).ToList();
        messages.Should().Contain(m => m.Contains("modelOnlyExplained=1 modelOnlyUnexplained=1"));
        // One line for every field and reason (a burst of one line per pair breaks the logging README's rule).
        var reasons = messages.Should().ContainSingle(m => m.Contains("model-only reasons 1-2 of 2:")).Subject;
        reasons.Should().Contain("permitNumbers=NoSource:1").And.Contain("permitNumbers=SiblingHoldsValue:1");
        var applications = messages.Should().ContainSingle(m => m.Contains("model-only applications ")).Subject;
        applications
            .Should()
            .Contain($"{unexplained}: permitNumbers=NoSource")
            .And.Contain($"{explained}: permitNumbers=SiblingHoldsValue");
    }

    [Fact]
    public void Log_MoreModelOnlyApplicationsThanTheCap_SaysHowManyWereNotListed()
    {
        using var service = Service("test");
        var applications = Enumerable
            .Range(0, 203)
            .Select(_ => new ModelOnlyApplication(ObjectId.GenerateNewId(), [new ModelOnlyPathReason("nation", "NoSource")]))
            .ToList();
        var report = new ReconciliationReport(
            203, 0, 203, 0, 0, 0,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            []
        )
        {
            ModelOnlyApplications = applications,
        };

        service.Log(report);

        var lines = _logger.Entries.Where(e => e.Message.Contains("model-only applications ") && !e.Message.Contains("not listed")).ToList();
        // Packed: far fewer lines than applications, each well under the 16 KB split, and 200 applications in all.
        lines.Count.Should().BeInRange(1, 10);
        lines.Should().OnlyContain(e => e.Message.Length < 10_000);
        lines.Sum(e => e.Message.Split("; ").Length).Should().Be(200);
        _logger.Entries.Should().Contain(e => e.Message.EndsWith("model-only applications not listed: 3"));
    }

    [Fact]
    public void Log_ManyModelOnlyFields_PacksUnderTheSplitSizeAndCapsTheLines()
    {
        using var service = Service("test");
        var fields = Enumerable.Range(0, 40).Select(i => new ModelOnlyPathReason($"someVeryLongFieldName{i}", "PreviousNumberOfSibling")).ToList();
        var applications = Enumerable.Range(0, 150).Select(_ => new ModelOnlyApplication(ObjectId.GenerateNewId(), fields)).ToList();
        var report = new ReconciliationReport(
            150, 0, 150, 0, 0, 0,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            []
        )
        {
            ModelOnlyApplications = applications,
        };

        service.Log(report);

        var lines = _logger.Entries.Where(e => e.Message.Contains("model-only applications ")).ToList();
        lines.Count.Should().BeGreaterThan(1).And.BeLessThanOrEqualTo(21);
        lines.Should().OnlyContain(e => e.Message.Length < 10_000);
        _logger.Entries.Should().Contain(e => e.Message.Contains("model-only applications not listed:"));
    }

    // Chris, PR 373 (approval note): the line size is a hard limit, not a target.
    [Fact]
    public void Log_OneApplicationWithMoreFieldsThanALineHolds_IsCutToTheLimitAndSaysSo()
    {
        using var service = Service("test");
        var fields = Enumerable.Range(0, 600).Select(i => new ModelOnlyPathReason($"someVeryLongFieldName{i}", "SiblingHoldsValue")).ToList();
        var report = new ReconciliationReport(
            1, 0, 1, 0, 0, 0,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            []
        )
        {
            ModelOnlyApplications = [new ModelOnlyApplication(ObjectId.GenerateNewId(), fields)],
        };

        service.Log(report);

        var line = _logger.Entries.Single(e => e.Message.Contains("model-only applications ")).Message;
        line.Length.Should().BeLessThan(10_000);
        line.Should().MatchRegex(@"\+\d+ more fields");
    }

    [Fact]
    public void Log_ManyFieldAndReasonPairs_AreFoldedUnderTheSameLimitWithTheRestCounted()
    {
        using var service = Service("test");
        var reasons = Enumerable
            .Range(0, 3000)
            .Select(i => new ModelOnlyReasonCount($"overseasSites.sites[].someVeryLongFieldName{i}", "NoSource", 1))
            .ToList();
        var report = new ReconciliationReport(
            1, 0, 1, 0, 0, 0,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            []
        )
        {
            ModelOnlyReasons = reasons,
        };

        service.Log(report);

        var lines = _logger.Entries.Where(e => e.Message.Contains("model-only reasons")).ToList();
        lines.Count.Should().BeInRange(2, 21);
        lines.Should().OnlyContain(e => e.Message.Length < 10_000);
        _logger.Entries.Should().Contain(e => e.Message.Contains("model-only reasons not listed:"));
    }

    private async Task WaitForLogsAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_logger.Entries.Count < count && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, Ct);
        }
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("test")]
    [InlineData("ext-test")]
    public async Task Start_InATestEnvironment_TriesToRun(string environment)
    {
        using var service = Service(environment);

        await service.StartAsync(Ct);
        // The provider has no reconciler, so getting as far as resolving one is the proof it went ahead.
        await WaitForLogsAsync(1);
        await service.StopAsync(Ct);

        var line = _logger.Entries.Should().ContainSingle().Subject;
        line.LogLevel.Should().Be(LogLevel.Error);
        line.Message.Should()
            .Contain(
                $"{nameof(InvalidOperationException)} at DomainModelReconciliationService.ReportOnceAsync"
            );
        line.Exception.Should().BeNull();
    }

    [Fact]
    public async Task Start_AFailureBeforeTheReport_NeverEscapesAndIsTriedAgain()
    {
        using var service = Service("test", TimeSpan.FromMilliseconds(10));

        await service.StartAsync(Ct);
        await WaitForLogsAsync(2);

        service
            .ExecuteTask!.IsCompleted.Should()
            .BeFalse("an escaped exception would stop the host");
        await service.StopAsync(Ct);
        _logger.Entries.Count.Should().BeGreaterThanOrEqualTo(2);
        service.ExecuteTask.IsFaulted.Should().BeFalse();
    }
}
