namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>
    /// The host's own transfer routes, for a store that has no address of its own (the local
    /// provider). Registered by the HTTP server; a host without them refuses such a transfer.
    /// </summary>
    internal interface IDirectTransferRoutes
    {
        /// <summary>The address that takes the upload <paramref name="routeSecret"/> names.</summary>
        string UploadAddress(string routeSecret);

        /// <summary>An address that serves <paramref name="file"/> until <paramref name="expiresAt"/>, and nothing else.</summary>
        string DownloadAddress(SharedFile file, DateTimeOffset expiresAt);
    }

    /// <summary>
    /// One file a signed address serves: the object the row named when the address was made, and how
    /// it is shown. The caller's read of the row was checked then; the address is the permission.
    /// <paramref name="Caller"/> is who asked, when known: the route shares its slots out by it.
    /// </summary>
    internal sealed record SharedFile(
        string? Endpoint, string Table, string Column, string FileKey, string? Name, string? ContentType, bool Inline, UploadOwner? Caller = null);
}
