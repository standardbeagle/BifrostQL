using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// The registered <see cref="IWorkflowRunner"/>: a <see cref="WorkflowRunner"/> over the host's
    /// definitions, which it reads per run. Definitions that cannot be loaded fail the run with the text
    /// every request is refused with, instead of an exception while the host resolves the runner.
    /// </summary>
    internal sealed class ConfiguredWorkflowRunner(IServiceProvider services) : IWorkflowRunner
    {
        internal const string InvalidConfigurationCode = "invalid_configuration";

        public Task<WorkflowRunResult> RunAsync(
            string name, IDictionary<string, object?> inputs, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => RunAsync(runner => runner.RunAsync(name, inputs, userContext, cancellationToken));

        public Task<WorkflowRunResult> RunAsync(
            WorkflowDefinition workflow, IDictionary<string, object?> inputs, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => RunAsync(runner => runner.RunAsync(workflow, inputs, userContext, cancellationToken));

        private Task<WorkflowRunResult> RunAsync(Func<WorkflowRunner, Task<WorkflowRunResult>> run)
        {
            try
            {
                WorkflowDefinitionsCheck.ThrowIfInvalid(services);
            }
            catch (ModelConfigValidationException ex)
            {
                BifrostErrorSink.Attach(services.GetService<ILoggerFactory>()?.CreateLogger(nameof(BifrostErrorSink)));
                var refusal = BifrostErrorSink.ServerFault(
                    BifrostExecutionPipeline.ConfigurationInvalidMessage, ex.Message, nameof(ConfiguredWorkflowRunner), ex);
                return Task.FromResult(new WorkflowRunResult(
                    false, new Dictionary<string, object?>(), Array.Empty<WorkflowStepTrace>(),
                    new WorkflowRunError(InvalidConfigurationCode, refusal.Message)));
            }
            return run(new WorkflowRunner(
                services.GetRequiredService<IReadOnlyDictionary<string, WorkflowDefinition>>(),
                services.GetRequiredService<IWorkflowDataExecutor>()));
        }
    }
}
