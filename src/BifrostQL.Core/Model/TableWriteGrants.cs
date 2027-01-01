using System.Data.Common;
using BifrostQL.Core.Auth;

namespace BifrostQL.Core.Model;

/// <summary>
/// The write statements the connected database login can make on one table or view: what its
/// grants allow, less what the engine cannot write through a view, read from the engine's own
/// catalog at model load.
/// <para>Presentation only. <c>_dbSchema.allowedActions</c> leaves out an action the login
/// lacks, so a client can hide Add, Edit or Delete before the user starts typing. The
/// database still refuses the write itself (<c>PERMISSION_DENIED</c>); nothing here grants
/// or enforces anything.</para>
/// </summary>
[Flags]
public enum TableWriteGrants
{
    /// <summary>The login can only read the table.</summary>
    None = 0,
    /// <summary>The login may INSERT rows (at least one column, where the engine grants by column).</summary>
    Insert = 1,
    /// <summary>The login may UPDATE rows (at least one column, where the engine grants by column).</summary>
    Update = 2,
    /// <summary>The login may DELETE rows.</summary>
    Delete = 4,
    /// <summary>Every write.</summary>
    All = Insert | Update | Delete,
}

/// <summary>Reads <see cref="TableWriteGrants"/> as table actions.</summary>
public static class TableWriteGrantsExtensions
{
    /// <summary>
    /// Whether <paramref name="grants"/> let the login perform <paramref name="action"/>.
    /// Unknown grants (null) allow every action, and reads are never gated here: a table the
    /// login cannot read is not in its catalog.
    /// </summary>
    public static bool Allows(this TableWriteGrants? grants, PolicyAction action) =>
        grants is not { } held || action switch
        {
            PolicyAction.Create => held.HasFlag(TableWriteGrants.Insert),
            PolicyAction.Update => held.HasFlag(TableWriteGrants.Update),
            PolicyAction.Delete => held.HasFlag(TableWriteGrants.Delete),
            _ => true,
        };
}

/// <summary>One table's <see cref="TableWriteGrants"/>, keyed by its schema and database name.</summary>
public sealed record DbTableGrant(string TableSchema, string TableName, TableWriteGrants Grants);

/// <summary>
/// Implemented by a schema reader that can tell which writes the connected login may make on
/// each table. <see cref="BifrostQL.Model.DbModelLoader"/> calls it once per schema read, on
/// the same open connection, after <see cref="ISchemaReader.ReadSchemaAsync"/>. A reader that
/// does not implement it, or a probe that fails, leaves every table's grants unknown, which
/// clients treat as "may write" (the database still decides).
/// </summary>
public interface ITableGrantReader
{
    /// <summary>
    /// Returns the login's grants for <paramref name="tables"/>. A table missing from the
    /// result has unknown grants.
    /// </summary>
    Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsAsync(DbConnection connection, IReadOnlyList<IDbTable> tables);
}
