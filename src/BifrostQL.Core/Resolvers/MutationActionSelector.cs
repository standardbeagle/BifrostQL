namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The mutation verb a request selects. <see cref="Sync"/> exists only on the
    /// single-row mutation field; the batch field carries no sync action.
    /// </summary>
    internal enum MutationAction
    {
        None,
        Sync,
        Insert,
        Update,
        Delete,
        Upsert,
        /// <summary>Filtered set-update (<c>updateWhere:</c>); single-row field only, opt-in per table.</summary>
        UpdateWhere,
        /// <summary>Collection-diff save (<c>delta:</c>); flattens onto the batch pipeline.</summary>
        Delta,
        /// <summary>Explicit-ops graph save (<c>save:</c>); TreeSync executor, nothing inferred.</summary>
        Save,
        /// <summary>Insert whose file columns carry file contents (<c>insertWithFiles:</c>); single-row field only.</summary>
        InsertWithFiles,
    }

    /// <summary>
    /// Single source of truth for mutation-verb dispatch, consulted by both the
    /// single-row resolver (which verb argument is present on the GraphQL field) and
    /// the batch resolver (which verb key carries a data dictionary on a batch action).
    /// Keeping the verb order and names here stops the two dispatch chains from drifting.
    /// </summary>
    internal static class MutationActionSelector
    {
        /// <summary>The argument of an insert whose file columns carry file contents (<see cref="FileInsert"/>).</summary>
        public const string InsertWithFilesArgument = "insertWithFiles";

        /// <summary>
        /// Returns the mutation verb present on a single-row mutation field, checked in
        /// the same order the resolver historically used (sync → insert → update →
        /// delete → upsert), or <see cref="MutationAction.None"/> when no verb argument
        /// is present.
        /// </summary>
        public static MutationAction FromContext(IBifrostFieldContext context)
        {
            if (context.HasArgument("sync")) return MutationAction.Sync;
            if (context.HasArgument("save")) return MutationAction.Save;
            if (context.HasArgument("insert")) return MutationAction.Insert;
            if (context.HasArgument("update")) return MutationAction.Update;
            if (context.HasArgument("delete")) return MutationAction.Delete;
            if (context.HasArgument("upsert")) return MutationAction.Upsert;
            if (context.HasArgument("updateWhere")) return MutationAction.UpdateWhere;
            if (context.HasArgument("delta")) return MutationAction.Delta;
            if (context.HasArgument(InsertWithFilesArgument)) return MutationAction.InsertWithFiles;
            return MutationAction.None;
        }

        /// <summary>
        /// A batch action named none of insert, update, delete and upsert, or more than one.
        /// The whole batch is refused before any action runs.
        /// </summary>
        public const string InvalidBatchActionCode = "INVALID_BATCH_ACTION";

        private static readonly string[] BatchVerbs = { "insert", "update", "delete", "upsert" };

        /// <summary>
        /// Resolves a batch action that must carry exactly one verb. An action with none, or
        /// with two (whose second verb would otherwise be silently ignored), is refused with
        /// <see cref="InvalidBatchActionCode"/> before anything in the batch runs.
        /// </summary>
        public static (MutationAction Which, Dictionary<string, object?> Data) FromBatchAction(
            Dictionary<string, object?> action, int index)
        {
            var present = BatchVerbs.Count(v => action.TryGetValue(v, out var value) && value is Dictionary<string, object?>);
            if (present != 1 || !TryFromAction(action, out var which, out var data))
                throw new BifrostExecutionError(
                    $"Batch action {index} must contain exactly one of insert, update, delete or upsert, but contains {present}.")
                {
                    ErrorCode = InvalidBatchActionCode,
                    ActionIndex = index,
                };
            return (which, data);
        }

        /// <summary>
        /// Resolves a single batch action to its verb and the data dictionary it
        /// carries, checked in the resolver's historical order (insert → update →
        /// delete → upsert). Returns false (with <see cref="MutationAction.None"/>) when
        /// the action carries no recognized verb keyed to a dictionary.
        /// </summary>
        public static bool TryFromAction(
            Dictionary<string, object?> action,
            out MutationAction which,
            out Dictionary<string, object?> data)
        {
            if (action.TryGetValue("insert", out var insertObj) && insertObj is Dictionary<string, object?> insertData)
            {
                which = MutationAction.Insert;
                data = insertData;
                return true;
            }
            if (action.TryGetValue("update", out var updateObj) && updateObj is Dictionary<string, object?> updateData)
            {
                which = MutationAction.Update;
                data = updateData;
                return true;
            }
            if (action.TryGetValue("delete", out var deleteObj) && deleteObj is Dictionary<string, object?> deleteData)
            {
                which = MutationAction.Delete;
                data = deleteData;
                return true;
            }
            if (action.TryGetValue("upsert", out var upsertObj) && upsertObj is Dictionary<string, object?> upsertData)
            {
                which = MutationAction.Upsert;
                data = upsertData;
                return true;
            }
            which = MutationAction.None;
            data = new Dictionary<string, object?>();
            return false;
        }
    }
}
