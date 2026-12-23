namespace EprRegisterEnrolBackend.Test.TestSupport;

// For tests that time something against the shared mongod (MongoIntegrationFixture). Alongside the rest of the suite,
// that mongod is busy enough to make a one-second seed take minutes and a sub-second request take over five seconds
// (RA-939). Tests in this collection run with nothing else alongside.
[CollectionDefinition(nameof(RunsAlone), DisableParallelization = true)]
public sealed class RunsAlone;
