using static BifrostQL.Integration.Test.Scenarios.TypeMuseum.KnownBug;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

// The BifrostQL bugs each engine's museum exposes and this scenario does not fix. Each is
// asserted, unexcluded, by the KnownBug theory (skipped as "BUG: ..." unless TYPEMUSEUM_RUN_BUGS=1);
// the main facts leave its cells out so they keep guarding everything else.

public sealed partial class SqlServerMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs => [];
}

public sealed partial class PostgresMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs => [];
}

public sealed partial class MySqlMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs => [];
}

public sealed partial class SqliteMuseum
{
    public override IReadOnlyList<KnownBug> KnownBugs => [];
}
