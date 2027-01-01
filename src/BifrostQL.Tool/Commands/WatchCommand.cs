using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;

namespace BifrostQL.Tool.Commands;

/// <summary>
/// Watches for database schema changes and optionally reloads the server.
/// </summary>
public sealed class WatchCommand : ICommand
{
    public string Name => "watch";
    public string Description => "Watch for database schema changes and reload";

    public async Task<int> ExecuteAsync(ToolConfig config, OutputFormatter output)
    {
        // --connection-string wins; otherwise the config file supplies it. A config file that
        // exists is refused here when serve would refuse it.
        var resolved = await CommandConnection.ResolveAsync(config, output);
        if (resolved is null)
            return 1;
        var connectionString = resolved.Value.ConnectionString;

        var interval = 5000; // 5 seconds default
        if (config.CommandArgs.Length > 0 && int.TryParse(config.CommandArgs[0], out var customInterval))
        {
            interval = customInterval * 1000;
        }

        if (!output.IsJsonMode)
        {
            output.WriteHeader("BifrostQL Schema Watcher");
            output.WriteInfo($"  Checking for schema changes every {interval / 1000}s...");
            output.WriteInfo($"  Press Ctrl+C to stop.");
            output.WriteInfo("");
        }

        var cancellationToken = new CancellationTokenSource();
        Console.CancelKeyPress += (sender, e) =>
        {
            e.Cancel = true;
            cancellationToken.Cancel();
        };

        string? lastSchemaHash = null;
        var changeCount = 0;

        try
        {
            while (!cancellationToken.Token.IsCancellationRequested)
            {
                try
                {
                    var currentHash = await GetSchemaHashAsync(connectionString);
                    
                    if (lastSchemaHash == null)
                    {
                        lastSchemaHash = currentHash;
                        if (!output.IsJsonMode)
                        {
                            output.WriteInfo($"[{DateTime.Now:HH:mm:ss}] Initial schema loaded.");
                        }
                    }
                    else if (lastSchemaHash != currentHash)
                    {
                        changeCount++;
                        lastSchemaHash = currentHash;
                        
                        if (output.IsJsonMode)
                        {
                            output.WriteJson(new
                            {
                                timestamp = DateTime.UtcNow,
                                eventType = "schema_changed",
                                changeCount,
                            });
                        }
                        else
                        {
                            output.WriteWarning($"[{DateTime.Now:HH:mm:ss}] Schema change detected! ({changeCount} changes so far)");
                            output.WriteInfo("  The database schema has changed.");
                            output.WriteInfo("  Restart the BifrostQL server to pick up changes.");
                            output.WriteInfo("");
                        }
                    }
                }
                // A connection string that does not parse never will, so stop rather than
                // repeat it every poll. Its message names the rejected keyword, which can be
                // part of a password holding an unquoted ';', so it is never printed.
                catch (ArgumentException)
                {
                    if (output.IsJsonMode)
                        output.WriteJson(new { success = false, error = CliErrorText.MalformedConnectionString });
                    else
                        output.WriteError(CliErrorText.MalformedConnectionString);
                    return 1;
                }
                catch (Exception ex)
                {
                    if (output.IsJsonMode)
                    {
                        output.WriteJson(new
                        {
                            timestamp = DateTime.UtcNow,
                            eventType = "error",
                            error = ex.Message,
                        });
                    }
                    else
                    {
                        output.WriteError($"[{DateTime.Now:HH:mm:ss}] Error checking schema: {ex.Message}");
                    }
                }

                try
                {
                    await Task.Delay(interval, cancellationToken.Token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }

        if (!output.IsJsonMode)
        {
            output.WriteInfo("");
            output.WriteInfo($"Watcher stopped. Detected {changeCount} schema change(s).");
        }

        return 0;
    }

    /// <summary>
    /// A hash of the schema the server would read from this database, through the same provider
    /// and schema reader it serves with: tables and views, their columns, foreign keys, indexes.
    /// </summary>
    internal static async Task<string> GetSchemaHashAsync(string connectionString)
    {
        // Asked on every poll: a file removed while watching must not come back empty.
        if (SqliteDatabaseFile.IsMissing(connectionString))
            throw new FileNotFoundException(CliErrorText.MissingSqliteFile);
        var factory = DbConnFactoryResolver.Create(connectionString);
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        var schema = await factory.SchemaReader.ReadSchemaAsync(connection);

        // Readers do not all order what they return, so each part is sorted by its own text:
        // two reads of one schema must hash the same.
        var parts = new List<string>();
        parts.AddRange(schema.Tables.OfType<DbTable>().Select(t => JsonSerializer.Serialize(new { t.TableSchema, t.DbName, t.TableType })));
        parts.AddRange(schema.RawColumns.Select(c => JsonSerializer.Serialize(new
        {
            c.TableSchema,
            c.TableName,
            c.ColumnName,
            c.OrdinalPosition,
            c.DeclaredDataType,
            c.ParameterDataType,
            c.CharacterMaxLength,
            c.NumericPrecision,
            c.NumericScale,
            c.Collation,
            c.NativeEnumValues,
            c.IsNullable,
            c.IsIdentity,
            c.IsComputed,
            c.HasDefault,
            c.IsPrimaryKey,
            c.IsUnique,
        })));
        parts.AddRange(schema.ForeignKeys.Select(k => JsonSerializer.Serialize(k)));
        parts.AddRange(schema.Indexes.Select(i => JsonSerializer.Serialize(i)));
        parts.Sort(StringComparer.Ordinal);

        var combined = string.Join("\n", parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combined)));
    }
}
