using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The protocol-independent <see cref="BifrostEngine"/> (binary WS, frontend mounts) and the
/// HTTP <see cref="BifrostDocumentExecutor"/> run one copy of the pre-execution glue. The engine
/// used to let an endpoint-load fault escape to the host, so a binary client saw the raw driver
/// text (here a host name) or an opaque transport failure instead of the HTTP constant.
/// </summary>
public sealed class BifrostEngineErrorMappingTests
{
    private const string DriverText = "A network-related error occurred connecting to db-internal-7.corp:1433";

    private static ServiceProvider Services() => Services(new InvalidOperationException(DriverText));

    private static ServiceProvider Services(Exception loadFault)
    {
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/graphql", () => throw loadFault);
        var filterTransformers = new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() };
        var services = new ServiceCollection();
        services.AddSingleton(pathCache);
        services.AddSingleton<IFilterTransformers>(filterTransformers);
        services.AddSingleton<IQueryTransformerService>(new QueryTransformerService(filterTransformers));
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Engine_EndpointLoadFault_ReturnsTheHttpConstant_AndKeepsTheDriverTextOffTheWire()
    {
        await using var services = Services();
        var engine = new BifrostEngine(new DocumentExecuter(), services.GetRequiredService<PathCache<Inputs>>());

        var result = await engine.ExecuteAsync(
            new BifrostRequest { Query = "{ __typename }", RequestServices = services }, "/graphql");

        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Be("Database connection failed.");
        result.Errors[0].Message.Should().NotContain("db-internal-7");
    }

    [Fact]
    public async Task Engine_AndHttpMiddleware_AnswerTheSameFaultWithTheSameText()
    {
        await using var services = Services();
        var engine = new BifrostEngine(new DocumentExecuter(), services.GetRequiredService<PathCache<Inputs>>());
        var engineResult = await engine.ExecuteAsync(
            new BifrostRequest { Query = "{ __typename }", RequestServices = services }, "/graphql");

        var middleware = new BifrostHttpMiddleware(
            next: _ => Task.CompletedTask,
            serializer: new GraphQLSerializer(),
            documentExecutor: new DocumentExecuter(),
            logger: NullLogger<BifrostHttpMiddleware>.Instance);
        var context = new DefaultHttpContext { RequestServices = services };
        services.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        context.Request.Method = HttpMethods.Post;
        context.Request.PathBase = "/graphql";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { query = "{ __typename }" })));
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var doc = JsonDocument.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync());
        var httpMessage = doc.RootElement.GetProperty("errors")[0].GetProperty("message").GetString();

        httpMessage.Should().Be("Database connection failed.");
        engineResult.Errors.Should().ContainSingle().Which.Message.Should().Be(httpMessage);
    }

    /// <summary>
    /// A model its own metadata validation refuses is a configuration fault, not a database one.
    /// It answered "Database connection failed.", which sent operators to the database, and was
    /// logged only through the pipeline's own category. It now answers the configuration
    /// constant and logs the validator's text at Error through <see cref="BifrostErrorSink"/>.
    /// </summary>
    [Fact]
    public async Task Engine_ModelConfigValidationFault_AnswersTheConfigurationConstant_AndLogsTheDetail()
    {
        const string ValidatorText = "Metadata validation failed: 'schema-reload-channel' is supported on PostgreSQL only (orders.secret_col).";
        await using var services = Services(new InvalidOperationException("Model load failed.", new ModelConfigValidationException(ValidatorText)));
        var engine = new BifrostEngine(new DocumentExecuter(), services.GetRequiredService<PathCache<Inputs>>());
        var sinkLog = new FakeLogger();
        var previous = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = sinkLog;
        BifrostResult result;
        try
        {
            result = await engine.ExecuteAsync(
                new BifrostRequest { Query = "{ __typename }", RequestServices = services }, "/graphql");
        }
        finally
        {
            BifrostErrorSink.Logger = previous;
        }

        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Be("The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.");
        result.Errors[0].Message.Should().NotContain("secret_col");
        sinkLog.Collector.GetSnapshot().Should().Contain(r => r.Level == LogLevel.Error
            && r.Message.Contains(ValidatorText, StringComparison.Ordinal) && r.Exception != null);
    }
}
