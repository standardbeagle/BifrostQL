using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// The RESP data commands (read, scan, write) each catch their own failures, so the
    /// condition -> wire-error mapping has to live in one place or the three drift apart.
    /// These pin the funnel's two outcomes.
    /// </summary>
    public class RespCommandErrorTests
    {
        [Fact]
        public void A_database_refusal_of_a_null_for_a_required_column_is_an_invalid_value_on_every_engine()
        {
            var sqlServer = new FakeDriverException();
            sqlServer.Data["HelpLink.EvtID"] = "515";
            var mySql = new FakeDriverException("23000");
            mySql.Data["Server Error Code"] = 1364;
            var drivers = new Exception[]
            {
                sqlServer,
                mySql,
                new FakeDriverException("23502"),
                new Microsoft.Data.Sqlite.SqliteException("SQLite Error 19: 'NOT NULL constraint failed: t.name'.", 19, 1299),
            };

            var replies = drivers.Select(d => RespCommandError.Map(BifrostExecutionError.FromDatabaseException(d)));

            replies.Should().AllBe(RespProtocol.InvalidValueError);
        }

        private sealed class FakeDriverException : System.Data.Common.DbException
        {
            public FakeDriverException(string? sqlState = null) : base("the column name takes no null") => SqlState = sqlState;
            public override string? SqlState { get; }
        }

        [Fact]
        public void AuthorizationDenial_MapsToNoPerm_NotInternalError()
        {
            // An access denial reported as "internal error" tells the client the server
            // faulted and the command is worth retrying. It can never succeed on retry.
            var denied = new BifrostExecutionError("Access denied on table main.products column price")
                { ErrorCode = BifrostExecutionError.AccessDeniedCode };

            var mapped = RespCommandError.Map(denied);

            mapped.Should().StartWith("NOPERM");
            mapped.Should().Be(RespProtocol.AccessDeniedError);
        }

        [Fact]
        public void AuthorizationDenial_WireErrorCarriesNoIdentifier()
        {
            // The category crosses the wire; the denied table/column must not, or the
            // error becomes a way to enumerate a schema the caller cannot read.
            var denied = new BifrostExecutionError("Access denied on table main.products column price")
                { ErrorCode = BifrostExecutionError.AccessDeniedCode };

            var mapped = RespCommandError.Map(denied);

            mapped.Should().NotContain("products");
            mapped.Should().NotContain("price");
            mapped.Should().NotContain("main.");
        }

        [Fact]
        public void ReadOnlyCallerRefusal_MapsToNoPerm()
            => RespCommandError.Map(BifrostQL.Core.Auth.ReadOnlyCaller.Refusal()).Should().Be(RespProtocol.AccessDeniedError);

        [Fact]
        public void SchemaReloadedRefusal_MapsToTryAgain_WithTheFixedTextOnly()
        {
            // A read a reload overtook is retryable; the detail (table, endpoint) stays in the log.
            var stale = new BifrostExecutionError("stale read of main.products on /graphql")
                { ErrorCode = QueryIntentExecutor.StaleModelCode };

            var mapped = RespCommandError.Map(stale);

            mapped.Should().Be("TRYAGAIN " + QueryIntentExecutor.StaleModelMessage);
            mapped.Should().NotContain("products").And.NotContain("/graphql");
        }

        [Theory]
        [InlineData(BifrostExecutionError.InvalidValueCode)]
        [InlineData(BifrostQL.Core.Storage.FileStorageErrors.FileReferenceNotAllowedCode)]
        public void InvalidValue_MapsToItsOwnFixedError_NotInternalError(string code)
        {
            // A value the column cannot hold is the caller's to fix: "internal error" told the
            // client to retry a command that can never succeed. The authored text can echo the
            // value, so only the fixed reply crosses the wire.
            var invalid = new BifrostExecutionError("'abc' is not a valid integer for main.products.qty")
                { ErrorCode = code };

            var mapped = RespCommandError.Map(invalid);

            mapped.Should().Be(RespProtocol.InvalidValueError);
            mapped.Should().NotBe(RespProtocol.InternalError);
            mapped.Should().NotContain("abc").And.NotContain("products");
        }

        [Fact]
        public void UntaggedExecutionError_StaysGenericInternalError()
        {
            // Anything not positively identified as a denial keeps the sanitized generic
            // string — fail closed, and never forward Bifrost-internal text.
            const string sensitive = "column secret_x does not exist in table users";

            var mapped = RespCommandError.Map(new BifrostExecutionError($"Database error: {sensitive}"));

            mapped.Should().Be(RespProtocol.InternalError);
            mapped.Should().NotContain("secret_x");
        }

        [Fact]
        public void UnexpectedException_StaysGenericInternalError()
        {
            var mapped = RespCommandError.Map(new InvalidOperationException("boom in the driver"));

            mapped.Should().Be(RespProtocol.InternalError);
            mapped.Should().NotContain("boom");
        }
    }
}
