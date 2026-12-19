using System.Text.Json;
using DeviceSync.Application;

namespace DeviceSync.Infrastructure;

public sealed class JsonFolderSyncRootStore : IFolderSyncRootStore
{
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceSync", "folder-sync-root.json");

    public async Task<FolderRoot?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return null;
        await using var stream = File.OpenRead(_path);
        var root = await JsonSerializer.DeserializeAsync<FolderRoot>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (root?.Previous is not null && File.Exists(_path + ".journal"))
        {
            foreach (var line in File.ReadLines(_path + ".journal"))
            {
                try
                {
                    var row = JsonSerializer.Deserialize<string[]>(line);
                    if (row?.Length == 3 && row[0] == root.SyncId) root.Previous[row[1]] = row[2];
                }
                catch (JsonException) { /* A crash can leave an incomplete last record. */ }
            }
        }
        return root;
    }

    public void RecordCommit(string syncId, string relative, string digest) =>
        File.AppendAllText(_path + ".journal", JsonSerializer.Serialize(new[] { syncId, relative, digest }) + Environment.NewLine);

    public async Task SaveAsync(FolderRoot root, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            await JsonSerializer.SerializeAsync(stream, root, cancellationToken: cancellationToken).ConfigureAwait(false);
        File.Move(temporary, _path, true);
        File.Delete(_path + ".journal");
    }
}
