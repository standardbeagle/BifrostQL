using System;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// Retention configs that loaded and then never purged:
/// <list type="bullet">
/// <item><c>retain</c> without <c>soft-delete-hard-role</c>: the purge's hard delete is refused
/// on a table that names no hard-delete role;</item>
/// <item><c>retain</c> / <c>ttl</c> on a table with no primary key: the sweep addresses rows by key;</item>
/// <item>an anchor of bare <c>timestamp</c> on SQL Server, where that type is rowversion.</item>
/// </list>
/// </summary>
public sealed class RetentionLoadValidationTests
{
    private static Action Validate(Action<DbModelTestFixture.TableBuilder> table, ITypeMapper? typeMapper = null)
    {
        var fixture = DbModelTestFixture.Create();
        if (typeMapper is not null)
            fixture.WithTypeMapper(typeMapper);
        var model = fixture.WithTable("orders", t => { t.WithSchema("dbo"); table(t); }).Build();
        return () => ModelConfigValidator.Validate(model);
    }

    [Fact]
    public void Retain_WithoutHardDeleteRole_RefusesLoad()
    {
        var act = Validate(t => t
            .WithPrimaryKey("id")
            .WithColumn("deleted_at", "datetime2", isNullable: true)
            .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at")
            .WithMetadata(MetadataKeys.Retention.Retain, "30d"));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.SoftDelete.HardDeleteRole);
    }

    [Fact]
    public void Retain_WithHardDeleteRole_Loads()
    {
        var act = Validate(t => t
            .WithPrimaryKey("id")
            .WithColumn("deleted_at", "datetime2", isNullable: true)
            .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at")
            .WithMetadata(MetadataKeys.SoftDelete.HardDeleteRole, "purger")
            .WithMetadata(MetadataKeys.Retention.Retain, "30d"));

        act.Should().NotThrow();
    }

    [Fact]
    public void Ttl_OnAKeylessTable_RefusesLoad()
    {
        var act = Validate(t => t
            .WithColumn("created_at", "datetime2")
            .WithMetadata(MetadataKeys.Retention.Ttl, "30d after created_at"));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("primary key");
    }

    [Fact]
    public void Ttl_OnAKeyedTable_Loads()
    {
        var act = Validate(t => t
            .WithPrimaryKey("id")
            .WithColumn("created_at", "datetime2")
            .WithMetadata(MetadataKeys.Retention.Ttl, "30d after created_at"));

        act.Should().NotThrow();
    }

    [Fact]
    public void Ttl_AnchoredOnSqlServerTimestamp_RefusesLoad()
    {
        var act = Validate(t => t
            .WithPrimaryKey("id")
            .WithColumn("row_ver", "timestamp")
            .WithMetadata(MetadataKeys.Retention.Ttl, "30d after row_ver"), SqlServerTypeMapper.Instance);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("row-version");
    }

    [Fact]
    public void Ttl_AnchoredOnTimestamp_LoadsWhereTimestampIsADateTime()
    {
        // MySQL and SQLite: bare timestamp is a date-time.
        var act = Validate(t => t
            .WithPrimaryKey("id")
            .WithColumn("row_ver", "timestamp")
            .WithMetadata(MetadataKeys.Retention.Ttl, "30d after row_ver"));

        act.Should().NotThrow();
    }
}
