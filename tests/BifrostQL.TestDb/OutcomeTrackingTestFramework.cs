using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BifrostQL.TestDb;

/// <summary>
/// The stock xunit v2 framework plus a <see cref="TestOutcomeTracker"/> on the message bus, so a
/// <see cref="TestDatabase"/> is dropped when the tests that used it passed and kept when one
/// failed. A test assembly that creates databases registers it once:
/// <code>[assembly: Xunit.TestFramework(OutcomeTrackingTestFramework.TypeName, OutcomeTrackingTestFramework.AssemblyName)]</code>
/// Before the first test it starts the local databases the run needs (<see cref="LocalTestServices"/>).
/// Discovery, ordering, parallelism and every other behaviour are xunit's own.
/// </summary>
public sealed class OutcomeTrackingTestFramework : XunitTestFramework
{
    public const string TypeName = "BifrostQL.TestDb.OutcomeTrackingTestFramework";
    public const string AssemblyName = "BifrostQL.TestDb";

    public OutcomeTrackingTestFramework(IMessageSink messageSink) : base(messageSink)
    {
    }

    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
        => new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor : XunitTestFrameworkExecutor
    {
        public Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
            : base(assemblyName, sourceInformationProvider, diagnosticMessageSink)
        {
        }

        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            using var runner = new Runner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }

    private sealed class Runner : XunitTestAssemblyRunner
    {
        private readonly TestOutcomeTracker _tracker;

        public Runner(ITestAssembly testAssembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink,
            IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
            : base(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
        {
            _tracker = new TestOutcomeTracker(diagnosticMessageSink);
            TestOutcomeTracker.Active = _tracker;
        }

        protected override IMessageBus CreateMessageBus() => new RecordingMessageBus(base.CreateMessageBus(), _tracker);

        // Before the first test: the local databases this run needs, started on demand (LocalTestServices).
        protected override async Task AfterTestAssemblyStartingAsync()
        {
            await base.AfterTestAssemblyStartingAsync();
            await LocalTestServices.EnsureUpAsync(line =>
            {
                Console.Error.WriteLine(line);
                DiagnosticMessageSink.OnMessage(new DiagnosticMessage(line));
            });
        }

        protected override async Task BeforeTestAssemblyFinishedAsync()
        {
            await base.BeforeTestAssemblyFinishedAsync();
            // Reported as a test assembly cleanup failure, which fails the run.
            foreach (var error in await _tracker.FinishAsync())
                Aggregator.Add(error);
        }
    }

    private sealed class RecordingMessageBus : IMessageBus
    {
        private readonly IMessageBus _inner;
        private readonly TestOutcomeTracker _tracker;

        public RecordingMessageBus(IMessageBus inner, TestOutcomeTracker tracker)
        {
            _inner = inner;
            _tracker = tracker;
        }

        public bool QueueMessage(IMessageSinkMessage message) => _inner.QueueMessage(_tracker.Observe(message));

        public void Dispose() => _inner.Dispose();
    }
}
