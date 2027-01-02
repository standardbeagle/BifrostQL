using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Tool.Commands;

/// <summary>
/// Clears from the undo store the values of rows that the change history records as erased or
/// cleared
/// (<see cref="DeferredErasedRows.ClearRecordedErasuresAsync"/>). The model is the one serve builds:
/// the config file's rules name the history tables.
/// </summary>
public sealed class UndoScrubCommand : ICommand
{
    public string Name => "undo-scrub";
    public string Description => "Clear the values of erased and cleared rows from the undo store";

    public async Task<int> ExecuteAsync(ToolConfig config, OutputFormatter output)
    {
        // It takes no arguments, and what it clears cannot be brought back, so a mistyped option stops it.
        if (config.CommandArgs.Length > 0)
            return Fail(output, $"'{config.CommandArgs[0]}' is not an option of {Name}.");

        var resolved = await CommandConnection.ResolveAsync(config, output);
        if (resolved is null)
            return 1;

        try
        {
            var built = await ServeModel.BuildOrRefuseAsync(resolved.Value, output);
            if (built is null)
                return 1;
            var model = built.Value.Model;
            if (!model.Tables.Concat(model.HiddenTables).Any(table => DeferredConfig.FromTable(table).IsDeferrable))
                return Fail(output, "No table is marked 'deferrable'. Use --config with the file that holds the server's metadata rules.");

            var cleared = await DeferredErasedRows.ClearRecordedErasuresAsync(
                model, DbConnFactoryResolver.Create(resolved.Value.ConnectionString));
            if (output.IsJsonMode)
                output.WriteJson(new { success = true, cleared });
            else
                output.WriteSuccess($"Cleared {cleared} stored change(s) of erased or cleared rows.");
            return 0;
        }
        catch (Exception ex) when (ex is DbException or BifrostExecutionError)
        {
            return Fail(output, $"{ex.Message} What was cleared stays cleared; {Name} can be run again.");
        }
    }

    private static int Fail(OutputFormatter output, string error)
    {
        if (output.IsJsonMode)
            output.WriteJson(new { success = false, error });
        else
            output.WriteError(error);
        return 1;
    }
}
