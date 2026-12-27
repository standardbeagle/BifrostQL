using BifrostQL.Core.Model;

namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>
    /// The model's upload store (<see cref="MetadataKeys.FileStorage.UploadStore"/>). The runtime and <see cref="ModelConfigValidator"/> both read it here.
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
    }
}
