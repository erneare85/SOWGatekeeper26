// Logger.LogFile is process-wide static state; disable parallel test execution to avoid cross-test interference.
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
