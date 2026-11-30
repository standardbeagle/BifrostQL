using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Resolvers;

/// <summary>
/// <see cref="BifrostExecutionError.ConnectionFailed"/>, <see cref="BifrostExecutionError.SchemaError"/>
/// and <see cref="BifrostExecutionError.QueryError"/> put their code only in the in-process
/// <see cref="BifrostExecutionError.Extensions"/> dictionary under <c>errorCode</c>. The one wire
/// conversion (<see cref="BifrostGraphQlError.From"/>) copies <see cref="BifrostExecutionError.ErrorCode"/>
/// into <c>extensions.code</c> and never reads that dictionary, so a client saw the type-derived
/// <c>BIFROST_EXECUTION_ERROR</c> instead of <c>CONNECTION_FAILED</c> / <c>SCHEMA_ERROR</c> /
/// <c>QUERY_ERROR</c>, and the gRPC, S3 and blob mappers (which key off <c>ErrorCode</c>) missed them too.
/// </summary>
public sealed class FactoryErrorCodeWireTests
{
    public static TheoryData<string, string> Factories => new()
    {
        { "connection", BifrostExecutionError.ConnectionFailedCode },
        { "schema", BifrostExecutionError.SchemaErrorCode },
        { "query", BifrostExecutionError.QueryErrorCode },
    };

    private static BifrostExecutionError Make(string kind) => kind switch
    {
        "connection" => BifrostExecutionError.ConnectionFailed("server refused"),
        "schema" => BifrostExecutionError.SchemaError("bad column", "orders"),
        "query" => BifrostExecutionError.QueryError("bad selection", "orders.id"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(Factories))]
    public void FactoryCode_ReachesExtensionsCode(string kind, string expected)
    {
        var error = Make(kind);

        error.ErrorCode.Should().Be(expected, "wire mappers classify by ErrorCode");
        BifrostGraphQlError.From(error).Code.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Factories))]
    public void FactoryCode_IsNotCarriedUnderASecondKey(string kind, string _)
    {
        var extensions = Make(kind).Extensions;

        (extensions is null || !extensions.ContainsKey("errorCode")).Should().BeTrue(
            "the code has one home; a second key is the split clients had to check both of");
    }

    [Fact]
    public void ErrorWithoutCode_KeepsTheTypeDerivedCode()
    {
        // Control: the conversion only overrides the code when ErrorCode is set.
        BifrostGraphQlError.From(new BifrostExecutionError("plain")).Code.Should().Be("BIFROST_EXECUTION_ERROR");
    }
}
