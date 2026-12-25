using System.Collections.Concurrent;
using System.Diagnostics;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>The SQL Npgsql ran against one database, from its tracing.</summary>
public sealed class NpgsqlStatements : IDisposable
{
    private readonly ConcurrentQueue<string> _sql = new();
    private readonly ActivityListener _listener;

    public NpgsqlStatements(string database)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.namespace") as string == database
                    && activity.GetTagItem("db.query.text") is string sql)
                    _sql.Enqueue(sql);
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public int Count(string verb, string table)
        => _sql.Count(s => s.StartsWith(verb, StringComparison.Ordinal)
                           && s.Split("WHERE", 2)[0].Split("VALUES", 2)[0].Contains(table, StringComparison.Ordinal));

    public void Dispose() => _listener.Dispose();
}
