using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// The <c>state-audit</c> keys: the one parse the writer and model load share, and what model load
/// refuses. That the audit row commits with the transition is proven on PostgreSQL in
/// <c>StateAuditInTransactionTests</c>.
/// </summary>
public sealed class StateAuditConfigTests
{
    private const string Shape = "action=what, entity-id=row_key, reason=why";

    private static IDbModel Model(
        string? mode = null, string? target = null, string? columns = null,
        string? rootMode = null, string? rootTarget = null, string? rootColumns = null, bool stateMachine = true)
    {
        var fixture = DbModelTestFixture.Create();
        void Root(string key, string? value) { if (value is not null) fixture.WithModelMetadata(key, value); }
        Root(MetadataKeys.StateMachine.Audit, rootMode);
        Root(MetadataKeys.StateMachine.AuditTable, rootTarget);
        Root(MetadataKeys.StateMachine.AuditColumns, rootColumns);
        return fixture
            .WithTable("tickets", t =>
            {
                t.WithSchema("public").WithPrimaryKey("id").WithColumn("status", "varchar");
                if (stateMachine)
                    t.WithMetadata(MetadataKeys.StateMachine.StateColumn, "status")
                        .WithMetadata(MetadataKeys.StateMachine.InitialState, "open")
                        .WithMetadata(MetadataKeys.StateMachine.States, "open,closed")
                        .WithMetadata(MetadataKeys.StateMachine.Transitions, "open->closed");
                if (mode is not null) t.WithMetadata(MetadataKeys.StateMachine.Audit, mode);
                if (target is not null) t.WithMetadata(MetadataKeys.StateMachine.AuditTable, target);
                if (columns is not null) t.WithMetadata(MetadataKeys.StateMachine.AuditColumns, columns);
            })
            .WithTable("audit_log", t =>
            {
                t.WithSchema("public").WithColumn("id", "int", isPrimaryKey: true, isIdentity: true);
                foreach (var name in new[] { "action", "entity_type", "entity_id", "created_at" })
                    t.WithColumn(name, "varchar");
                foreach (var name in new[] { "actor_user_id", "tenant_id", "summary" })
                    t.WithColumn(name, "varchar", isNullable: true);
            })
            .WithTable("moves", t => t.WithSchema("public")
                .WithColumn("id", "int", isPrimaryKey: true, isIdentity: true)
                .WithColumn("what", "varchar").WithColumn("row_key", "varchar")
                .WithColumn("why", "varchar", isNullable: true)
                .WithColumn("secret", "varchar", isNullable: true)
                .WithColumnMetadata("secret", MetadataKeys.Crypto.Encrypt, "aes-256-gcm")
                .WithColumnMetadata("secret", MetadataKeys.Crypto.KeyRef, "config:audit"))
            .Build();
    }

    private static StateAuditConfig Config(IDbModel model) => StateAuditConfig.For(model.GetTableFromDbName("tickets"));

    [Fact]
    public void AbsentKeys_KeepTheAuditAfterCommit()
    {
        Config(Model()).InTransaction.Should().BeFalse();
        Config(Model(mode: "after-commit")).InTransaction.Should().BeFalse();
        Config(Model(rootMode: "in-transaction", stateMachine: false)).InTransaction.Should().BeFalse("a table with no state machine has no transition");
    }

    [Fact]
    public void InTransaction_DefaultsToAuditLogInItsOwnShape()
    {
        var model = Model(mode: "In-Transaction");

        Config(model).FindTarget(model)!.DbName.Should().Be("audit_log");
        Config(model).Columns.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["action"] = "action", ["entity"] = "entity_type", ["entity-id"] = "entity_id", ["actor"] = "actor_user_id",
            ["tenant"] = "tenant_id", ["event"] = "summary", ["at"] = "created_at",
        });
    }

    [Fact]
    public void RootValues_AreDefaults_AndTheTablesOwnWin()
    {
        var root = Model(rootMode: "in-transaction", rootTarget: "public.moves", rootColumns: Shape);
        Config(root).InTransaction.Should().BeTrue();
        Config(root).ReasonColumn.Should().Be("why");
        Config(root).FindTarget(root)!.DbName.Should().Be("moves");

        Config(Model(mode: "after-commit", rootMode: "in-transaction")).InTransaction.Should().BeFalse();
    }

    [Fact]
    public void WellFormedKeys_AreAcceptedAtModelLoad()
    {
        foreach (var model in new[]
        {
            Model(mode: "in-transaction"),
            Model(mode: "in-transaction", target: "public.moves", columns: Shape),
            Model(rootMode: "in-transaction", rootTarget: "moves", rootColumns: Shape),
            Model(mode: "after-commit", rootMode: "in-transaction", rootTarget: "moves", rootColumns: Shape),
            Model(mode: "in-transaction", rootTarget: "moves", rootColumns: Shape),
        })
        {
            var act = () => ModelConfigValidator.Validate(model);
            act.Should().NotThrow();
        }
    }

    public static TheoryData<IDbModel, string> Refused() => new()
    {
        { Model(mode: "in-transcation"), "must be 'after-commit' or 'in-transaction'" },
        { Model(rootMode: "yes", stateMachine: false), ":root [state-audit]" },
        { Model(mode: "in-transaction", stateMachine: false), "the table has no state machine" },
        { Model(target: "moves"), "has no effect without 'state-audit: in-transaction'" },
        { Model(mode: "after-commit", columns: Shape), "has no effect without 'state-audit: in-transaction'" },
        { Model(rootTarget: "moves"), "has no effect without 'state-audit: in-transaction'" },
        { Model(mode: "in-transaction", target: "nowhere"), "the audit table does not exist" },
        { Model(mode: "in-transaction", target: "other.audit_log"), "the audit table does not exist" },
        { Model(mode: "in-transaction", target: "tickets"), "a table cannot be its own audit table" },
        { Model(mode: "in-transaction", target: "moves", columns: "action=what, entity-id=row_key, note=why"), "'note' is not an audit field" },
        { Model(mode: "in-transaction", target: "moves", columns: "action"), "is not 'field=column'" },
        { Model(mode: "in-transaction", target: "moves", columns: "action=what, entity-id=WHAT"), "listed more than once" },
        { Model(mode: "in-transaction", target: "moves", columns: "action=what, action=row_key"), "listed more than once" },
        { Model(mode: "in-transaction", target: "moves", columns: Shape + ", from=gone"), "the column does not exist" },
        { Model(mode: "in-transaction", target: "moves", columns: Shape + ", at=id"), "is filled by the database" },
        { Model(mode: "in-transaction", target: "moves", columns: Shape + ", actor=secret"), "is encrypted" },
        { Model(mode: "in-transaction", target: "moves", columns: "action=what"), "requires a value for the column" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void AnAuditThatCannotBeWritten_IsRefusedAtModelLoad(IDbModel model, string reason)
    {
        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<Exception>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void TheReasonArgument_ExistsOnlyWhereAColumnStoresIt()
    {
        string[] Arguments(IDbModel model)
            => ModuleApiRegistry.BuiltIns.SelectMany(m => m.GetMutationArguments(model.GetTableFromDbName("tickets"))).Select(a => a.Name).ToArray();

        Arguments(Model(mode: "in-transaction", target: "moves", columns: Shape)).Should().Contain(TransitionReason.Argument);
        Arguments(Model(mode: "in-transaction")).Should().NotContain(TransitionReason.Argument);
        Arguments(Model()).Should().NotContain(TransitionReason.Argument);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATransition_IsRefused_WhenTheAuditWriterIsNotRegistered(bool registered)
    {
        var model = Model(mode: "in-transaction");
        var hooks = new InTransactionMutationHooks(registered
            ? new IInTransactionMutationHook[] { new StateAuditMutationHook() }
            : Array.Empty<IInTransactionMutationHook>());
        var services = new ServiceCollection().AddSingleton(hooks).BuildServiceProvider();

        var result = await new StateMachineMutationTransformer().TransformAsync(
            model.GetTableFromDbName("tickets"), MutationType.Update,
            new Dictionary<string, object?> { ["id"] = 1, ["status"] = "closed" },
            new MutationTransformContext
            {
                Model = model,
                Services = services,
                CurrentRow = new Dictionary<string, object?> { ["status"] = "open" },
                UserContext = new Dictionary<string, object?>(),
            });

        if (registered)
            result.Errors.Should().BeEmpty();
        else
            result.Errors.Should().Equal(StateAuditMutationHook.NotRecordedMessage);
    }
}
