using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>
    /// The model's upload store (<see cref="MetadataKeys.FileStorage.UploadStore"/>) and which columns
    /// use it. The runtime and <see cref="ModelConfigValidator"/> both read it here.
    /// </summary>
    internal static class UploadStoreConfig
    {
        /// <summary>
        /// The configured store, searched among the hidden tables (the only place a valid store
        /// lives) and the exposed ones, so the validator can name that mistake. Null when the key
        /// is absent or names no table.
        /// </summary>
        public static IDbTable? FindStore(IDbModel model)
        {
            var name = model.GetMetadataValue(MetadataKeys.FileStorage.UploadStore);
            if (string.IsNullOrWhiteSpace(name))
                return null;
            return ModelTableReference.Find(model.HiddenTables, name) ?? ModelTableReference.Find(model.Tables, name);
        }

        /// <summary>Whether <paramref name="column"/> takes its bytes only by upload token (<c>upload:direct</c>).</summary>
        public static bool IsDirect(ColumnDto column)
            => FileColumnConfig.FromMetadata(column.GetMetadataValue(MetadataKeys.FileStorage.File)) is { DirectUpload: true };
    }
}
