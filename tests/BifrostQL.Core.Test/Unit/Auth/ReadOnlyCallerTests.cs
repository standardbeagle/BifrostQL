using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Auth;

/// <summary>
/// X-93's read-only callers: the <c>read_only</c> user-context flag, the GraphQL refusal of a
/// mutation operation before it runs, and the write-pipeline backstop every other front door hits.
/// </summary>
public sealed class ReadOnlyCallerTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("t", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("no", false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(1L, true)]
    [InlineData(null, false)]
    public void The_flag_reads_the_shapes_engines_return(object? value, bool expected)
        => ReadOnlyCaller.IsReadOnly(new Dictionary<string, object?> { [ReadOnlyCaller.ContextKey] = value })
            .Should().Be(expected);

    [Fact]
    public void A_claim_array_reads_true_when_any_element_is()
        => ReadOnlyCaller.IsReadOnly(new Dictionary<string, object?> { ["read_only"] = new[] { "true" } }).Should().BeTrue();

    [Fact]
    public void No_flag_and_no_context_are_not_read_only()
    {
        ReadOnlyCaller.IsReadOnly(new Dictionary<string, object?>()).Should().BeFalse();
        ReadOnlyCaller.IsReadOnly(null).Should().BeFalse();
    }

    [Fact]
    public void An_engine_write_is_never_the_callers()
    {
        var context = new Dictionary<string, object?>
        {
            [ReadOnlyCaller.ContextKey] = true,
            [PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker,
        };
        ReadOnlyCaller.IsReadOnly(context).Should().BeFalse();
        context[PolicyIdentity.EngineContextKey] = "forged";
        ReadOnlyCaller.IsReadOnly(context).Should().BeTrue("only the unforgeable marker is the engine");
    }

    [Theory]
    [InlineData(MutationType.Insert)]
    [InlineData(MutationType.Update)]
    [InlineData(MutationType.Delete)]
    public async Task The_write_pipeline_refuses_every_write_of_a_read_only_caller(MutationType type)
    {
        var transformer = new ReadOnlyCallerMutationTransformer();
        var table = Substitute.For<IDbTable>();
        var context = new MutationTransformContext
        {
            Model = Substitute.For<IDbModel>(),
            UserContext = new Dictionary<string, object?> { ["read_only"] = true },
        };

        transformer.AppliesTo(table, type, context).Should().BeTrue();
        var result = await transformer.TransformAsync(table, type, new Dictionary<string, object?> { ["a"] = 1 }, context);

        result.Errors.Should().Equal(ReadOnlyCaller.Message);
        result.ErrorCode.Should().Be(ReadOnlyCaller.Code);
        transformer.Priority.Should().BeLessThan(100, "it sits in the security band");
    }

    [Fact]
    public void The_write_pipeline_leaves_other_callers_alone()
    {
        var context = new MutationTransformContext
        {
            Model = Substitute.For<IDbModel>(),
            UserContext = new Dictionary<string, object?> { ["read_only"] = false },
        };
        new ReadOnlyCallerMutationTransformer().AppliesTo(Substitute.For<IDbTable>(), MutationType.Insert, context).Should().BeFalse();
    }

    private static async Task<(ExecutionResult Result, bool Ran)> ExecuteAsync(string query, bool readOnly, string? operationName = null)
    {
        var ran = false;
        var options = new ExecutionOptions
        {
            Query = query,
            OperationName = operationName,
            UserContext = new Dictionary<string, object?> { ["read_only"] = readOnly },
        };
        var result = await new ReadOnlyCallerRefusal().ExecuteAsync(options, _ =>
        {
            ran = true;
            return Task.FromResult(new ExecutionResult { Executed = true });
        });
        return (result, ran);
    }

    [Theory]
    [InlineData("mutation { notes(insert: { body: \"x\" }) }", null)]
    [InlineData("mutation W { notes_batch(actions: []) }", null)]
    [InlineData("query R { notes { data { id } } } mutation W { notes(delete: { id: 1 }) }", "W")]
    [InlineData("query R { notes { data { id } } } mutation W { notes(delete: { id: 1 }) }", null)]
    public async Task A_read_only_callers_mutation_operation_is_refused_before_it_runs(string query, string? operation)
    {
        var (result, ran) = await ExecuteAsync(query, readOnly: true, operation);

        ran.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("TOKEN_READ_ONLY");
        result.Errors![0].Message.Should().Be("This token can only read. Make a token that can write.");
    }

    [Theory]
    [InlineData("{ notes { data { id } } }", null, true)]
    [InlineData("query R { notes { data { id } } } mutation W { notes(delete: { id: 1 }) }", "R", true)]
    [InlineData("mutation { notes(insert: { body: \"x\" }) }", null, false)]
    [InlineData("this is { not graphql", null, true)]
    public async Task Queries_and_other_callers_run(string query, string? operation, bool readOnly)
    {
        var (result, ran) = await ExecuteAsync(query, readOnly, operation);

        ran.Should().BeTrue();
        result.Errors.Should().BeNullOrEmpty();
    }
}
