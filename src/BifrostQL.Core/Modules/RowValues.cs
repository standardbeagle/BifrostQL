using System.Collections;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Whether cells hold the same value, arrays element by element. A type with no value equality
/// counts as different, which costs a per-row run and never a wrong answer.
/// </summary>
internal sealed class RowValues : IEqualityComparer<object?[]>
{
    public static readonly RowValues Comparer = new();

    public static bool Same(object? left, object? right)
        => StructuralComparisons.StructuralEqualityComparer.Equals(left, right);

    public bool Equals(object?[]? x, object?[]? y) => Same(x, y);

    // Every value counts: the structural hash of an array reads only its last items.
    public int GetHashCode(object?[] values)
    {
        var hash = new HashCode();
        foreach (var value in values)
            hash.Add(value is null ? 0 : StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
        return hash.ToHashCode();
    }
}
