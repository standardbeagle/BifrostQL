using System.Reflection;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace BifrostQL.TestDb;

/// <summary>
/// The stock xunit v3 framework plus a <see cref="TestOutcomeTracker"/> on the message bus, so a
/// <see cref="TestDatabase"/> is dropped when the tests that used it passed and kept when one
/// failed. A test assembly that creates databases registers it once:
/// <code>[assembly: Xunit.TestFramework(typeof(OutcomeTrackingTestFramework))]</code>
/// Before the first test it starts the local databases the run needs (<see cref="LocalTestServices"/>).
/// Discovery, ordering, parallelism and every other behaviour are xunit's own.
/// </summary>
public sealed class OutcomeTrackingTestFramework : XunitTestFramework
{
    private readonly string? _configFileName;

    // xunit picks one of these two by hand, so a default value would not do.
    public OutcomeTrackingTestFramework()
    {
    }

    public OutcomeTrackingTestFramework(string? configFileName) : base(configFileName) => _configFileName = configFileName;

    protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly)
        => new Executor(new XunitTestAssembly(assembly, _configFileName));

    private sealed class Executor(IXunitTestAssembly testAssembly) : XunitTestFrameworkExecutor(testAssembly)
    {
        public override async ValueTask RunTestCases(IReadOnlyCollection<IXunitTestCase> testCases, IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions, CancellationToken cancellationToken)
        {
            var tracker = new TestOutcomeTracker();
            TestOutcomeTracker.Active = tracker;
            await new Runner(tracker).RunAsync(TestAssembly, testCases, executionMessageSink, executionOptions, cancellationToken);
        }
    }

    private sealed class Runner(TestOutcomeTracker tracker) : XunitTestAssemblyRunner
    {
        public async ValueTask RunAsync(IXunitTestAssembly testAssembly, IReadOnlyCollection<IXunitTestCase> testCases, IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions, CancellationToken cancellationToken)
        {
            await using var context = new Context(tracker, testAssembly, testCases, executionMessageSink, executionOptions, cancellationToken);
            await context.InitializeAsync();
            await Run(context);
        }

        // Before the first test: the local databases this run needs, started on demand (LocalTestServices).
        protected override async ValueTask<bool> OnTestAssemblyStarting(XunitTestAssemblyRunnerContext ctxt)
        {
            var result = await base.OnTestAssemblyStarting(ctxt);
            await LocalTestServices.EnsureUpAsync(line =>
            {
                Console.Error.WriteLine(line);
                TestContext.Current.SendDiagnosticMessage(line);
            });
            return result;
        }

        protected override async ValueTask<bool> OnTestAssemblyFinished(XunitTestAssemblyRunnerContext ctxt, RunSummary summary)
        {
            // Reported as a test assembly cleanup failure, which fails the run.
            foreach (var error in await tracker.FinishAsync())
                ctxt.Aggregator.Add(error);
            return await base.OnTestAssemblyFinished(ctxt, summary);
        }
    }

    private sealed class Context(TestOutcomeTracker tracker, IXunitTestAssembly testAssembly, IReadOnlyCollection<IXunitTestCase> testCases,
        IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions, CancellationToken cancellationToken)
        : XunitTestAssemblyRunnerContext(testAssembly, testCases, executionMessageSink, executionOptions, cancellationToken)
    {
        protected override IMessageBus CreateMessageBus() => new RecordingMessageBus(base.CreateMessageBus(), tracker);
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
