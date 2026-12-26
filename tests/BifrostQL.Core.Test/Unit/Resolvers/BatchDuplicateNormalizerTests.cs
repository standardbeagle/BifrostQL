using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;
using BatchAction = BifrostQL.Core.Resolvers.BatchMutationPipeline.BatchAction;

namespace BifrostQL.Core.Test.Unit.Resolvers;

/// <summary>
/// The duplicate-handling contract for batches: duplicates are ALWAYS resolved
/// deterministically in Core, before any SQL, on both the per-row and set-based paths.
/// batch-duplicate-policy picks the resolution: 'last-wins' (default) collapses the
/// actions to their sequential net effect; 'reject' refuses the batch cleanly.
/// </summary>
public sealed class BatchDuplicateNormalizerTests
{
    private static IDbTable BuildTable(string? policy = null)
    {
        var fixture = DbModelTestFixture.Create()
            .WithTable("Orders", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("OrderId").WithPrimaryKey("LineNo")
                    .WithColumn("Status", "nvarchar")
                    .WithColumn("Total", "decimal");
                if (policy is not null)
                    t.WithMetadata("batch-duplicate-policy", policy);
            })
            .Build();
        return fixture.GetTableFromDbName("Orders");
    }

    private static BatchAction Action(MutationAction action, params (string Col, object? Value)[] values)
        => new(action, values.ToDictionary(v => v.Col, v => v.Value));

    private static IDbTable BuildKeyedByType(string dataType)
        => DbModelTestFixture.Create()
            .WithTable("Items", t => t.WithSchema("dbo").WithColumn("Id", dataType, isPrimaryKey: true).WithColumn("Status", "nvarchar"))
            .Build()
            .GetTableFromDbName("Items");

    private const string Uuid = "11111111-aaaa-4bbb-8ccc-dddddddddddd";

    [Fact]
    public void LastWins_DoesNotCollapseAcrossAnInsertOfTheSameKey()
    {
        var result = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
            Action(MutationAction.Insert, ("OrderId", 1), ("LineNo", 1), ("Status", "new")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "edited")),
        });

        result.Select(a => a.Action).Should().Equal(MutationAction.Delete, MutationAction.Insert, MutationAction.Update);
    }

    [Fact]
    public void LastWins_StillCollapsesAcrossAnInsertOfAnotherKey()
    {
        var result = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
            Action(MutationAction.Insert, ("OrderId", 2), ("LineNo", 1), ("Status", "new")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "b")),
        });

        result.Select(a => a.Action).Should().Equal(MutationAction.Insert, MutationAction.Update);
        result[1].Data["Status"].Should().Be("b");
    }

    [Fact]
    public void Reject_StillRefusesADuplicateKeyAcrossAnInsert()
    {
        var act = () => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable("reject"), new[]
        {
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
            Action(MutationAction.Insert, ("OrderId", 1), ("LineNo", 1), ("Status", "new")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "edited")),
        });

        act.Should().Throw<BifrostExecutionError>().WithMessage("*multiple actions for the same key*");
    }

    [Theory]
    [InlineData("uuid", Uuid, "11111111-AAAA-4BBB-8CCC-DDDDDDDDDDDD")]
    [InlineData("uuid", Uuid, "11111111aaaa4bbb8cccdddddddddddd")]
    [InlineData("uuid", Uuid, "{11111111-aaaa-4bbb-8ccc-dddddddddddd}")]
    [InlineData("uuid", Uuid, "1111-1111-aaaa-4bbb-8ccc-dddd-dddd-dddd")]
    [InlineData("uniqueidentifier", Uuid, "11111111-AAAA-4BBB-8CCC-DDDDDDDDDDDD")]
    public void TwoSpellingsOfAUuid_AreOneRow(string dataType, string first, string second)
    {
        var result = BatchDuplicateNormalizer.Normalize(EngineStoring(dataType), BuildKeyedByType(dataType), new[]
        {
            Action(MutationAction.Update, ("Id", first), ("Status", "first")),
            Action(MutationAction.Update, ("Id", second), ("Status", "second")),
        });

        result.Should().ContainSingle().Which.Data["Status"].Should().Be("second");
    }

    [Fact]
    public void AGuidAndItsText_AreOneRow()
    {
        var result = BatchDuplicateNormalizer.Normalize(PostgresDialect.Instance, BuildKeyedByType("uuid"), new[]
        {
            Action(MutationAction.Update, ("Id", Guid.Parse(Uuid)), ("Status", "first")),
            Action(MutationAction.Update, ("Id", Uuid.ToUpperInvariant()), ("Status", "second")),
        });

        result.Should().ContainSingle();
    }

    [Theory]
    [InlineData("uuid", "  " + Uuid + "  ")] // the database refuses it, so it is no row's spelling
    [InlineData("uuid", "not-a-uuid")]
    [InlineData("nvarchar", "11111111-AAAA-4BBB-8CCC-DDDDDDDDDDDD")] // text that looks like one is still text
    public void AnythingElse_KeepsItsOwnIdentity(string dataType, string second)
    {
        var actions = new[]
        {
            Action(MutationAction.Update, ("Id", Uuid), ("Status", "first")),
            Action(MutationAction.Update, ("Id", second), ("Status", "second")),
        };

        BatchDuplicateNormalizer.Normalize(EngineStoring(dataType), BuildKeyedByType(dataType), actions).Should().HaveCount(2);
    }

    [Fact]
    public void CompositeTextKeysThatHoldSeparators_AreTwoRows()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("Parts", t => t.WithSchema("dbo").WithColumn("a", "nvarchar", isPrimaryKey: true)
                .WithColumn("b", "nvarchar", isPrimaryKey: true).WithColumn("Status", "nvarchar"))
            .Build()
            .GetTableFromDbName("Parts");

        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, table, new[]
        {
            Action(MutationAction.Update, ("a", "x|b=y"), ("b", "z"), ("Status", "first")),
            Action(MutationAction.Update, ("a", "x"), ("b", "y|b=z"), ("Status", "second")),
        }).Should().HaveCount(2);
    }

    public static TheoryData<string, object, object> KeysWhosePlainTextIsTheSame => new()
    {
        { "datetime2", new DateTime(2026, 1, 2, 3, 4, 5, 100), new DateTime(2026, 1, 2, 3, 4, 5, 200) },
        { "datetimeoffset", new DateTimeOffset(2026, 1, 2, 3, 4, 5, 100, TimeSpan.Zero), new DateTimeOffset(2026, 1, 2, 3, 4, 5, 200, TimeSpan.Zero) },
        { "time", new TimeOnly(3, 4, 5), new TimeOnly(3, 4, 6) },
        { "varbinary", new byte[] { 1 }, new byte[] { 2 } },
    };

    [Fact]
    public void EqualBytesInTwoArrays_AreOneRow()
    {
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType("varbinary"), new[]
        {
            Action(MutationAction.Update, ("Id", new byte[] { 1, 2 }), ("Status", "first")),
            Action(MutationAction.Update, ("Id", new byte[] { 1, 2 }), ("Status", "second")),
        }).Should().ContainSingle();
    }

    [Fact]
    public void ArrayKeys_AreNeverCollapsed()
    {
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType("integer[]"), new[]
        {
            Action(MutationAction.Delete, ("Id", new[] { 1 })),
            Action(MutationAction.Delete, ("Id", new[] { 2 })),
        }).Should().HaveCount(2);
    }

    [Fact]
    public void DateTimesOfDifferentKind_AreNotCollapsed()
    {
        var utc = new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType("timestamptz"), new[]
        {
            Action(MutationAction.Update, ("Id", utc), ("Status", "first")),
            Action(MutationAction.Update, ("Id", DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)), ("Status", "second")),
        }).Should().HaveCount(2);
    }

    // The column compares both values as the same key, so the order of the three must hold.
    public static TheoryData<string, object, object, bool> KeysTheColumnMayTakeForOne
    {
        get
        {
            var data = new TheoryData<string, object, object, bool>();
            foreach (var insertBetween in new[] { true, false })
            {
                var moment = new DateTime(2026, 1, 2, 3, 4, 5);
                data.Add("datetime", moment, moment.AddMilliseconds(1), insertBetween);
                data.Add("binary", new byte[] { 1, 0 }, new byte[] { 1 }, insertBetween);
                data.Add("varchar", "ABC", "abc", insertBetween);
                data.Add("varchar", "abc ", "abc", insertBetween);
                data.Add("int", "1.0", 1, insertBetween);
                data.Add("varchar", "caf\u00e9", "cafe", insertBetween);
                data.Add("varchar", "stra\u00dfe", "strasse", insertBetween);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(KeysTheColumnMayTakeForOne))]
    public void AnActionOnAKeyTheColumnMayTakeForTheSame_IsNotOvertaken(string dataType, object stored, object rounded, bool insertBetween)
    {
        var actions = new[]
        {
            insertBetween
                ? Action(MutationAction.Delete, ("Id", rounded))
                : Action(MutationAction.Update, ("Id", rounded), ("Status", "first")),
            Action(insertBetween ? MutationAction.Insert : MutationAction.Update, ("Id", stored), ("Status", "second")),
            Action(MutationAction.Update, ("Id", rounded), ("Status", "third")),
        };

        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType(dataType), actions)
            .Should().Equal(actions);
    }

    [Theory]
    [InlineData("varchar", "item-1", "item-10")]
    [InlineData("varchar", "abc", "abd")]
    [InlineData("int", 1, "2")]
    [InlineData("int", "1", "10")]
    [InlineData("\"public\".\"citext\"", "abc", "abd")]
    public void AnActionOnAKeyThatIsCertainlyAnother_IsOvertaken(string dataType, object key, object other)
    {
        var merged = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType(dataType), new[]
        {
            Action(MutationAction.Update, ("Id", key), ("Status", "first")),
            Action(MutationAction.Update, ("Id", other), ("Status", "second")),
            Action(MutationAction.Update, ("Id", key), ("Status", "third")),
        });

        merged.Select(a => a.Data["Status"]).Should().Equal("second", "third");
    }

    [Theory]
    [MemberData(nameof(KeysWhosePlainTextIsTheSame))]
    public void KeysThatDifferOnlyInDetail_AreTwoRows(string dataType, object first, object second)
    {
        BatchAction[] Updates(object other) => new[]
        {
            Action(MutationAction.Update, ("Id", first), ("Status", "first")),
            Action(MutationAction.Update, ("Id", other), ("Status", "second")),
        };

        var table = BuildKeyedByType(dataType);
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, table, Updates(second)).Should().HaveCount(2);
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, table, Updates(first)).Should().ContainSingle();
    }

    [Fact]
    public void DeletesByNullAndByEmptyText_AreTwoDeletes()
    {
        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("Status", null)),
            Action(MutationAction.Delete, ("Status", "")),
        }).Should().HaveCount(2);
    }

    public static TheoryData<ISqlDialect, string> ColumnsTheEngineKeepsAsText => new()
    {
        { SqliteDialect.Instance, "UUID" },
        { SqliteDialect.Instance, "uniqueidentifier" },
        { MySqlDialect.Instance, "uuid" },
        { PostgresDialect.Instance, "uniqueidentifier" }, // no such type there, so a domain or enum
        { SqlServerDialect.Instance, "uuid" }, // likewise an alias, not the engine's own type
    };

    [Theory]
    [MemberData(nameof(ColumnsTheEngineKeepsAsText))]
    public void AColumnTheEngineKeepsAsText_KeepsEachSpelling(ISqlDialect dialect, string dataType)
    {
        var actions = new[]
        {
            Action(MutationAction.Update, ("Id", Uuid), ("Status", "first")),
            Action(MutationAction.Update, ("Id", Uuid.ToUpperInvariant()), ("Status", "second")),
        };

        BatchDuplicateNormalizer.Normalize(dialect, BuildKeyedByType(dataType), actions).Should().HaveCount(2);
    }

    [Fact]
    public void RejectPolicy_RefusesNothing_WhenTheEngineKeepsTheSpellingsAsTwoRows()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("Items", t => t.WithSchema("main")
                .WithPrimaryKey("Id", "UUID")
                .WithColumn("Status", "text")
                .WithMetadata("batch-duplicate-policy", "reject"))
            .Build()
            .GetTableFromDbName("Items");

        BatchDuplicateNormalizer.Normalize(SqliteDialect.Instance, table, new[]
        {
            Action(MutationAction.Update, ("Id", Uuid), ("Status", "first")),
            Action(MutationAction.Update, ("Id", Uuid.ToUpperInvariant()), ("Status", "second")),
        }).Should().HaveCount(2);
    }

    private static ISqlDialect EngineStoring(string dataType) => dataType switch
    {
        "uuid" => PostgresDialect.Instance,
        _ => SqlServerDialect.Instance,
    };

    [Fact]
    public void DistinctKeys_PassThroughUnchanged()
    {
        var actions = new[]
        {
            Action(MutationAction.Insert, ("Status", "new")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
            Action(MutationAction.Delete, ("OrderId", 2), ("LineNo", 1)),
        };

        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), actions);

        normalized.Should().Equal(actions);
    }

    [Fact]
    public void UpdateThenUpdate_MergesPerColumn_LaterWins()
    {
        // The sequential net effect of two updates is a per-column merge: the second
        // action's columns overwrite, the first's untouched columns survive.
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "first"), ("Total", 10m)),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "second")),
        });

        var survivor = normalized.Should().ContainSingle().Which;
        survivor.Action.Should().Be(MutationAction.Update);
        survivor.Data["Status"].Should().Be("second");
        survivor.Data["Total"].Should().Be(10m, "a column only the earlier update set survives the merge");
    }

    [Fact]
    public void UpdateThenDelete_DeleteAbsorbsTheUpdate()
    {
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "moot")),
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
        });

        normalized.Should().ContainSingle().Which.Action.Should().Be(MutationAction.Delete);
    }

    [Fact]
    public void DeleteThenUpdate_DeleteWins_UpdateIsMoot()
    {
        // Sequentially the delete removes the row, then the update matches nothing:
        // the net effect is the delete alone.
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "ghost")),
        });

        normalized.Should().ContainSingle().Which.Action.Should().Be(MutationAction.Delete);
    }

    [Fact]
    public void DeleteThenDelete_CollapsesToOne()
    {
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
        });

        normalized.Should().ContainSingle().Which.Action.Should().Be(MutationAction.Delete);
    }

    [Fact]
    public void SurvivorOrder_FollowsLastOccurrence()
    {
        // The merged update takes the LAST occurrence's position: its "final say" happens
        // after the interleaved action on the other key, and order is deterministic.
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
            Action(MutationAction.Delete, ("OrderId", 2), ("LineNo", 1)),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "b")),
        });

        normalized.Should().HaveCount(2);
        normalized[0].Action.Should().Be(MutationAction.Delete);
        normalized[1].Action.Should().Be(MutationAction.Update);
        normalized[1].Data["Status"].Should().Be("b");
    }

    [Fact]
    public void RejectPolicy_DuplicateKey_IsCleanError_BeforeAnySql()
    {
        var act = () => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable("reject"), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "b")),
        });

        act.Should().Throw<BifrostExecutionError>()
            .WithMessage("*multiple actions*same key*")
            .WithMessage("*batch-duplicate-policy*");
    }

    [Fact]
    public void UpsertCollidingWithAnotherAction_IsCleanError_UnderBothPolicies()
    {
        // An upsert's net effect depends on row existence, so a collision involving one
        // cannot be collapsed deterministically — it is refused, never guessed.
        foreach (var policy in new string?[] { null, "reject" })
        {
            var act = () => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(policy), new[]
            {
                Action(MutationAction.Upsert, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
                Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "b")),
            });
            act.Should().Throw<BifrostExecutionError>().WithMessage("*upsert*");
        }
    }

    [Fact]
    public void NonColliding_Upserts_PassThrough()
    {
        var actions = new[]
        {
            Action(MutationAction.Upsert, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
            Action(MutationAction.Upsert, ("OrderId", 1), ("LineNo", 2), ("Status", "b")),
        };

        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), actions).Should().Equal(actions);
    }

    [Fact]
    public void PredicateDelete_DoesNotCollideWithPkUpdate()
    {
        // A delete keyed by a non-PK predicate has no static row identity: it only
        // collapses against an IDENTICAL predicate, never against PK-keyed actions.
        var normalized = BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("Status", "old")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "old")),
            Action(MutationAction.Delete, ("Status", "old")),
        });

        normalized.Select(a => a.Action).Should().Equal(
            new[] { MutationAction.Delete, MutationAction.Update, MutationAction.Delete }, "the update may move its row out of the condition");
    }

    [Fact]
    public void PredicateDeletes_CollapseWhenNoWriteStandsBetweenThem()
        => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), new[]
        {
            Action(MutationAction.Delete, ("Status", "old")),
            Action(MutationAction.Delete, ("OrderId", 1), ("LineNo", 1)),
            Action(MutationAction.Delete, ("Status", "old")),
        }).Should().HaveCount(2);

    /// <summary>In order the delete takes the row the first update left; merged past it, the row survived.</summary>
    [Fact]
    public void AnUpdateDoesNotCollapsePastAPredicateDelete()
    {
        var actions = new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "x")),
            Action(MutationAction.Delete, ("Status", "x")),
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Total", 5)),
        };

        BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable(), actions).Should().Equal(actions);
    }

    /// <summary>A decimal can't be an attribute argument.</summary>
    [Fact]
    public void WholeDecimalKeys_AreToldApart()
        => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildKeyedByType("decimal(18,0)"), new[]
        {
            Action(MutationAction.Update, ("Id", 1m), ("Status", "first")),
            Action(MutationAction.Update, ("Id", 2m), ("Status", "second")),
            Action(MutationAction.Update, ("Id", 1m), ("Status", "third")),
        }).Should().HaveCount(2);

    [Fact]
    public void UnknownPolicyValue_FailsFast()
    {
        var act = () => BatchDuplicateNormalizer.Normalize(SqlServerDialect.Instance, BuildTable("chaos"), new[]
        {
            Action(MutationAction.Update, ("OrderId", 1), ("LineNo", 1), ("Status", "a")),
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*batch-duplicate-policy*chaos*");
    }
}
