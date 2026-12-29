using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// An intent carrying a profile (<see cref="BifrostProfile.UserContextKey"/>) runs under that
/// profile's model, exactly as a GraphQL request naming the profile does. The intent executors
/// used to resolve the endpoint's base model whatever the stamp, so every rule a profile adds
/// to its metadata (a hidden table, a read-only table, a read-denied column, a tenant filter, a
/// soft-delete column) was ignored by chat tools, MCP tools and every protocol adapter.
/// </summary>
public sealed class IntentProfileModelTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_intent_profile_model_test;Mode=Memory;Cache=Shared";
    private const string EndpointPath = "/graphql";
    private const string Profile = "sales";

    // Hides customers.nickname and nothing else, so customers stays writable under it.
    private const string HiddenOnlyProfile = "hidden-only";

    // Every rule lives ONLY in the profile: the base model publishes both tables raw.
    private static readonly string[] ProfileRules =
    {
        "*.customers { policy-actions: read; policy-read-deny: email; tenant-filter: tenant_id; soft-delete: deleted_at }",
        "*.secrets { visibility: hidden }",
        "*.customers.nickname { visibility: hidden }",
    };

    private SqliteConnection _keepAlive = null!;
    private BifrostProfileRegistry _registry = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec(
            "DROP TABLE IF EXISTS customers; DROP TABLE IF EXISTS secrets;" +
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL, " +
            "tenant_id TEXT NOT NULL, deleted_at TEXT NULL, nickname TEXT NULL);" +
            "INSERT INTO customers VALUES (1, 'Ann', 'ann@example.test', 't1', NULL, 'annie'), " +
            "(2, 'Bob', 'bob@example.test', 't2', NULL, NULL), (3, 'Cat', 'cat@example.test', 't1', '2026-01-01', NULL);" +
            "CREATE TABLE secrets (id INTEGER PRIMARY KEY, note TEXT NOT NULL);" +
            "INSERT INTO secrets VALUES (1, 's3cr3t');");
        _registry = new BifrostProfileRegistry();
        _registry.Add(new BifrostProfile { Name = Profile, Modules = Array.Empty<string>(), Metadata = ProfileRules });
        _registry.Add(new BifrostProfile
        {
            Name = HiddenOnlyProfile, Modules = Array.Empty<string>(),
            Metadata = new[] { "*.customers.nickname { visibility: hidden }" },
        });
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return await cmd.ExecuteScalarAsync();
    }

    /// <summary>The endpoint shape the server bootstraps (ProfileCacheBootstrapper): a base build plus a per-profile cache.</summary>
    private PathCache<Inputs> Endpoints() => Endpoints(Array.Empty<string>(), _registry);

    private static PathCache<Inputs> Endpoints(string[] baseRules, BifrostProfileRegistry registry)
    {
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, async () =>
        {
            var factory = new SqliteDbConnFactory(ConnString);
            var loader = new DbModelLoader(factory, new MetadataLoader(baseRules));
            var read = await loader.ReadAsync();
            var cache = new ProfileModelCache(loader, read, baseRules, null, registry);
            var (model, schema) = cache.GetFor(null);
            return new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["dbSchema"] = schema,
                ["connFactory"] = factory,
                ["profileModelCache"] = cache,
            });
        });
        return pathCache;
    }

    private QueryIntentExecutor Reads(PathCache<Inputs> endpoints) => new(endpoints, new QueryTransformerService(
        new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[]
            {
                new TenantFilterTransformer(), new PolicyFilterTransformer(), new SoftDeleteFilterTransformer(),
            },
        }));

    private static MutationIntentExecutor Writes(PathCache<Inputs> endpoints) => new(endpoints, new MutationTransformersWrap
    {
        Transformers = new IMutationTransformer[]
        {
            new PolicyMutationTransformer(), new SoftDeleteMutationTransformer(), new TenantMutationTransformer(),
        },
    });

    private Dictionary<string, object?> Stamped(string tenant = "t1") => new()
    {
        ["tenant_id"] = tenant,
        [BifrostProfile.UserContextKey] = _registry.Get(Profile),
    };

    private static Dictionary<string, object?> Unstamped(string tenant = "t1") => new() { ["tenant_id"] = tenant };

    private static GqlObjectQuery Select(IDbModel model, string table, params string[] columns)
    {
        var t = model.GetTableFromDbName(table);
        var query = new GqlObjectQuery
        {
            DbTable = t, SchemaName = t.TableSchema, TableName = t.DbName, GraphQlName = t.GraphQlName, Path = t.GraphQlName,
        };
        foreach (var column in columns)
            query.ScalarColumns.Add(new GqlObjectColumn(column));
        return query;
    }

    private static async Task<List<string>> Names(QueryIntentExecutor reads, IDbModel model, IDictionary<string, object?> context)
    {
        var result = await reads.ExecuteAsync(new QueryIntent
        {
            Query = Select(model, "customers", "id", "name"), UserContext = context, Endpoint = EndpointPath,
        });
        return result.Rows.Select(r => (string)r["name"]!).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task StampedRead_AppliesTheProfilesTenantFilterAndSoftDelete()
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);

        // Control: the base model has no row rules, so an unstamped read sees every row.
        (await Names(reads, await reads.GetModelAsync(EndpointPath, Unstamped()), Unstamped()))
            .Should().Equal("Ann", "Bob", "Cat");

        // Under the profile: tenant t2's Bob and soft-deleted Cat are gone.
        var stamped = Stamped();
        (await Names(reads, await reads.GetModelAsync(EndpointPath, stamped), stamped))
            .Should().Equal("Ann");
    }

    [Fact]
    public async Task StampedRead_OfAProfileDeniedColumn_IsRefused()
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);

        var control = await reads.ExecuteAsync(new QueryIntent
        {
            Query = Select(await reads.GetModelAsync(EndpointPath, Unstamped()), "customers", "id", "email"),
            UserContext = Unstamped(), Endpoint = EndpointPath,
        });
        control.Rows.Select(r => r["email"]).Should().Contain("ann@example.test", "control: the base model publishes email");

        var stamped = Stamped();
        var act = async () => await reads.ExecuteAsync(new QueryIntent
        {
            Query = Select(await reads.GetModelAsync(EndpointPath, stamped), "customers", "id", "email"),
            UserContext = stamped, Endpoint = EndpointPath,
        });
        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Contain("not permitted by authorization policy");
    }

    // The seam itself refuses a `visibility: hidden` column a caller names, in every position, so
    // an adapter that skips SchemaReadVisibility cannot read it or use it as a predicate oracle.
    [Theory]
    [InlineData("select")]
    [InlineData("filter")]
    [InlineData("sort")]
    [InlineData("group")]
    [InlineData("aggregate")]
    public async Task StampedRead_NamingAProfileHiddenColumn_IsRefusedAtTheSeam(string position)
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);

        GqlObjectQuery Shape(IDbModel model)
        {
            var grouped = position is "group" or "aggregate";
            var query = grouped ? Select(model, "customers") : Select(model, "customers", "id", "name");
            var table = query.DbTable;
            var nickname = table.ColumnLookup["nickname"];
            var name = table.ColumnLookup["name"];
            switch (position)
            {
                case "select": query.ScalarColumns.Add(new GqlObjectColumn("nickname")); break;
                case "filter": query.Filter = TableFilterFactory.Equals(table, "nickname", "annie"); break;
                case "sort": query.Sort.Add("nickname_asc"); break;
                // The grouped-aggregate surface (MCP bifrost_aggregate, chat aggregate tools): a
                // hidden column as a group key, or as the measure under a visible group key.
                case "group":
                    query.GroupedAggregate = new GroupedAggregate
                    {
                        GroupColumns = new[] { new AggregateGroupColumn(nickname, nickname.GraphQlName) },
                        IncludeCount = true,
                        ValueColumns = Array.Empty<AggregateValueColumn>(),
                    };
                    break;
                default:
                    query.GroupedAggregate = new GroupedAggregate
                    {
                        GroupColumns = new[] { new AggregateGroupColumn(name, name.GraphQlName) },
                        IncludeCount = false,
                        ValueColumns = new[]
                        {
                            new AggregateValueColumn(AggregateOperationType.Max, nickname, "_max", "_max_nickname"),
                        },
                    };
                    break;
            }
            return query;
        }

        // Control: the base model publishes nickname, and the same shape runs.
        var control = await reads.ExecuteAsync(new QueryIntent
        {
            Query = Shape(await reads.GetModelAsync(EndpointPath, Unstamped())), UserContext = Unstamped(), Endpoint = EndpointPath,
        });
        control.Rows.Should().NotBeEmpty();

        var stamped = Stamped();
        var act = async () => await reads.ExecuteAsync(new QueryIntent
        {
            Query = Shape(await reads.GetModelAsync(EndpointPath, stamped)), UserContext = stamped, Endpoint = EndpointPath,
        });
        var error = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.Message.Should().Be("The query references a field that is not permitted by authorization policy.");
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        error.Message.Should().NotContain("nickname").And.NotContain("annie");
    }

    [Fact]
    public async Task StampedModel_LeavesOutTheProfilesHiddenTable_AndABaseBuiltReadOfItIsRefused()
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);
        var baseModel = await reads.GetModelAsync(EndpointPath);
        baseModel.Tables.Select(t => t.DbName).Should().Contain("secrets", "control: the base model publishes secrets");

        var stamped = Stamped();
        (await reads.GetModelAsync(EndpointPath, stamped)).Tables.Select(t => t.DbName)
            .Should().NotContain("secrets").And.Contain("customers");

        var act = async () => await reads.ExecuteAsync(new QueryIntent
        {
            Query = Select(baseModel, "secrets", "id", "note"), UserContext = stamped, Endpoint = EndpointPath,
        });
        var error = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.Message.Should().NotContain("secrets", "a miss names no table on the wire");
    }

    [Fact]
    public async Task StampedIntent_BuiltAgainstTheBaseModel_IsRefusedNotRunUnderBaseMetadata()
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);
        var baseModel = await reads.GetModelAsync(EndpointPath);

        var act = () => Names(reads, baseModel, Stamped());
        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Be("The request's profile is not available.");
    }

    [Fact]
    public async Task StampedWrite_ToAProfileReadOnlyTable_IsRefused()
    {
        var writes = Writes(Endpoints());

        var act = () => writes.ExecuteAsync(new MutationIntent
        {
            Table = "customers", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "renamed" }, PrimaryKey = new object?[] { 1 },
            UserContext = Stamped(), Endpoint = EndpointPath,
        });
        await act.Should().ThrowAsync<Exception>();
        (await Scalar("SELECT name FROM customers WHERE id = 1")).Should().Be("Ann");

        // Control: the same write without the profile runs.
        await writes.ExecuteAsync(new MutationIntent
        {
            Table = "customers", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "renamed" }, PrimaryKey = new object?[] { 1 },
            UserContext = Unstamped(), Endpoint = EndpointPath,
        });
        (await Scalar("SELECT name FROM customers WHERE id = 1")).Should().Be("renamed");
    }

    [Fact]
    public async Task StampedWrite_ToAProfileHiddenTable_IsRefusedWithoutNamingIt()
    {
        var writes = Writes(Endpoints());

        var act = () => writes.ExecuteAsync(new MutationIntent
        {
            Table = "secrets", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["note"] = "overwritten" }, PrimaryKey = new object?[] { 1 },
            UserContext = Stamped(), Endpoint = EndpointPath,
        });
        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().NotContain("secrets");
        (await Scalar("SELECT note FROM secrets WHERE id = 1")).Should().Be("s3cr3t");
    }

    private Dictionary<string, object?> HiddenOnly() => new()
    {
        ["tenant_id"] = "t1",
        [BifrostProfile.UserContextKey] = _registry.Get(HiddenOnlyProfile),
    };

    private static MutationIntent NicknameUpdate(IDictionary<string, object?> context, string key, HiddenColumnWrite? capability = null) => new()
    {
        Table = "customers", Action = MutationIntentAction.Update,
        Data = new Dictionary<string, object?> { [key] = "renamed" }, PrimaryKey = new object?[] { 1 },
        UserContext = context, Endpoint = EndpointPath, HiddenColumnWrite = capability,
    };

    // The seam refuses a client write naming a hidden column, by either spelling, with the
    // policy column-write denial and no column name; the table itself stays writable.
    [Theory]
    [InlineData("nickname")]
    [InlineData("NICKNAME")]
    public async Task StampedWrite_NamingAProfileHiddenColumn_IsRefusedAtTheSeam(string key)
    {
        var writes = Writes(Endpoints());

        var act = () => writes.ExecuteAsync(NicknameUpdate(HiddenOnly(), key));
        var error = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.Message.Should().Be("The mutation writes a field that is not permitted by authorization policy.");
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await Scalar("SELECT nickname FROM customers WHERE id = 1")).Should().Be("annie");

        // Control: the same profile writes a visible column of the same row.
        await writes.ExecuteAsync(new MutationIntent
        {
            Table = "customers", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "Anne" }, PrimaryKey = new object?[] { 1 },
            UserContext = HiddenOnly(), Endpoint = EndpointPath,
        });
        (await Scalar("SELECT name FROM customers WHERE id = 1")).Should().Be("Anne");
    }

    [Fact]
    public async Task StampedBatchWrite_NamingAProfileHiddenColumn_IsRefusedAtTheSeam()
    {
        var writes = Writes(Endpoints());

        var act = () => writes.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "customers",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Update,
                    new Dictionary<string, object?> { ["id"] = 1, ["nickname"] = "renamed" }),
            },
            UserContext = HiddenOnly(), Endpoint = EndpointPath,
        });
        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await Scalar("SELECT nickname FROM customers WHERE id = 1")).Should().Be("annie");
    }

    [Fact]
    public async Task EngineWrite_CarryingHiddenColumnWrite_WritesTheHiddenColumn()
    {
        var writes = Writes(Endpoints());

        await writes.ExecuteAsync(NicknameUpdate(HiddenOnly(), "nickname", HiddenColumnWrite.Granted));

        (await Scalar("SELECT nickname FROM customers WHERE id = 1")).Should().Be("renamed");
    }

    [Fact]
    public void HiddenColumnWrite_HasNoPublicWayToMintAValue()
    {
        var type = typeof(HiddenColumnWrite);
        type.IsSealed.Should().BeTrue();
        type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Should().BeEmpty();
        type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Should().BeEmpty();
        type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Should().BeEmpty();
        type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.ReturnType == type).Should().BeEmpty();
    }

    [Fact]
    public async Task StampedProfile_TheRegistryDoesNotHold_IsRefusedNotServedTheBaseModel()
    {
        var reads = Reads(Endpoints());
        var rogue = new Dictionary<string, object?>
        {
            ["tenant_id"] = "t1",
            [BifrostProfile.UserContextKey] = new BifrostProfile
            {
                Name = "unregistered", Modules = Array.Empty<string>(), Metadata = ProfileRules,
            },
        };

        var act = () => reads.GetModelAsync(EndpointPath, rogue);
        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Be("The request's profile is not available.");
    }

    // A profile cache reset (reconnect, the desktop's profile rebind) rebuilds each profile's model
    // as new instances. A stamped query built against the profile model from before the reset is
    // refused as stale (retryable), never run under the old instance's rules; rebuilt, it runs.
    [Fact]
    public async Task StampedIntent_BuiltBeforeAProfileCacheReset_IsRefusedAsStale()
    {
        var endpoints = Endpoints();
        var reads = Reads(endpoints);
        var stamped = Stamped();
        var before = await reads.GetModelAsync(EndpointPath, stamped);
        (await Names(reads, before, stamped)).Should().Equal("Ann");

        (await endpoints.GetValueAsync(EndpointPath)).TryGetValue("profileModelCache", out var cache).Should().BeTrue();
        ((ProfileModelCache)cache!).Reset();

        var act = () => Names(reads, before, stamped);
        var error = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.Message.Should().Be(QueryIntentExecutor.StaleModelMessage);
        error.ErrorCode.Should().Be(QueryIntentExecutor.StaleModelCode);

        var after = await reads.GetModelAsync(EndpointPath, stamped);
        after.Should().NotBeSameAs(before);
        // Rebuilt, the read runs under the profile's rules.
        (await Names(reads, after, stamped)).Should().Equal("Ann");
    }

    // Base rules every overlay below tries to relax: tenant isolation on customers, and a hidden
    // nickname. Seeded so a relaxed rule would show: t1 holds Ann (nickname 'annie') and Cat.
    private static readonly string[] GuardedBaseRules =
    {
        "*.customers { tenant-filter: tenant_id }",
        "*.customers.nickname { visibility: hidden }",
    };

    public static TheoryData<string> RelaxingOverlays => new()
    {
        "*.customers.nickname { visibility: visible }",
        "*.customers { tenant-filter: name }",
        "*.customers { tenant-filter: id }",
    };

    // An overlay may not un-hide a base-hidden column or replace the base tenant filter: a stamped
    // intent under such a profile is refused (the build fails ProfileOverlayGuard), and it is never
    // served the relaxed model or the base model in its place. The base rules still bind an
    // unstamped intent on the same endpoint.
    [Theory]
    [MemberData(nameof(RelaxingOverlays))]
    public async Task StampedIntent_UnderAnOverlayThatRelaxesABaseRule_IsRefused(string overlay)
    {
        var registry = new BifrostProfileRegistry();
        registry.Add(new BifrostProfile { Name = "relaxed", Modules = Array.Empty<string>(), Metadata = new[] { overlay } });
        var endpoints = Endpoints(GuardedBaseRules, registry);
        var reads = Reads(endpoints);
        var stamped = new Dictionary<string, object?>
        {
            ["tenant_id"] = "t1",
            [BifrostProfile.UserContextKey] = registry.Get("relaxed"),
        };

        var resolve = () => reads.GetModelAsync(EndpointPath, stamped);
        (await resolve.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Be("The request's profile is not available.");

        var baseModel = await reads.GetModelAsync(EndpointPath, Unstamped());
        var run = () => Names(reads, baseModel, stamped);
        (await run.Should().ThrowAsync<BifrostExecutionError>())
            .Which.Message.Should().Be("The request's profile is not available.");

        // Control: the base rules hold for an unstamped intent: tenant t1 only, nickname refused.
        (await Names(reads, baseModel, Unstamped())).Should().Equal("Ann", "Cat");
        var hidden = async () => await reads.ExecuteAsync(new QueryIntent
        {
            Query = Select(baseModel, "customers", "id", "nickname"), UserContext = Unstamped(), Endpoint = EndpointPath,
        });
        (await hidden.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    // The same overlays with allowWidening: the operator's explicit opt-in is honoured, which is
    // what makes the refusal above the guard's doing and not a broken profile build.
    [Theory]
    [MemberData(nameof(RelaxingOverlays))]
    public async Task StampedIntent_UnderARelaxingOverlay_WithAllowWidening_Builds(string overlay)
    {
        var registry = new BifrostProfileRegistry();
        registry.Add(new BifrostProfile
        {
            Name = "relaxed", Modules = Array.Empty<string>(), Metadata = new[] { overlay }, AllowWidening = true,
        });
        var reads = Reads(Endpoints(GuardedBaseRules, registry));
        var stamped = new Dictionary<string, object?>
        {
            ["tenant_id"] = "t1",
            [BifrostProfile.UserContextKey] = registry.Get("relaxed"),
        };

        (await reads.GetModelAsync(EndpointPath, stamped)).Tables.Select(t => t.DbName).Should().Contain("customers");
    }
}
