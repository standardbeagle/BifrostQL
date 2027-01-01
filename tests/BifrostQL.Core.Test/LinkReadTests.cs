using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// The rules of a link read (<see cref="LinkRead"/>): model load, the filter shape a link caller
/// must send, the read funnel's decision and the constant-time exact match. The HTTP behaviour
/// is in <c>BifrostQL.Server.Test.LinkReadHttpTests</c>.
/// </summary>
public sealed class LinkReadTests
{
    private const string Token = "tok_0123456789abcdef0123456789abcdef";

    private static IDbModel Model(Action<DbModelTestFixture.TableBuilder>? link = null, string? linkPaths = null)
    {
        var fixture = DbModelTestFixture.Create()
            .WithTable("invoice_link", t =>
            {
                t.WithPrimaryKey("id").WithColumn("token", "nvarchar").WithColumn("number", "nvarchar")
                    .WithColumn("total", "int");
                if (link is null)
                    t.WithMetadata(MetadataKeys.Security.LinkRead, "token");
                else
                    link(t);
            })
            .WithTable("invoices", t => t.WithPrimaryKey("id").WithColumn("tenant_id", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "tenant_id"));
        if (linkPaths is not null)
            fixture.WithModelMetadata(MetadataKeys.Security.LinkPaths, linkPaths);
        return fixture.Build();
    }

    private static IDictionary<string, object?> LinkCaller(bool strict = true)
    {
        var context = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        LinkRead.MarkCaller(context, strict);
        return context;
    }

    private static QueryTransformContext Context(IDbModel model, IDictionary<string, object?> userContext,
        TableFilter? filter, bool nested = false)
        => new()
        {
            Model = model,
            UserContext = userContext,
            QueryType = QueryType.Standard,
            Filter = filter,
            IsNestedQuery = nested,
        };

    private static TableFilter Filter(IDbTable table, object filter) => TableFilter.FromObject(filter, table);

    private static Dictionary<string, object?> Op(string op, object? value) => new() { [op] = value };

    [Fact]
    public void ModelLoad_AcceptsAStringLinkColumn()
    {
        var act = () => ModelConfigValidator.Validate(Model());
        act.Should().NotThrow();
    }

    [Fact]
    public void ModelLoad_RefusesLinkReadOnATenantFilteredObject()
    {
        var model = Model(t => t.WithColumn("tenant_id", "int")
            .WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Security.TenantFilter, "tenant_id"));

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("link-read").And.Contain("tenant");
    }

    [Theory]
    [InlineData("total", "must be a string")]
    [InlineData("missing", "does not have")]
    public void ModelLoad_RefusesALinkColumnThatIsNotAString(string column, string reason)
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, column));

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(reason);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("i/")]
    [InlineData("/i")]
    [InlineData("/i/../graphql/")]
    [InlineData("/i/%2e/")]
    [InlineData("/i//")]
    public void ModelLoad_RefusesALinkPathThatIsNotAPlainPrefix(string prefix)
    {
        var act = () => ModelConfigValidator.Validate(Model(linkPaths: prefix));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("link-paths");
    }

    [Fact]
    public void LinkPaths_AreParsedAndMatchOnlyUnderTheirPrefix()
    {
        var paths = LinkRead.ParsePaths(Model(linkPaths: "/i/, /e/"));

        paths.Should().Equal("/i/", "/e/");
        LinkRead.IsUnderPrefix("/i/abc", paths).Should().BeTrue();
        LinkRead.IsUnderPrefix("/I/abc", paths).Should().BeTrue();
        LinkRead.IsUnderPrefix("/i", paths).Should().BeFalse();
        LinkRead.IsUnderPrefix("/invoices", paths).Should().BeFalse();
        LinkRead.IsUnderPrefix("/graphql", paths).Should().BeFalse();
    }

    [Fact]
    public void LinkCaller_ReadsTheLinkObjectByAnExactValue_AndNoOtherTransformerApplies()
    {
        var model = Model();
        var table = model.GetTableFromDbName("invoice_link");
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });

        LinkRead.TryScope(table, Context(model, LinkCaller(), filter), out var scope).Should().BeTrue();

        scope!.ColumnName.Should().Be("token");
        scope.Next!.RelationName.Should().Be("_eq");
        scope.Next.Value.Should().Be(Token);
    }

    [Fact]
    public void LinkCaller_MayAndOtherColumnPredicates()
    {
        var model = Model();
        var table = model.GetTableFromDbName("invoice_link");
        var filter = Filter(table, new Dictionary<string, object?>
        {
            ["and"] = new List<object?>
            {
                new Dictionary<string, object?> { ["token"] = Op("_eq", Token) },
                new Dictionary<string, object?> { ["number"] = Op("_contains", "INV") },
            },
        });

        LinkRead.TryScope(table, Context(model, LinkCaller(), filter), out _).Should().BeTrue();
    }

    public static IEnumerable<object?[]> NotALinkRead()
    {
        yield return new object?[] { "no filter", null };
        yield return new object?[] { "_neq", new Dictionary<string, object?> { ["token"] = Op("_neq", Token) } };
        yield return new object?[] { "_in", new Dictionary<string, object?> { ["token"] = Op("_in", new List<object?> { Token }) } };
        yield return new object?[] { "_contains", new Dictionary<string, object?> { ["token"] = Op("_contains", Token) } };
        yield return new object?[] { "_starts_with", new Dictionary<string, object?> { ["token"] = Op("_starts_with", Token[..10]) } };
        yield return new object?[] { "a short value", new Dictionary<string, object?> { ["token"] = Op("_eq", Token[..31]) } };
        yield return new object?[] { "a null value", new Dictionary<string, object?> { ["token"] = Op("_eq", null) } };
        yield return new object?[] { "only another column", new Dictionary<string, object?> { ["number"] = Op("_eq", "INV-1") } };
        yield return new object?[] { "an or around the _eq", new Dictionary<string, object?>
        {
            ["or"] = new List<object?>
            {
                new Dictionary<string, object?> { ["token"] = Op("_eq", Token) },
                new Dictionary<string, object?> { ["number"] = Op("_neq", "x") },
            },
        } };
        yield return new object?[] { "an or beside the _eq", new Dictionary<string, object?>
        {
            ["token"] = Op("_eq", Token),
            ["or"] = new List<object?> { new Dictionary<string, object?> { ["number"] = Op("_neq", "x") } },
        } };
        yield return new object?[] { "a second predicate on the link column", new Dictionary<string, object?>
        {
            ["and"] = new List<object?>
            {
                new Dictionary<string, object?> { ["token"] = Op("_eq", Token) },
                new Dictionary<string, object?> { ["token"] = Op("_neq", "x") },
            },
        } };
        yield return new object?[] { "two operators on the link column", new Dictionary<string, object?>
        {
            ["token"] = new Dictionary<string, object?> { ["_eq"] = Token, ["_gt"] = "a" },
        } };
    }

    [Theory]
    [MemberData(nameof(NotALinkRead))]
    public void LinkCaller_IsRefused_WhenTheFilterIsNotAnExactLinkValue(string because, object? filterObject)
    {
        var model = Model();
        var table = model.GetTableFromDbName("invoice_link");
        var filter = filterObject is null ? null : Filter(table, filterObject);

        var act = () => LinkRead.TryScope(table, Context(model, LinkCaller(), filter), out _);

        act.Should().Throw<LinkReadRefusedException>(because)
            .Which.Message.Should().Be(LinkRead.RefusedMessage).And.NotContain(Token);
    }

    [Fact]
    public void LinkCaller_IsRefused_OnANestedRead()
    {
        var model = Model();
        var table = model.GetTableFromDbName("invoice_link");
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });

        var act = () => LinkRead.TryScope(table, Context(model, LinkCaller(), filter, nested: true), out _);

        act.Should().Throw<LinkReadRefusedException>();
    }

    [Fact]
    public void StrictLinkCaller_ReachesNoOtherObject()
    {
        var model = Model();
        var invoices = model.GetTableFromDbName("invoices");

        var act = () => LinkRead.TryScope(invoices, Context(model, LinkCaller(strict: true), null), out _);

        act.Should().Throw<LinkReadRefusedException>();
        LinkRead.TryScope(invoices, Context(model, LinkCaller(strict: false), null), out _)
            .Should().BeFalse("auth off: the other objects keep the ordinary rules");
    }

    [Fact]
    public void SignedInCaller_IsRefusedALinkObjectWithNoPolicyLines()
    {
        var model = Model();
        var table = model.GetTableFromDbName("invoice_link");
        var signedIn = new Dictionary<string, object?> { ["user_id"] = "u1", ["tenant_id"] = 1 };
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });

        var act = () => LinkRead.TryScope(table, Context(model, signedIn, filter), out _);

        act.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public void SignedInCaller_ReadsALinkObjectThroughItsPolicyLines()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.Actions, "read[staff]"));
        var table = model.GetTableFromDbName("invoice_link");
        var staff = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "staff" } };

        LinkRead.TryScope(table, Context(model, staff, null), out _)
            .Should().BeFalse("the ordinary transformers scope the rows the policy lets it read");
    }

    [Fact]
    public void SignedInCaller_WithoutTheGrantItsPolicyLinesName_IsRefused_EvenWithNoPolicyModule()
    {
        // Decided at the funnel, so a profile that composes no policy transformer still refuses.
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.Actions, "read[staff]"));
        var table = model.GetTableFromDbName("invoice_link");
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });
        var wrap = new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() };

        var act = () => wrap.GetCombinedFilter(table, Context(model, new Dictionary<string, object?> { ["user_id"] = "u1" }, filter));

        act.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    // X-26: the admin role read every account's link rows when the object carried no read line
    // of its own, because the empty-actions admin bypass let it through (`policy-default: deny`
    // forces an empty-actions policy on every table). A link object never takes that bypass.
    [Theory]
    [InlineData("no lines, default allow", null, null)]
    [InlineData("no lines, default deny", "deny", null)]
    [InlineData("a column deny but no actions", null, "number")]
    [InlineData("a column deny but no actions, default deny", "deny", "number")]
    public void AdminCaller_IsRefusedALinkObject_ItsOwnLinesDoNotOpen(string because, string? policyDefault, string? readDeny)
    {
        var model = Model(t =>
        {
            t.WithMetadata(MetadataKeys.Security.LinkRead, "token").WithMetadata(MetadataKeys.Policy.AdminRole, "admin");
            if (policyDefault is not null) t.WithMetadata(MetadataKeys.Policy.Default, policyDefault);
            if (readDeny is not null) t.WithMetadata(MetadataKeys.Policy.ReadDeny, readDeny);
        });
        var table = model.GetTableFromDbName("invoice_link");
        var admin = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "admin" } };
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });

        var act = () => LinkRead.TryScope(table, Context(model, admin, filter), out _);

        act.Should().Throw<BifrostExecutionError>(because).Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        var policy = PolicyConfigCollector.FromTable(table);
        foreach (var action in Enum.GetValues<PolicyAction>())
            new PolicyEvaluator().CanAct(policy, action, PolicyIdentity.FromUserContext(admin)).Allowed
                .Should().BeFalse($"{because}: {action} is closed on every surface that asks the evaluator");
    }

    [Fact]
    public void AdminCaller_ReadsALinkObject_WhoseOwnLinesListRead()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithMetadata(MetadataKeys.Policy.Default, "deny")
            .WithMetadata(MetadataKeys.Policy.Actions, "read[staff]"));
        var table = model.GetTableFromDbName("invoice_link");
        var admin = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "admin" } };

        LinkRead.TryScope(table, Context(model, admin, null), out _).Should().BeFalse("its own line opens read, and the admin bypass covers the grant");
    }

    // A Core-only host may compose a write chain without the policy transformer; a link object
    // is still closed to a write its own lines do not open (the read funnel's twin).
    [Theory]
    [InlineData(MutationType.Update)]
    [InlineData(MutationType.Insert)]
    [InlineData(MutationType.Delete)]
    public async Task AWrite_ToALinkObject_IsRefused_WhenTheChainHasNoPolicyTransformer(MutationType mutationType)
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.AdminRole, "admin"));
        var table = model.GetTableFromDbName("invoice_link");
        var wrap = new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() };
        var context = new MutationTransformContext
        {
            Model = model,
            UserContext = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "admin" } },
        };

        var result = await wrap.TransformAsync(table, mutationType,
            new Dictionary<string, object?> { ["id"] = 1, ["number"] = "INV-9" }, context);

        result.Errors.Should().NotBeEmpty();
        result.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public async Task AWrite_ToALinkObject_ItsOwnLinesOpen_PassesAnEmptyChain()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.Actions, "read,update[staff]"));
        var table = model.GetTableFromDbName("invoice_link");
        var wrap = new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() };
        var context = new MutationTransformContext
        {
            Model = model,
            UserContext = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "staff" } },
        };

        var result = await wrap.TransformAsync(table, MutationType.Update,
            new Dictionary<string, object?> { ["id"] = 1, ["number"] = "INV-9" }, context);

        result.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// An approved change carries the columns the server stamped when it was queued; a closed one
    /// among them was not sent by the caller. Any other write naming it is still refused.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovedWrite_ToALinkObject_MayCarryAStampedColumn_OnAnEmptyChain(bool approved)
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Approval.Marker, MetadataKeys.Approval.Enabled)
            .WithMetadata(MetadataKeys.Approval.ApproverRole, "manager")
            .WithMetadata(MetadataKeys.Policy.Actions, "read,update[staff]")
            .WithMetadata(MetadataKeys.Policy.WriteDeny, "total"));
        var context = new MutationTransformContext
        {
            Model = model,
            UserContext = new Dictionary<string, object?>
            {
                ["user_id"] = "u1", ["roles"] = new[] { "staff" },
                ["bifrost.approval.stamped-columns"] = new object?[] { "total" },
            },
        };
        if (approved)
            foreach (var (key, value) in new ApprovedReplay(1, "priya").ToMutationState())
                context.MutationState[key] = value;

        var result = await new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() }.TransformAsync(
            model.GetTableFromDbName("invoice_link"), MutationType.Update,
            new Dictionary<string, object?> { ["id"] = 1, ["number"] = "INV-9", ["total"] = 5 }, context);

        if (approved)
            result.Errors.Should().BeEmpty();
        else
            result.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public void AnOrdinaryTable_KeepsTheEmptyActionsAdminBypass()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithMetadata(MetadataKeys.Policy.Default, "deny"));
        var table = model.GetTableFromDbName("invoice_link");
        var admin = PolicyIdentity.FromUserContext(new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { "admin" } });

        new PolicyEvaluator().CanAct(PolicyConfigCollector.FromTable(table), PolicyAction.Read, admin).Allowed.Should().BeTrue();
    }

    [Fact]
    public void LinkCaller_StillReadsByItsToken_UnderDenyByDefault()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithMetadata(MetadataKeys.Policy.Default, "deny"));
        var table = model.GetTableFromDbName("invoice_link");
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });

        LinkRead.TryScope(table, Context(model, LinkCaller(), filter), out var scope).Should().BeTrue();
        scope!.ColumnName.Should().Be("token");
    }

    [Fact]
    public void LinkRead_KeepsSoftDelete_EvenWhenTheRequestAsksToIncludeDeleted()
    {
        var model = Model(t => t.WithColumn("deleted_at", "datetime2")
            .WithMetadata(MetadataKeys.Security.LinkRead, "token")
            .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at"));
        var table = model.GetTableFromDbName("invoice_link");
        var userContext = LinkCaller(strict: false);
        userContext[ModuleApiRegistry.ScopedKey(SoftDeleteFilterTransformer.IncludeDeletedKey, table)] = true;
        var filter = Filter(table, new Dictionary<string, object?> { ["token"] = Op("_eq", Token) });
        var wrap = new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new SoftDeleteFilterTransformer() } };

        var combined = wrap.GetCombinedFilter(table, Context(model, userContext, filter));

        combined!.FilterType.Should().Be(FilterType.And, "the link scope is ANDed with the soft-delete filter");
        combined.And.Should().Contain(f => f.ColumnName == "deleted_at");
    }

    [Fact]
    public void AClaimCannotPoseAsALinkCaller()
    {
        var claimed = new Dictionary<string, object?> { [LinkRead.UserContextKey] = new[] { "true" } };

        LinkRead.CallerOf(claimed).Should().BeNull();
    }

    [Theory]
    [InlineData(Token, true)]
    [InlineData("TOK_0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData(Token + " ", false)]
    [InlineData("tok_0123456789abcdef0123456789abcde", false)]
    [InlineData("", false)]
    public void ValueMatches_IsAnExactMatch(string stored, bool expected)
    {
        LinkRead.ValueMatches(Token, stored).Should().Be(expected);
    }

    [Fact]
    public void ValueMatches_RefusesANullOrNonStringStoredValue()
    {
        LinkRead.ValueMatches(Token, null).Should().BeFalse();
        LinkRead.ValueMatches(Token, 42).Should().BeFalse();
    }

    [Fact]
    public void ValueMatches_ComparesDigestsWithFixedTimeEquals()
    {
        // The constant-time property is the BCL's (CryptographicOperations.FixedTimeEquals over
        // fixed-length SHA-256 digests); a wall-clock assertion would be flaky. This pins that the
        // comparison is not a short-circuiting string compare by reading the source.
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "BifrostQL.Core", "Auth", "LinkRead.cs"));
        var body = source[source.IndexOf("public static bool ValueMatches", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("\n    }", StringComparison.Ordinal)];

        body.Should().Contain("CryptographicOperations.FixedTimeEquals").And.Contain("SHA256.HashData");
        body.Should().NotContain("string.Equals").And.NotContain("==").And.NotContain(".Equals(");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
