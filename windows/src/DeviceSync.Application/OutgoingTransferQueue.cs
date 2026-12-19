namespace DeviceSync.Application;

public enum OutgoingTransferQueueState { Queued, Sending, WaitingForRetry, Completed, Failed, Cancelled }

public sealed record OutgoingTransferQueueItem(
    string TransferId,
    string FilePath,
    string MimeType,
    string? Sha256,
    long AcknowledgedOffset,
    int NextChunkIndex,
    int AttemptCount,
    OutgoingTransferQueueState State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? LastError = null,
    bool CanResume = false,
    string? FolderSyncId = null,
    string? RelativePath = null,
    bool ConflictCopy = false,
    string? ReceiverDeviceId = null,
    DateTimeOffset? RetryAt = null);

public interface IOutgoingTransferQueueStore
{
    Task<IReadOnlyList<OutgoingTransferQueueItem>> LoadAsync(CancellationToken cancellationToken = default);
    Task UpsertAsync(OutgoingTransferQueueItem item, CancellationToken cancellationToken = default);
    Task AppendBatchAsync(IReadOnlyList<OutgoingTransferQueueItem> batch, CancellationToken token);
    Task DeleteAsync(string transferId, CancellationToken cancellationToken = default);
}

public sealed class OutgoingTransferQueue : IAsyncDisposable
{
    private readonly OutgoingFileTransferManager _manager;
    private readonly IOutgoingTransferQueueStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private readonly List<OutgoingTransferQueueItem> _items = [];
    private Task? _worker;
    private CancellationTokenSource? _attempt;
    private string? _activeId;
    private readonly SemaphoreSlim _updates = new(1, 1);

    public OutgoingTransferQueue(OutgoingFileTransferManager manager, IOutgoingTransferQueueStore store, TimeProvider? timeProvider = null)
    {
        _manager = manager;
        _store = store;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _manager.Transport.Connected += Wake;
    }

    public event EventHandler? Changed;
    public IReadOnlyList<OutgoingTransferQueueItem> Items { get { lock (_gate) return _items.ToArray(); } }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var persisted = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _items.Clear();
            foreach (var item in persisted)
            {
                if (item.State is OutgoingTransferQueueState.Completed or OutgoingTransferQueueState.Cancelled) continue;
                if (string.IsNullOrWhiteSpace(item.ReceiverDeviceId))
                    _items.Add(item with { State = OutgoingTransferQueueState.Failed, LastError = "Select the recipient again." });
                else if (item.State is OutgoingTransferQueueState.Sending or OutgoingTransferQueueState.WaitingForRetry)
                    _items.Add(item with { State = OutgoingTransferQueueState.Queued });
                else _items.Add(item);
            }
        }
        _worker ??= Task.Run(() => WorkerAsync(_lifetime.Token));
        if (_items.Count > 0) _signal.Release();
    }

    public async Task<string> EnqueueAsync(
        string filePath,
        string mimeType = "application/octet-stream",
        CancellationToken cancellationToken = default,
        FolderTransferMetadata? folder = null,
        string? receiverDeviceId = null)
    {
        var receiver = receiverDeviceId ?? _manager.Transport.RemoteDeviceId;
        if (string.IsNullOrWhiteSpace(receiver)) throw new InvalidOperationException("Connect the receiving phone first.");
        var now = _timeProvider.GetUtcNow();
        var item = new OutgoingTransferQueueItem(
            Guid.NewGuid().ToString(), filePath, mimeType, null, 0, 0, 0,
            OutgoingTransferQueueState.Queued, now, now,
            FolderSyncId: folder?.SyncId, RelativePath: folder?.RelativePath, ConflictCopy: folder?.ConflictCopy ?? false, ReceiverDeviceId: receiver);
        await _store.UpsertAsync(item, cancellationToken).ConfigureAwait(false);
        lock (_gate) _items.Add(item);
        Changed?.Invoke(this, EventArgs.Empty);
        _signal.Release();
        return item.TransferId;
    }

    internal async Task EnqueueFolderAsync(string receiver, IReadOnlyList<(string Path, FolderTransferMetadata Metadata, string Hash)> files,
        CancellationToken token)
    {
        if (files.Count == 0) return;
        var now = _timeProvider.GetUtcNow();
        var batch = files.Select(file => new OutgoingTransferQueueItem(
            Guid.NewGuid().ToString(), file.Path, "application/octet-stream", file.Hash, 0, 0, 0,
            OutgoingTransferQueueState.Queued, now, now, FolderSyncId: file.Metadata.SyncId,
            RelativePath: file.Metadata.RelativePath, ConflictCopy: file.Metadata.ConflictCopy, ReceiverDeviceId: receiver)).ToArray();
        await _store.AppendBatchAsync(batch, token).ConfigureAwait(false);
        lock (_gate) _items.AddRange(batch);
        _signal.Release();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Wake(object? sender, EventArgs args) => _signal.Release();

    public Task CancelActiveAsync()
    {
        string? id;
        lock (_gate) id = _activeId;
        return id is null ? Task.CompletedTask : CancelAsync(id);
    }

    public async Task CancelAsync(string transferId, CancellationToken cancellationToken = default)
    {
        var item = Items.FirstOrDefault(entry => entry.TransferId == transferId);
        if (item is null) return;
        await SaveAsync(item with { State = OutgoingTransferQueueState.Cancelled }, cancellationToken);
        Task? notify;
        lock (_gate)
        {
            if (_activeId != transferId) return;
            notify = _manager.ActiveTransfer?.TransferId == transferId
                ? _manager.CancelAsync(cancellationToken: cancellationToken) : null;
            _attempt?.Cancel();
        }
        if (notify is not null) await notify.ConfigureAwait(false);
    }

    private async Task<bool> SaveAsync(OutgoingTransferQueueItem item, CancellationToken token)
    {
        await _updates.WaitAsync(token).ConfigureAwait(false);
        try
        {
            int index;
            lock (_gate)
            {
                index = _items.FindIndex(entry => entry.TransferId == item.TransferId);
                if (index < 0 || _items[index].State is OutgoingTransferQueueState.Cancelled or OutgoingTransferQueueState.Completed)
                    return false;
            }
            item = item with { UpdatedAtUtc = _timeProvider.GetUtcNow() };
            if (item.State is OutgoingTransferQueueState.Completed or OutgoingTransferQueueState.Cancelled)
                await _store.DeleteAsync(item.TransferId, token).ConfigureAwait(false);
            else await _store.UpsertAsync(item, token).ConfigureAwait(false);
            lock (_gate) _items[index] = item;
        }
        finally { _updates.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private async Task WorkerAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await _signal.WaitAsync(token).ConfigureAwait(false);
            while (!token.IsCancellationRequested && _manager.Transport.RemoteDeviceId is { } receiver)
            {
                var now = _timeProvider.GetUtcNow();
                var pending = Items.Where(entry => entry.State == OutgoingTransferQueueState.Queued &&
                    entry.ReceiverDeviceId == receiver).ToArray();
                var item = pending.FirstOrDefault(entry => entry.RetryAt is null || entry.RetryAt <= now);
                if (item is null)
                {
                    if (pending.Length == 0) break;
                    var delay = pending.Min(entry => entry.RetryAt!.Value) - now;
                    using var timer = _timeProvider.CreateTimer(_ => _signal.Release(), null,
                        delay > TimeSpan.FromSeconds(8) ? TimeSpan.FromSeconds(8) : delay, Timeout.InfiniteTimeSpan);
                    await _signal.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (_gate) { _activeId = item.TransferId; _attempt = attempt; }
                try
                {
                    await RunAttemptAsync(item, attempt.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    lock (_gate)
                    {
                        var index = _items.FindIndex(entry => entry.TransferId == item.TransferId);
                        if (_items[index].State != OutgoingTransferQueueState.Cancelled)
                            _items[index] = item with { State = OutgoingTransferQueueState.Failed, LastError = error.Message };
                    }
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                finally { lock (_gate) { _activeId = null; _attempt = null; } }
            }
        }
    }

    private async Task RunAttemptAsync(OutgoingTransferQueueItem item, CancellationToken token)
    {
        item = item with { State = OutgoingTransferQueueState.Sending };
        if (!await SaveAsync(item, token).ConfigureAwait(false)) return;
        async Task Checkpoint(OutgoingFileTransfer transfer)
        {
            item = item with { CanResume = true, Sha256 = transfer.Sha256,
                AcknowledgedOffset = transfer.SentBytes, NextChunkIndex = transfer.NextChunkIndex };
            await SaveAsync(item, token).ConfigureAwait(false);
        }
        var resume = item.CanResume && item.Sha256 is not null
            ? new OutgoingTransferResumePoint(item.TransferId, item.Sha256, item.AcknowledgedOffset, item.NextChunkIndex)
            : null;
        var folder = item.FolderSyncId is not null && item.RelativePath is not null
            ? new FolderTransferMetadata(item.FolderSyncId, item.RelativePath, item.ConflictCopy) : null;
        OutgoingFileTransfer result;
        try
        {
            result = await _manager.SendAsync(item.FilePath, item.MimeType, token, resume, item.TransferId,
                folder, item.ReceiverDeviceId, Checkpoint, item.Sha256).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            var offline = _manager.Transport.RemoteDeviceId != item.ReceiverDeviceId;
            var count = item.AttemptCount + (offline ? 0 : 1);
            var permanent = error is FileNotFoundException or InvalidDataException or UnauthorizedAccessException
                || (!offline && error is InvalidOperationException);
            item = item with { AttemptCount = count, LastError = error.Message,
                State = permanent || count >= 5 ? OutgoingTransferQueueState.Failed : OutgoingTransferQueueState.Queued };
            if (!offline && item.State == OutgoingTransferQueueState.Queued)
                item = item with { RetryAt = _timeProvider.GetUtcNow().AddSeconds(1 << (count - 1)) };
            await SaveAsync(item, token).ConfigureAwait(false);
            return;
        }
        await SaveAsync(item with { State = result.State == OutgoingFileTransferState.Completed
            ? OutgoingTransferQueueState.Completed : OutgoingTransferQueueState.Failed, LastError = result.Error }, token);
    }

    public async ValueTask DisposeAsync()
    {
        _manager.Transport.Connected -= Wake;
        _lifetime.Cancel();
        if (_worker is not null) try { await _worker.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _lifetime.Dispose();
    }
}
