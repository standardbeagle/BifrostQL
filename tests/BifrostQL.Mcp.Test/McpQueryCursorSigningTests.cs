using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// A <c>bifrost_query</c> cursor was unsigned base64 JSON: any caller holding one (a leaked
    /// transcript, a shared agent log) could replay it, and any caller could forge one. Every other
    /// front door MACs its continuation token against the caller and the query it was issued for
    /// (protocol-adapter-security: MAC continuation cookies). The MCP cursor now does too: another
    /// caller's cursor, a cursor carried to another endpoint, and an edited cursor are each refused
    /// with the one invalid-cursor prompt, and none of them runs a read.
    /// </summary>
    public sealed class McpQueryCursorSigningTests
    {
        private static readonly IDictionary<string, object?> Alice = Identity("alice", "t1");
        private static readonly IDictionary<string, object?> Mallory = Identity("mallory", "t2");

        private static IDictionary<string, object?> Identity(string user, string tenant) => new Dictionary<string, object?>
        {
            ["user_id"] = user,
            ["id"] = user,
            ["tenant_id"] = tenant,
            ["roles"] = new[] { "member" },
        };

        private static IDbModel Model()
        {
            var columns = new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", OrdinalPosition = 1, IsPrimaryKey = true },
                new ColumnDto { ColumnName = "name", GraphQlName = "name", DataType = "nvarchar(50)", OrdinalPosition = 2 },
            };
            var notes = new DbTable
            {
                DbName = "notes",
                GraphQlName = "notes",
                NormalizedName = "notes",
                TableSchema = "dbo",
                TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(c => c.DbName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
                Metadata = new Dictionary<string, object?>(),
            };
            return new DbModel { Tables = [notes], Metadata = new Dictionary<string, object?>() };
        }

        private static async Task<string> FirstCursorAsync(PagingExecutor reads, IDictionary<string, object?> caller, string? endpoint = null)
        {
            var first = await QueryAsync(reads, caller, new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement("notes"),
                ["page"] = JsonSerializer.SerializeToElement(new { limit = 1 }),
            }, endpoint);
            return first["nextCursor"]!.GetValue<string>();
        }

        private static Task<JsonObject> ContinueAsync(
            PagingExecutor reads, IDictionary<string, object?> caller, string cursor, string? endpoint = null)
            => QueryAsync(reads, caller, new Dictionary<string, JsonElement>
            {
                ["page"] = JsonSerializer.SerializeToElement(new { cursor }),
            }, endpoint);

        [Fact]
        public async Task The_issuing_caller_continues_with_its_own_cursor()
        {
            var reads = new PagingExecutor(Model());
            var cursor = await FirstCursorAsync(reads, Alice);

            // A fresh but equal identity snapshot (the next request's projection) is the same caller.
            var second = await ContinueAsync(reads, Identity("alice", "t1"), cursor);

            second["offset"]!.GetValue<int>().Should().Be(1);
            reads.Calls.Should().Be(2);
        }

        [Fact]
        public async Task Another_callers_cursor_is_refused_without_running_a_read()
        {
            var reads = new PagingExecutor(Model());
            var cursor = await FirstCursorAsync(reads, Alice);

            var replay = () => ContinueAsync(reads, Mallory, cursor);

            (await replay.Should().ThrowAsync<ToolPromptException>()).Which.Message
                .Should().Be(QueryCursor.InvalidCursorMessage);
            reads.Calls.Should().Be(1, "a refused cursor builds no read");
        }

        [Fact]
        public async Task A_cursor_carried_to_another_endpoint_is_refused()
        {
            var reads = new PagingExecutor(Model());
            var cursor = await FirstCursorAsync(reads, Alice, endpoint: "/graphql");

            var replay = () => ContinueAsync(reads, Alice, cursor, endpoint: "/admin");

            (await replay.Should().ThrowAsync<ToolPromptException>()).Which.Message
                .Should().Be(QueryCursor.InvalidCursorMessage);
            reads.Calls.Should().Be(1);
        }

        [Theory]
        [InlineData("Offset", "0")]
        [InlineData("Limit", "2")]
        public async Task An_edited_cursor_is_refused_even_when_every_value_is_valid(string property, string rawValue)
        {
            var reads = new PagingExecutor(Model());
            var cursor = await FirstCursorAsync(reads, Alice);

            var edited = Edit(cursor, property, JsonNode.Parse(rawValue));
            var replay = () => ContinueAsync(reads, Alice, edited);

            (await replay.Should().ThrowAsync<ToolPromptException>()).Which.Message
                .Should().Be(QueryCursor.InvalidCursorMessage);
            reads.Calls.Should().Be(1);
        }

        /// <summary>
        /// Rewrites one field of the cursor's JSON payload and keeps everything else, the shape of a
        /// forged continuation: the payload is the segment before the '.', when there is one.
        /// </summary>
        private static string Edit(string cursor, string property, JsonNode? value)
        {
            var dot = cursor.IndexOf('.');
            var payload = dot < 0 ? cursor : cursor[..dot];
            var json = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(payload)))!.AsObject();
            json[property] = value;
            var rewritten = ToBase64Url(Encoding.UTF8.GetBytes(json.ToJsonString()));
            return dot < 0 ? Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString())) : rewritten + cursor[dot..];
        }

        private static byte[] FromBase64Url(string value)
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
        }

        private static string ToBase64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static async Task<JsonObject> QueryAsync(
            IQueryIntentExecutor reads, IDictionary<string, object?> caller, Dictionary<string, JsonElement> args, string? endpoint)
            => await DataTools.ExecuteQueryAsync(
                reads, endpoint,
                _ => ValueTask.FromResult(caller),
                new CallToolRequestParams { Name = "bifrost_query", Arguments = args },
                CancellationToken.None);

        /// <summary>Answers one row per page out of three.</summary>
        private sealed class PagingExecutor(IDbModel model) : IQueryIntentExecutor
        {
            public int Calls { get; private set; }
            public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(model);
            public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                Calls++;
                var offset = intent.Query.Offset ?? 0;
                return Task.FromResult(new QueryIntentResult
                {
                    Rows = new[] { (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = offset + 1, ["name"] = "n" } },
                    TotalCount = 3,
                    Sql = "",
                });
            }
        }
    }
}
