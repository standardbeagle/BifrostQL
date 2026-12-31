namespace BifrostQL.Core.QueryModel;

/// <summary>
/// The SQL around and inside an INSERT that supplies a value for a column the database numbers
/// itself (<see cref="ISqlDialect.IdentityInsert"/>).
/// </summary>
public sealed class IdentityInsertSyntax
{
    /// <summary>The INSERT needs nothing.</summary>
    public static readonly IdentityInsertSyntax None = new();

    /// <summary>Statements run before the INSERT in the same command, each with its terminator.</summary>
    public string Before { get; init; } = "";

    /// <summary>A clause between the column list and <c>VALUES</c>, with its leading space.</summary>
    public string BeforeValues { get; init; } = "";

    /// <summary>
    /// Statements run last in the same command, each with its terminator, after the inserted
    /// row's identity and count are read.
    /// </summary>
    public string After { get; init; } = "";
}
