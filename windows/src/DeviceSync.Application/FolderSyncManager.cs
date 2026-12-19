using DeviceSync.Protocol;
using System.Text.Json;

namespace DeviceSync.Application;

public interface IFolderManifestBuilder
{
    Task<FolderManifestPayload> BuildAsync(string rootPath, string syncId, CancellationToken cancellationToken = default);
}

public sealed record FolderRoot(string RootPath, string? ReceiverDeviceId,
    string? PeerRoot = null, Dictionary<string, string>? Previous = null, string? SyncId = null);

public interface IFolderSyncRootStore
{
    Task<FolderRoot?> LoadAsync(CancellationToken cancellationToken = default);
    void RecordCommit(string syncId, string relative, string digest);
    Task SaveAsync(FolderRoot root, CancellationToken cancellationToken = default);
}

public static class FolderConflictResolutions
{
    public const string KeepWindows = "keep_windows";
    public const string KeepAndroid = "keep_android";
    public const string KeepBoth = "keep_both";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([KeepWindows, KeepAndroid, KeepBoth], StringComparer.Ordinal);
}

public static class FolderSyncPlanner
{
    public static FolderPlanPayload Build(FolderManifestPayload local, FolderManifestPayload remote)
    {
        if (local.SyncId != remote.SyncId) throw new InvalidDataException("Folder manifests belong to different sync sessions.");
        var localEntries = local.Entries.ToDictionary(entry => Normalize(entry.RelativePath), StringComparer.Ordinal);
        var remoteEntries = remote.Entries.ToDictionary(entry => Normalize(entry.RelativePath), StringComparer.Ordinal);
        var paths = localEntries.Keys.Concat(remoteEntries.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException("Paths differ only by case and collide on Windows.");
        var operations = new List<FolderPlanOperationPayload>();
        foreach (var path in paths)
        {
            var hasLocal = localEntries.TryGetValue(path, out var localEntry);
            var hasRemote = remoteEntries.TryGetValue(path, out var remoteEntry);
            var baseline = local.PreviousPeerRoot == remote.RootId && remote.PreviousPeerRoot == local.RootId
                ? local.Previous?.GetValueOrDefault(path) : null;
            if (baseline is not null && baseline == remote.Previous?.GetValueOrDefault(path))
            {
                if (!hasLocal || !hasRemote)
                {
                    operations.Add(new() { RelativePath = path, Action = "conflict",
                        Reason = hasLocal ? "deleted_responder" : "deleted_initiator" });
                    continue;
                }
                if (localEntry!.Sha256 != remoteEntry!.Sha256 && (localEntry.Sha256 == baseline || remoteEntry.Sha256 == baseline))
                {
                    operations.Add(new() { RelativePath = path, Action = localEntry.Sha256 == baseline ? "download" : "upload",
                        Reason = "one_modified" });
                    continue;
                }
            }
            if (hasLocal && !hasRemote) operations.Add(new() { RelativePath = path, Action = "upload" });
            else if (!hasLocal && hasRemote) operations.Add(new() { RelativePath = path, Action = "download" });
            else if (localEntry!.Sha256 != remoteEntry!.Sha256)
                operations.Add(new() { RelativePath = path, Action = "conflict", Reason = "both_modified" });
        }
        return new FolderPlanPayload { SyncId = local.SyncId, Operations = operations };
    }

    public static void CheckPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked paths are excluded from folder sync.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static string Normalize(string relativePath)
    {
        var value = relativePath.Replace('\\', '/');
        var segments = value.Split('/');
        if (Path.IsPathRooted(relativePath) || segments.Any(segment => segment is "" or "." or ".." ||
            segment.Contains(':') || segment.Contains('\0')))
            throw new InvalidDataException("Folder manifest contains an unsafe relative path.");
        return string.Join('/', segments);
    }
}

public sealed class FolderSyncManager : IFolderFileTransferAuthorizer
{
    private readonly IFolderManifestBuilder _builder;
    private readonly IFeatureMessageTransport _transport;
    private readonly IFolderSyncRootStore _rootStore;
    private readonly OutgoingTransferQueue _outgoing;
    private const int PageBytes = 512 * 1024;
    private sealed record Page(string PageId, int Index, int Count, string Data);
    private readonly Dictionary<string, MemoryStream> _pages = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private FolderManifestPayload? _pendingRemote;
    private FolderRoot? _root;

    public FolderSyncManager(IFolderManifestBuilder builder, IFeatureMessageTransport transport,
        IFolderSyncRootStore rootStore, OutgoingTransferQueue outgoing)
    {
        _builder = builder;
        _transport = transport;
        _rootStore = rootStore;
        _outgoing = outgoing;
        _transport.MessageReceived += OnMessageReceived;
        _transport.ConnectionChanged += (_, _) =>
        {
            lock (_gate)
            {
                _sessions.Clear();
                _pages.Clear();
                _pendingRemote = null;
            }
        };
    }

    public event Action<FolderPlanPayload>? PlanCreated;
    public event Action<string>? RootSelectionRequired;
    public event Action<string>? StatusChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
        => _root = await _rootStore.LoadAsync(cancellationToken).ConfigureAwait(false);

    public async Task<string> StartAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        var receiver = RequireReceiver();
        var selected = Path.GetFullPath(rootPath);
        var root = _root is { } saved && saved.ReceiverDeviceId == receiver && saved.RootPath == selected
            ? saved : new FolderRoot(selected, receiver);
        FolderSyncPlanner.CheckPath(root.RootPath);
        await _rootStore.SaveAsync(root, cancellationToken).ConfigureAwait(false);
        _root = root;
        FolderManifestPayload? pending;
        lock (_gate) { pending = _pendingRemote; _pendingRemote = null; }
        if (pending is not null)
        {
            await RespondToManifestAsync(pending, receiver, cancellationToken).ConfigureAwait(false);
            return pending.SyncId;
        }

        var syncId = Guid.NewGuid().ToString();
        var manifest = await _builder.BuildAsync(root.RootPath, syncId, cancellationToken).ConfigureAwait(false);
        manifest = WithHistory(manifest, root);
        RegisterSession(new Session(syncId, root.RootPath, true, receiver) { LocalManifest = manifest });
        await SendAsync(receiver, ProtocolMessageTypes.FolderManifest, manifest, cancellationToken).ConfigureAwait(false);
        StatusChanged?.Invoke("Manifest sent. Waiting for the Android folder manifest.");
        return syncId;
    }

    public bool IsInitiator(string id) { lock (_gate) return GetSession(id).InitiatedLocally; }

    public async Task ApproveAsync(string syncId, IReadOnlyDictionary<string, string> conflictResolutions,
        CancellationToken cancellationToken = default)
    {
        Session session;
        lock (_gate) session = GetSession(syncId);
        if (session.Plan is null) throw new InvalidOperationException("The folder plan has not arrived.");
        var conflicts = session.Plan.Operations.Where(operation => operation.Action == "conflict")
            .Select(operation => FolderSyncPlanner.Normalize(operation.RelativePath)).Order(StringComparer.Ordinal).ToArray();
        if (conflicts.Any(path => !conflictResolutions.TryGetValue(path, out var value) || !FolderConflictResolutions.All.Contains(value)) ||
            conflictResolutions.Keys.Select(FolderSyncPlanner.Normalize).Except(conflicts, StringComparer.Ordinal).Any())
            throw new InvalidDataException("Every conflict must have exactly one valid resolution.");
        var approval = new FolderPlanApprovedPayload
        {
            SyncId = syncId,
            ConflictResolutions = conflicts.Select(path => new FolderConflictResolutionPayload
            {
                RelativePath = path,
                Resolution = conflictResolutions[path],
            }).ToArray(),
        };
        lock (_gate) session.LocalApproval = approval;
        await SendAsync(session.Receiver, ProtocolMessageTypes.FolderPlanApproved, approval, cancellationToken).ConfigureAwait(false);
        StatusChanged?.Invoke("Local plan approved. Waiting for Android approval.");
        await TryExecuteAsync(session, cancellationToken).ConfigureAwait(false);
    }

    public void Committed(IncomingFileTransfer transfer)
    {
        if (transfer.FolderSyncId is null || transfer.RelativePath is null) return;
        lock (_gate)
        {
            if (!transfer.ConflictCopy && _root?.SyncId == transfer.FolderSyncId && _root.ReceiverDeviceId == transfer.SenderDeviceId &&
                _root.Previous is { } history)
            {
                var relative = transfer.RelativePath.Replace('\\', '/');
                history[relative] = transfer.ExpectedSha256;
                try { _rootStore.RecordCommit(transfer.FolderSyncId, relative, transfer.ExpectedSha256); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusChanged?.Invoke("File saved. Folder history could not be updated.");
                }
            }
            if (_sessions.TryGetValue(transfer.FolderSyncId, out var session) &&
                session.Receiver == transfer.SenderDeviceId &&
                session.ExpectedIncoming.TryGetValue(transfer.RelativePath.Replace('\\', '/'), out var expected))
                expected.Consumed = true;
        }
    }

    public IncomingFileTransferDecision? Authorize(FileOfferPayload offer)
    {
        if (offer.FolderSyncId is null && offer.RelativePath is null) return null;
        if (offer.FolderSyncId is null || offer.RelativePath is null)
            return new IncomingFileTransferDecision(false, RejectionCode: "invalid_folder_metadata");
        var relative = FolderSyncPlanner.Normalize(offer.RelativePath);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(offer.FolderSyncId, out var session) || !session.ExecutionStarted ||
                !session.ExpectedIncoming.TryGetValue(relative, out var expected) || expected.Consumed ||
                expected.Sha256 != offer.Sha256 || expected.SizeBytes != offer.SizeBytes || expected.ConflictCopy != offer.ConflictCopy)
                return new IncomingFileTransferDecision(false, RejectionCode: "folder_transfer_not_authorized");
            if (session.Receiver != _transport.RemoteDeviceId)
                return new IncomingFileTransferDecision(false, RejectionCode: "folder_transfer_not_authorized");
            SafeCombine(session.RootPath, relative);
            var directoryPart = Path.GetDirectoryName(relative.Replace('/', Path.DirectorySeparatorChar));
            var destinationDirectory = directoryPart is null ? session.RootPath : Path.Combine(session.RootPath, directoryPart);
            var fileName = Path.GetFileName(relative);
            if (offer.ConflictCopy) fileName = AddOriginSuffix(fileName, "Android");
            return new IncomingFileTransferDecision(true, destinationDirectory, DestinationFileName: fileName,
                ReplaceExisting: expected.ReplaceExisting && !offer.ConflictCopy, OriginalHash: expected.OriginalHash);
        }
    }

    private async void OnMessageReceived(object? sender, FeatureMessageEventArgs args)
    {
        try
        {
            if (!args.Type.StartsWith("folder.", StringComparison.Ordinal)) return;
            var payload = args.Payload;
            if (payload.TryGetProperty("pageId", out _))
            {
                if (!_transport.Capabilities.Contains(SupportedCapabilities.FolderPages)) return;
                var page = ProtocolSerializer.DecodePayload<Page>(payload);
                if (page.Count is < 2 or > 32 || page.Index < 0 || page.Index >= page.Count || !Guid.TryParse(page.PageId, out _))
                    throw new InvalidDataException("Invalid folder page.");
                var bytes = Convert.FromBase64String(page.Data);
                if (bytes.Length is < 1 or > PageBytes || (page.Index + 1 < page.Count && bytes.Length != PageBytes))
                    throw new InvalidDataException("Invalid folder page size.");
                lock (_gate)
                {
                    var key = $"{args.Type}:{page.PageId}:{page.Count}";
                    if (page.Index == 0)
                    {
                        if (_pages.Count >= 2) throw new InvalidDataException("Too many pending folder messages.");
                        _pages.Add(key, new MemoryStream());
                    }
                    if (!_pages.TryGetValue(key, out var stream) || stream.Length != page.Index * PageBytes)
                        throw new InvalidDataException("Unexpected folder page.");
                    stream.Write(bytes);
                    if (page.Index + 1 < page.Count) return;
                    _pages.Remove(key);
                    stream.Position = 0;
                    payload = JsonSerializer.Deserialize<JsonElement>(stream);
                }
            }
            switch (args.Type)
            {
                case ProtocolMessageTypes.FolderCancel:
                case ProtocolMessageTypes.FolderError:
                    if (args.Payload.TryGetProperty("syncId", out var id) && id.GetString() is { } syncId)
                        lock (_gate) _sessions.Remove(syncId);
                    break;
                case ProtocolMessageTypes.FolderManifest:
                    await HandleManifestAsync(ProtocolSerializer.DecodePayload<FolderManifestPayload>(payload)).ConfigureAwait(false);
                    break;
                case ProtocolMessageTypes.FolderPlan:
                    HandlePlan(ProtocolSerializer.DecodePayload<FolderPlanPayload>(payload));
                    break;
                case ProtocolMessageTypes.FolderPlanApproved:
                    await HandleApprovalAsync(ProtocolSerializer.DecodePayload<FolderPlanApprovedPayload>(payload)).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception error) { StatusChanged?.Invoke($"Folder sync failed: {error.Message}"); }
    }

    private async Task HandleManifestAsync(FolderManifestPayload remote)
    {
        Session? session;
        lock (_gate) _sessions.TryGetValue(remote.SyncId, out session);
        if (session is null)
        {
            if (_root?.ReceiverDeviceId != RequireReceiver())
            {
                lock (_gate) _pendingRemote = remote;
                RootSelectionRequired?.Invoke(remote.SyncId);
                StatusChanged?.Invoke("Android requested folder sync. Select the matching Windows folder.");
                return;
            }
            await RespondToManifestAsync(remote, RequireReceiver(), CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (!session.InitiatedLocally || session.RemoteManifest is not null) return;
        session.RemoteManifest = remote;
        session.Plan = FolderSyncPlanner.Build(session.LocalManifest!, remote);
        PlanCreated?.Invoke(session.Plan);
        await SendAsync(session.Receiver, ProtocolMessageTypes.FolderPlan, session.Plan, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RespondToManifestAsync(FolderManifestPayload remote, string receiver, CancellationToken cancellationToken)
    {
        var selection = _root;
        if (selection is null || selection.ReceiverDeviceId != receiver)
            throw new InvalidOperationException("Select a Windows sync folder for this phone first.");
        var root = selection.RootPath;
        var local = await _builder.BuildAsync(root, remote.SyncId, cancellationToken).ConfigureAwait(false);
        local = WithHistory(local, selection);
        RegisterSession(new Session(remote.SyncId, root, false, receiver) { LocalManifest = local, RemoteManifest = remote });
        await SendAsync(receiver, ProtocolMessageTypes.FolderManifest, local, cancellationToken).ConfigureAwait(false);
        StatusChanged?.Invoke("Windows manifest sent. Waiting for the folder plan.");
    }

    private void HandlePlan(FolderPlanPayload plan)
    {
        lock (_gate)
        {
            var session = GetSession(plan.SyncId);
            if (session.InitiatedLocally) throw new InvalidDataException("Only the initiating device may create a folder plan.");
            foreach (var operation in plan.Operations) FolderSyncPlanner.Normalize(operation.RelativePath);
            var expected = FolderSyncPlanner.Build(session.RemoteManifest!, session.LocalManifest!);
            if (!expected.Operations.SequenceEqual(plan.Operations))
                throw new InvalidDataException("The received folder plan does not match the two manifests.");
            session.Plan = plan;
        }
        PlanCreated?.Invoke(plan);
    }

    private async Task HandleApprovalAsync(FolderPlanApprovedPayload approval)
    {
        Session session;
        lock (_gate)
        {
            session = GetSession(approval.SyncId);
            session.RemoteApproval = NormalizeApproval(approval);
        }
        StatusChanged?.Invoke("Android approved the folder plan.");
        await TryExecuteAsync(session, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task TryExecuteAsync(Session session, CancellationToken cancellationToken)
    {
        FolderPlanPayload plan;
        FolderPlanApprovedPayload approval;
        lock (_gate)
        {
            if (session.ExecutionStarted || session.Plan is null || session.LocalApproval is null || session.RemoteApproval is null) return;
            var local = NormalizeApproval(session.LocalApproval);
            var remote = NormalizeApproval(session.RemoteApproval);
            if (!ApprovalsEqual(local, remote)) throw new InvalidDataException("Windows and Android selected different conflict resolutions.");
            plan = session.Plan;
            approval = local;
            RegisterIncoming(session, plan, approval);
            session.ExecutionStarted = true;
        }

        try
        {
            var files = new List<(string Path, FolderTransferMetadata Metadata, string Hash)>();
            var hashes = session.LocalManifest!.Entries.ToDictionary(entry => FolderSyncPlanner.Normalize(entry.RelativePath),
                entry => entry.Sha256, StringComparer.Ordinal);
            var resolutions = approval.ConflictResolutions.ToDictionary(item => item.RelativePath, item => item.Resolution, StringComparer.Ordinal);
            foreach (var operation in plan.Operations)
            {
                var relative = FolderSyncPlanner.Normalize(operation.RelativePath);
                if (operation.Reason is "deleted_initiator" or "deleted_responder")
                {
                    if (!hashes.TryGetValue(relative, out var original)) continue;
                    var source = SafeCombine(session.RootPath, relative);
                    if (resolutions[relative] == FolderConflictResolutions.KeepAndroid)
                    {
                        await ArchiveAsync(source, original, cancellationToken).ConfigureAwait(false);
                        hashes.Remove(relative);
                    }
                    else files.Add((source, new FolderTransferMetadata(session.SyncId, relative), original));
                    continue;
                }
                var send = operation.Action switch
                {
                    "upload" => session.InitiatedLocally,
                    "download" => !session.InitiatedLocally,
                    "conflict" => resolutions[relative] is FolderConflictResolutions.KeepWindows or FolderConflictResolutions.KeepBoth,
                    _ => throw new InvalidDataException($"Unknown folder action: {operation.Action}"),
                };
                if (!send) continue;
                var path = SafeCombine(session.RootPath, relative);
                var conflictCopy = operation.Action == "conflict" && resolutions[relative] == FolderConflictResolutions.KeepBoth;
                files.Add((path, new FolderTransferMetadata(session.SyncId, relative, conflictCopy), hashes[relative]));
            }
            if (_transport.Capabilities.Contains(SupportedCapabilities.FolderHistory))
            {
                var snapshot = new FolderRoot(session.RootPath, session.Receiver, session.RemoteManifest!.RootId, hashes, session.SyncId);
                await _rootStore.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
                _root = snapshot;
            }
            await _outgoing.EnqueueFolderAsync(session.Receiver, files, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate) session.ExecutionStarted = false;
            throw;
        }
        StatusChanged?.Invoke("Both devices approved. Folder files were queued for verified transfer.");
    }

    private static async Task ArchiveAsync(string path, string expected, CancellationToken token)
    {
        if (!File.Exists(path)) return;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var digest = await System.Security.Cryptography.SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        if (SecurityEncoding.Base64UrlEncode(digest) != expected) throw new IOException("File changed after approval.");
        File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, $".devicesync-trash-{Guid.NewGuid():N}-{Path.GetFileName(path)}"));
    }

    private static void RegisterIncoming(Session session, FolderPlanPayload plan, FolderPlanApprovedPayload approval)
    {
        var resolutions = approval.ConflictResolutions.ToDictionary(item => item.RelativePath, item => item.Resolution, StringComparer.Ordinal);
        var originals = session.LocalManifest!.Entries.ToDictionary(entry => FolderSyncPlanner.Normalize(entry.RelativePath), StringComparer.Ordinal);
        var entries = session.RemoteManifest!.Entries.ToDictionary(entry => FolderSyncPlanner.Normalize(entry.RelativePath), StringComparer.Ordinal);
        foreach (var operation in plan.Operations)
        {
            var relative = FolderSyncPlanner.Normalize(operation.RelativePath);
            if (operation.Reason is "deleted_initiator" or "deleted_responder")
            {
                if (entries.TryGetValue(relative, out var source) && resolutions[relative] != FolderConflictResolutions.KeepWindows)
                    session.ExpectedIncoming.TryAdd(relative, new ExpectedIncoming(source.Sha256, source.SizeBytes, false, false));
                continue;
            }
            var receive = operation.Action switch
            {
                "upload" => !session.InitiatedLocally,
                "download" => session.InitiatedLocally,
                "conflict" => resolutions[relative] is FolderConflictResolutions.KeepAndroid or FolderConflictResolutions.KeepBoth,
                _ => false,
            };
            if (!receive) continue;
            var remote = entries[relative];
            var copy = operation.Action == "conflict" && resolutions[relative] == FolderConflictResolutions.KeepBoth;
            session.ExpectedIncoming.TryAdd(relative, new ExpectedIncoming(remote.Sha256, remote.SizeBytes, copy,
                ReplaceExisting: operation.Reason == "one_modified" || (operation.Action == "conflict" && !copy),
                OriginalHash: originals.GetValueOrDefault(relative)?.Sha256));
        }
    }

    private static FolderPlanApprovedPayload NormalizeApproval(FolderPlanApprovedPayload value) => new()
    {
        SyncId = value.SyncId,
        ConflictResolutions = value.ConflictResolutions.Select(item => new FolderConflictResolutionPayload
        {
            RelativePath = FolderSyncPlanner.Normalize(item.RelativePath),
            Resolution = FolderConflictResolutions.All.Contains(item.Resolution)
                ? item.Resolution : throw new InvalidDataException("Unknown folder conflict resolution."),
        }).OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray(),
    };

    private static bool ApprovalsEqual(FolderPlanApprovedPayload left, FolderPlanApprovedPayload right)
        => left.SyncId == right.SyncId && left.ConflictResolutions.SequenceEqual(right.ConflictResolutions);

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Folder path escaped the selected root.");
        FolderSyncPlanner.CheckPath(full);
        return full;
    }

    private static string AddOriginSuffix(string fileName, string origin)
        => $"{Path.GetFileNameWithoutExtension(fileName)} (from {origin}){Path.GetExtension(fileName)}";

    private FolderManifestPayload WithHistory(FolderManifestPayload manifest, FolderRoot root)
        => _transport.Capabilities.Contains(SupportedCapabilities.FolderHistory)
            ? manifest with { PreviousPeerRoot = root.PeerRoot, Previous = root.Previous?.ToDictionary() } : manifest;

    private void RegisterSession(Session session)
    {
        lock (_gate)
        {
            if (session.Receiver != RequireReceiver()) throw new IOException("Phone disconnected.");
            foreach (var old in _sessions.Values.Where(value => value.ExecutionStarted &&
                value.ExpectedIncoming.Values.All(file => file.Consumed)).ToArray())
                _sessions.Remove(old.SyncId);
            if (_sessions.Count >= 16 || !_sessions.TryAdd(session.SyncId, session))
                throw new InvalidOperationException("Too many pending folder plans or duplicate sync ID.");
        }
    }

    private Session GetSession(string syncId) => _sessions.TryGetValue(syncId, out var value)
        ? value : throw new InvalidDataException("Unknown folder sync session.");

    private async Task SendAsync<T>(string receiver, string type, T payload, CancellationToken cancellationToken)
    {
        var json = ProtocolSerializer.PayloadToJson(payload);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json.GetRawText());
        if (bytes.Length <= ProtocolConstants.MaxJsonPayloadSize)
        {
            await _transport.SendToAsync(receiver, type, json, cancellationToken).ConfigureAwait(false);
            return;
        }
        var count = (bytes.Length + PageBytes - 1) / PageBytes;
        if (count > 32 || !_transport.Capabilities.Contains(SupportedCapabilities.FolderPages))
            throw new InvalidDataException("Folder exceeds the negotiated limit. Select a smaller subfolder.");
        var id = Guid.NewGuid().ToString();
        for (var index = 0; index < count; index++)
        {
            var offset = index * PageBytes;
            var page = new Page(id, index, count, Convert.ToBase64String(bytes, offset, Math.Min(PageBytes, bytes.Length - offset)));
            await _transport.SendToAsync(receiver, type, ProtocolSerializer.PayloadToJson(page), cancellationToken).ConfigureAwait(false);
        }
    }

    private string RequireReceiver() => _transport.RemoteDeviceId ?? throw new IOException("Phone disconnected.");

    private sealed class Session(string syncId, string rootPath, bool initiatedLocally, string receiver)
    {
        public string Receiver { get; } = receiver;
        public string SyncId { get; } = syncId;
        public string RootPath { get; } = rootPath;
        public bool InitiatedLocally { get; } = initiatedLocally;
        public FolderManifestPayload? LocalManifest { get; set; }
        public FolderManifestPayload? RemoteManifest { get; set; }
        public FolderPlanPayload? Plan { get; set; }
        public FolderPlanApprovedPayload? LocalApproval { get; set; }
        public FolderPlanApprovedPayload? RemoteApproval { get; set; }
        public bool ExecutionStarted { get; set; }
        public Dictionary<string, ExpectedIncoming> ExpectedIncoming { get; } = new(StringComparer.Ordinal);
    }

    private sealed record ExpectedIncoming(string Sha256, long SizeBytes, bool ConflictCopy, bool ReplaceExisting, string? OriginalHash = null)
    {
        public bool Consumed { get; set; }
    }
}
