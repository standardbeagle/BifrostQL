using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;

namespace BifrostQL.Core.Storage;

public abstract class FileFolderComputedColumnProviderBase : IComputedColumnProvider
{
    private readonly StorageProviderFactory _providerFactory;

    protected FileFolderComputedColumnProviderBase(StorageProviderFactory? providerFactory = null)
    {
        _providerFactory = providerFactory ?? new StorageProviderFactory();
    }

    public abstract string Name { get; }
    protected abstract string ProviderType { get; }

    public async ValueTask<object?> ComputeAsync(ComputedColumnContext context, CancellationToken cancellationToken = default)
    {
        var config = ResolveBucketConfig(context);
        config.ProviderType = ProviderType;

        var provider = _providerFactory.GetProvider(config);
        if (provider is not IStorageFolderProvider folderProvider)
            throw new InvalidOperationException($"Storage provider '{config.ProviderType}' does not support folder listing.");

        var folder = RenderFolderTemplate(context);
        var recursive = TryBool(context.Column.Options, "recursive");
        return await folderProvider.ListFolderAsync(config, folder, recursive, cancellationToken);
    }

    private StorageBucketConfig ResolveBucketConfig(ComputedColumnContext context)
    {
        var config = BucketFor(context.Table, context.Model, context.Column.Options);
        if (string.IsNullOrWhiteSpace(config.BucketName))
            throw new InvalidOperationException($"No storage bucket configured for file folder column '{context.Column.Name}'.");

        return config;
    }

    /// <summary>The bucket a folder column lists from; its name is empty when nothing names one.</summary>
    internal static StorageBucketConfig BucketFor(IDbTable table, IDbModel model, IReadOnlyDictionary<string, string>? options)
    {
        var config = options != null && options.TryGetValue("storage", out var storageRaw)
            ? StorageBucketConfig.FromMetadata(storageRaw)
            : null;

        config ??= StorageBucketConfig.FromMetadata(table.GetMetadataValue(MetadataKeys.Storage.Config));
        config ??= StorageBucketConfig.FromMetadata(model.GetMetadataValue(MetadataKeys.Storage.Config));
        config ??= new StorageBucketConfig();

        if (options != null)
        {
            if (options.TryGetValue("bucket", out var bucket))
                config.BucketName = bucket;
            if (options.TryGetValue("prefix", out var prefix))
                config.PathPrefix = prefix;
            if (options.TryGetValue("region", out var region))
                config.Region = region;
            if (options.TryGetValue("endpoint", out var endpoint))
                config.EndpointUrl = endpoint;
            if (options.TryGetValue("pathstyle", out var pathStyle))
                config.UsePathStyle = Utils.MetadataSwitch.ParseStrict(pathStyle, config.UsePathStyle, "pathstyle");
        }

        return config;
    }

    private static string RenderFolderTemplate(ComputedColumnContext context)
    {
        var template = FileFolderComputedColumnCollector.FolderTemplate(context.Column.Name, context.Column.Options);

        return FileFolderComputedColumnCollector.PlaceholderPattern.Replace(template, match =>
        {
            // Only a column of the table fills the template, by the name its dependency is loaded
            // under; a row also holds the caller's aliases.
            var column = FileFolderComputedColumnCollector.PlaceholderColumn(context.Table, match.Groups["name"].Value);
            return column is not null && context.Row.TryGetValue(column, out var value)
                ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
                : "";
        });
    }

    private static bool TryBool(IReadOnlyDictionary<string, string>? options, string key)
        => options != null
           && options.TryGetValue(key, out var raw)
           && Utils.MetadataSwitch.ParseStrict(raw, false, key);
}

public sealed class LocalFileFolderComputedColumnProvider : FileFolderComputedColumnProviderBase
{
    public LocalFileFolderComputedColumnProvider(StorageProviderFactory? providerFactory = null)
        : base(providerFactory)
    {
    }

    public override string Name => FileFolderComputedColumnCollector.LocalProviderName;
    protected override string ProviderType => "local";
}

public sealed class S3FileFolderComputedColumnProvider : FileFolderComputedColumnProviderBase
{
    public S3FileFolderComputedColumnProvider(StorageProviderFactory? providerFactory = null)
        : base(providerFactory)
    {
    }

    public override string Name => FileFolderComputedColumnCollector.S3ProviderName;
    protected override string ProviderType => "s3";
}
