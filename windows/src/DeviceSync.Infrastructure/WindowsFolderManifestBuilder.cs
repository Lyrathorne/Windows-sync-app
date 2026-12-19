using System.Security.Cryptography;
using DeviceSync.Application;
using DeviceSync.Protocol;

namespace DeviceSync.Infrastructure;

public sealed class WindowsFolderManifestBuilder : IFolderManifestBuilder
{
    public async Task<FolderManifestPayload> BuildAsync(string rootPath, string syncId, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(rootPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        FolderSyncPlanner.CheckPath(root);
        var entries = new List<FolderManifestEntryPayload>();
        long entryBytes = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FolderSyncPlanner.CheckPath(path);
            var name = Path.GetFileName(path);
            if (name.StartsWith(".devicesync-trash-", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith(".devicesync-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[12..^5], "D", out _)) continue;
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            FolderSyncPlanner.Normalize(relative);
            var info = new FileInfo(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, true);
            if (stream.Length > OutgoingFileTransferManager.MaxFileSizeBytes)
                throw new InvalidDataException("Folder contains a file larger than the 100 MiB transport limit.");
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            var entry = new FolderManifestEntryPayload
            {
                RelativePath = relative,
                SizeBytes = info.Length,
                LastModifiedUtc = info.LastWriteTimeUtc.ToString("O"),
                Sha256 = Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            };
            entryBytes += System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entry, ProtocolSerializer.Options).Length;
            if (entryBytes > 16 * 1024 * 1024)
                throw new InvalidDataException("Folder exceeds the 16 MiB manifest limit. Select a smaller subfolder.");
            entries.Add(entry);
        }
        return new FolderManifestPayload
        {
            SyncId = syncId,
            RootId = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root))).ToLowerInvariant(),
            GeneratedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            Entries = entries,
        };
    }
}
