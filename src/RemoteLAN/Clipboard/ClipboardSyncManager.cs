using System.Diagnostics;
using System.IO;
using RemoteLAN.Protocol.Messages;

namespace RemoteLAN.Clipboard;

public sealed record ClipboardTransferProgressEventArgs(
    bool IsOutgoing,
    string TransferId,
    string StatusMessage,
    long BytesTransferred,
    long TotalBytes,
    bool IsActive,
    bool IsError);

public sealed class ClipboardSyncCallbacks
{
    public required Func<ClipboardTextPayload, ValueTask> SendTextAsync { get; init; }
    public required Func<ClipboardImagePayload, ValueTask> SendImageAsync { get; init; }
    public required Func<ClipboardFileOfferPayload, ValueTask> SendFileOfferAsync { get; init; }
    public required Func<ClipboardFileChunkPayload, ValueTask> SendFileChunkAsync { get; init; }
    public required Func<ClipboardFileCompletePayload, ValueTask> SendFileCompleteAsync { get; init; }
    public required Func<ClipboardFileCancelPayload, ValueTask> SendFileCancelAsync { get; init; }
    public required Func<bool> IsSyncEnabled { get; init; }
    public required Func<bool> IsFileSyncEnabled { get; init; }
    public required Func<long> MaxFileTransferBytes { get; init; }
}

/// <summary>
/// Symmetric bidirectional clipboard synchronization coordinator used by both
/// AgentServer (Host) and SessionWindow/ControllerClient (Client).
/// Handles text, PNG images, and chunked file/folder staging with loop prevention and cancellation.
/// </summary>
public sealed class ClipboardSyncManager : IDisposable
{
    private readonly IClipboardProvider _provider;
    private readonly ClipboardSyncCallbacks _callbacks;
    private readonly bool _ownsProvider;
    private readonly object _stateLock = new();

    private bool _sessionActive;
    private string? _sessionId;
    private string? _sessionStagingRoot;
    private string? _lastSentHash;

    // Outgoing file transfer state
    private CancellationTokenSource? _outgoingFileCts;
    private string? _outgoingTransferId;

    // Incoming file transfer state
    private IncomingFileTransfer? _incomingTransfer;

    public event Action<ClipboardTransferProgressEventArgs>? ProgressChanged;

    public ClipboardSyncManager(
        IClipboardProvider provider,
        ClipboardSyncCallbacks callbacks,
        bool ownsProvider = false)
    {
        _provider = provider;
        _callbacks = callbacks;
        _ownsProvider = ownsProvider;
        _provider.ClipboardChanged += OnLocalClipboardChanged;
    }

    public void StartSession()
    {
        lock (_stateLock)
        {
            if (_sessionActive) return;
            _sessionActive = true;
            _sessionId = Guid.NewGuid().ToString("N")[..10];
            _sessionStagingRoot = null;
            _lastSentHash = null;
        }

        ClipboardStagingHelper.PruneStaleStagingFolders(TimeSpan.FromHours(24));
        _provider.StartListening();
    }

    public void StopSession()
    {
        string? stagingToDelete;
        lock (_stateLock)
        {
            if (!_sessionActive) return;
            _sessionActive = false;

            _outgoingFileCts?.Cancel();
            _outgoingFileCts?.Dispose();
            _outgoingFileCts = null;
            _outgoingTransferId = null;

            _incomingTransfer?.Dispose();
            _incomingTransfer = null;

            stagingToDelete = _sessionStagingRoot;
            _sessionStagingRoot = null;
            _sessionId = null;
        }

        _provider.StopListening();
        ClipboardStagingHelper.TryDeleteDirectory(stagingToDelete);
    }

    public async Task CancelActiveTransferAsync(string reason = "Cancelled by user")
    {
        string? outId = null;
        string? inId = null;

        lock (_stateLock)
        {
            if (_outgoingFileCts != null)
            {
                outId = _outgoingTransferId;
                _outgoingFileCts.Cancel();
            }

            if (_incomingTransfer != null)
            {
                inId = _incomingTransfer.TransferId;
                _incomingTransfer.AbortAndDelete();
                _incomingTransfer = null;
            }
        }

        if (!string.IsNullOrEmpty(outId))
        {
            try
            {
                await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
                {
                    TransferId = outId,
                    Reason = reason
                }).ConfigureAwait(false);
            }
            catch { }

            EmitProgress(true, outId, "Clipboard file transfer cancelled.", 0, 0, isActive: false, isError: false);
        }

        if (!string.IsNullOrEmpty(inId))
        {
            try
            {
                await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
                {
                    TransferId = inId,
                    Reason = reason
                }).ConfigureAwait(false);
            }
            catch { }

            EmitProgress(false, inId, "Clipboard file transfer cancelled.", 0, 0, isActive: false, isError: false);
        }
    }

    private void OnLocalClipboardChanged()
    {
        if (!_sessionActive || !_callbacks.IsSyncEnabled()) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await PushLocalClipboardAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ClipboardSyncManager] Push error: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Reads the current local clipboard and sends it to the remote peer if it is new and not an echo.
    /// </summary>
    public async Task PushLocalClipboardAsync()
    {
        if (!_sessionActive || !_callbacks.IsSyncEnabled()) return;

        ClipboardSnapshot? snapshot = _provider.TryReadSnapshot();
        if (snapshot == null || snapshot.Kind == ClipboardContentKind.None) return;

        // Loop prevention: do not echo back content we just applied from the remote peer
        if (_provider.IsEchoOfLastApplied(snapshot.ContentHash)) return;

        lock (_stateLock)
        {
            if (!_sessionActive) return;
            if (string.Equals(_lastSentHash, snapshot.ContentHash, StringComparison.Ordinal))
            {
                return;
            }
            _lastSentHash = snapshot.ContentHash;
        }

        string transferId = Guid.NewGuid().ToString("N")[..12];

        switch (snapshot.Kind)
        {
            case ClipboardContentKind.Text when !string.IsNullOrEmpty(snapshot.Text):
                await _callbacks.SendTextAsync(new ClipboardTextPayload
                {
                    TransferId = transferId,
                    Text = snapshot.Text
                }).ConfigureAwait(false);
                EmitProgress(true, transferId, "Clipboard text synced", snapshot.Text.Length, snapshot.Text.Length, isActive: false, isError: false);
                break;

            case ClipboardContentKind.Image when snapshot.ImagePngBytes is { Length: > 0 }:
                await _callbacks.SendImageAsync(new ClipboardImagePayload
                {
                    TransferId = transferId,
                    PngBytes = snapshot.ImagePngBytes
                }).ConfigureAwait(false);
                EmitProgress(true, transferId, $"Clipboard image synced ({ClipboardStagingHelper.FormatSize(snapshot.ImagePngBytes.Length)})",
                    snapshot.ImagePngBytes.Length, snapshot.ImagePngBytes.Length, isActive: false, isError: false);
                break;

            case ClipboardContentKind.Files when snapshot.FilePaths is { Count: > 0 }:
                if (!_callbacks.IsFileSyncEnabled()) return;
                await SendFilesAsync(snapshot.FilePaths, transferId).ConfigureAwait(false);
                break;
        }
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths, string transferId)
    {
        long maxBytes = _callbacks.MaxFileTransferBytes();
        var build = ClipboardStagingHelper.BuildOfferFromPaths(paths, maxBytes, transferId);
        if (build.Offer == null)
        {
            if (!string.IsNullOrEmpty(build.ErrorMessage))
            {
                EmitProgress(true, transferId, build.ErrorMessage, 0, 0, isActive: false, isError: true);
            }
            return;
        }

        CancellationTokenSource cts;
        string? priorTransferId = null;
        lock (_stateLock)
        {
            if (!_sessionActive) return;
            if (_outgoingFileCts != null)
            {
                priorTransferId = _outgoingTransferId;
                _outgoingFileCts.Cancel();
                _outgoingFileCts.Dispose();
            }
            cts = new CancellationTokenSource();
            _outgoingFileCts = cts;
            _outgoingTransferId = transferId;
        }

        if (!string.IsNullOrEmpty(priorTransferId))
        {
            try
            {
                await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
                {
                    TransferId = priorTransferId,
                    Reason = "Superseded by newer clipboard copy"
                }).ConfigureAwait(false);
            }
            catch { }
        }

        var offer = build.Offer;
        var ct = cts.Token;
        long bytesSent = 0;
        int fileCount = offer.Entries.Count(e => !e.IsDirectory);

        try
        {
            EmitProgress(true, transferId,
                $"Sending clipboard ({fileCount} file{(fileCount == 1 ? "" : "s")}, {ClipboardStagingHelper.FormatSize(offer.TotalBytes)})...",
                0, offer.TotalBytes, isActive: true, isError: false);

            await _callbacks.SendFileOfferAsync(offer).ConfigureAwait(false);

            byte[] buffer = new byte[ClipboardFileChunkPayload.DefaultChunkSize];

            for (int i = 0; i < offer.Entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = offer.Entries[i];
                if (entry.IsDirectory) continue;

                string sourcePath = build.SourcePathsByEntryIndex[i];
                using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length, useAsync: true);

                long offset = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = await fs.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                    if (read == 0) break;

                    byte[] chunkData = new byte[read];
                    Buffer.BlockCopy(buffer, 0, chunkData, 0, read);

                    await _callbacks.SendFileChunkAsync(new ClipboardFileChunkPayload
                    {
                        TransferId = transferId,
                        EntryIndex = i,
                        Offset = offset,
                        Data = chunkData
                    }).ConfigureAwait(false);

                    offset += read;
                    bytesSent += read;

                    EmitProgress(true, transferId,
                        $"Sending clipboard ({FormatPercent(bytesSent, offer.TotalBytes)})...",
                        bytesSent, offer.TotalBytes, isActive: true, isError: false);

                    // Brief yield so screen frames and input events stay responsive
                    await Task.Yield();
                }
            }

            ct.ThrowIfCancellationRequested();
            await _callbacks.SendFileCompleteAsync(new ClipboardFileCompletePayload
            {
                TransferId = transferId,
                Success = true
            }).ConfigureAwait(false);

            EmitProgress(true, transferId,
                $"Clipboard synced ({fileCount} file{(fileCount == 1 ? "" : "s")}, {ClipboardStagingHelper.FormatSize(offer.TotalBytes)})",
                offer.TotalBytes, offer.TotalBytes, isActive: false, isError: false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly
        }
        catch (Exception ex)
        {
            try
            {
                await _callbacks.SendFileCompleteAsync(new ClipboardFileCompletePayload
                {
                    TransferId = transferId,
                    Success = false,
                    ErrorMessage = ex.Message
                }).ConfigureAwait(false);
            }
            catch { }

            EmitProgress(true, transferId, $"Clipboard file sync failed: {ex.Message}", bytesSent, offer.TotalBytes, isActive: false, isError: true);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_outgoingFileCts, cts))
                {
                    _outgoingFileCts.Dispose();
                    _outgoingFileCts = null;
                    _outgoingTransferId = null;
                }
            }
        }
    }

    // ─── Incoming Handlers ───────────────────────────────────────────────────

    public void HandleIncomingText(ClipboardTextPayload payload)
    {
        if (!_sessionActive || !_callbacks.IsSyncEnabled()) return;
        if (string.IsNullOrEmpty(payload.Text)) return;

        string hash = ClipboardStagingHelper.ComputeTextHash(payload.Text);
        lock (_stateLock) { _lastSentHash = hash; }

        if (_provider.TrySetText(payload.Text, hash))
        {
            EmitProgress(false, payload.TransferId, "Clipboard text synced from remote", payload.Text.Length, payload.Text.Length, isActive: false, isError: false);
        }
    }

    public void HandleIncomingImage(ClipboardImagePayload payload)
    {
        if (!_sessionActive || !_callbacks.IsSyncEnabled()) return;
        if (payload.PngBytes == null || payload.PngBytes.Length == 0) return;

        string hash = ClipboardStagingHelper.ComputeBytesHash(payload.PngBytes);
        lock (_stateLock) { _lastSentHash = hash; }

        if (_provider.TrySetImage(payload.PngBytes, hash))
        {
            EmitProgress(false, payload.TransferId,
                $"Clipboard image synced from remote ({ClipboardStagingHelper.FormatSize(payload.PngBytes.Length)})",
                payload.PngBytes.Length, payload.PngBytes.Length, isActive: false, isError: false);
        }
    }

    public async Task HandleIncomingFileOfferAsync(ClipboardFileOfferPayload offer)
    {
        if (!_sessionActive || !_callbacks.IsSyncEnabled() || !_callbacks.IsFileSyncEnabled())
        {
            await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
            {
                TransferId = offer.TransferId,
                Reason = "File clipboard sync is disabled on receiver."
            }).ConfigureAwait(false);
            return;
        }

        long maxBytes = _callbacks.MaxFileTransferBytes();
        if (offer.TotalBytes > maxBytes)
        {
            string reason = $"File batch ({ClipboardStagingHelper.FormatSize(offer.TotalBytes)}) exceeds receiver limit ({ClipboardStagingHelper.FormatSize(maxBytes)}).";
            await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
            {
                TransferId = offer.TransferId,
                Reason = reason
            }).ConfigureAwait(false);
            EmitProgress(false, offer.TransferId, reason, 0, offer.TotalBytes, isActive: false, isError: true);
            return;
        }

        try
        {
            string sessionRoot;
            lock (_stateLock)
            {
                if (!_sessionActive) return;
                _sessionStagingRoot ??= ClipboardStagingHelper.CreateSessionStagingRoot(_sessionId ?? Guid.NewGuid().ToString("N")[..10]);
                sessionRoot = _sessionStagingRoot;

                _incomingTransfer?.AbortAndDelete();
                _incomingTransfer = null;
            }

            string safeTransferFolder = Path.Combine(sessionRoot, SanitizeTransferId(offer.TransferId));
            Directory.CreateDirectory(safeTransferFolder);

            // Validate every single entry path BEFORE creating anything on disk
            var resolvedPaths = new string[offer.Entries.Count];
            for (int i = 0; i < offer.Entries.Count; i++)
            {
                resolvedPaths[i] = ClipboardStagingHelper.ValidateAndResolveSafePath(safeTransferFolder, offer.Entries[i].RelativePath);
            }

            // Create directories upfront
            for (int i = 0; i < offer.Entries.Count; i++)
            {
                if (offer.Entries[i].IsDirectory)
                {
                    Directory.CreateDirectory(resolvedPaths[i]);
                }
                else
                {
                    string? parent = Path.GetDirectoryName(resolvedPaths[i]);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                }
            }

            var transfer = new IncomingFileTransfer(offer, safeTransferFolder, resolvedPaths);
            lock (_stateLock)
            {
                if (!_sessionActive)
                {
                    transfer.AbortAndDelete();
                    return;
                }
                _incomingTransfer = transfer;
            }

            int fileCount = offer.Entries.Count(e => !e.IsDirectory);
            EmitProgress(false, offer.TransferId,
                $"Receiving clipboard ({fileCount} file{(fileCount == 1 ? "" : "s")}, {ClipboardStagingHelper.FormatSize(offer.TotalBytes)})...",
                0, offer.TotalBytes, isActive: true, isError: false);
        }
        catch (Exception ex)
        {
            await _callbacks.SendFileCancelAsync(new ClipboardFileCancelPayload
            {
                TransferId = offer.TransferId,
                Reason = $"Invalid file offer: {ex.Message}"
            }).ConfigureAwait(false);
            EmitProgress(false, offer.TransferId, $"Rejected clipboard files: {ex.Message}", 0, 0, isActive: false, isError: true);
        }
    }

    public void HandleIncomingFileChunk(ClipboardFileChunkPayload chunk)
    {
        IncomingFileTransfer? transfer;
        lock (_stateLock)
        {
            transfer = _incomingTransfer;
        }

        if (transfer == null || !string.Equals(transfer.TransferId, chunk.TransferId, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            long received = transfer.WriteChunk(chunk);
            EmitProgress(false, chunk.TransferId,
                $"Receiving clipboard ({FormatPercent(received, transfer.Offer.TotalBytes)})...",
                received, transfer.Offer.TotalBytes, isActive: true, isError: false);
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_incomingTransfer, transfer))
                {
                    _incomingTransfer.AbortAndDelete();
                    _incomingTransfer = null;
                }
            }
            EmitProgress(false, chunk.TransferId, $"Clipboard receive failed: {ex.Message}", 0, transfer.Offer.TotalBytes, isActive: false, isError: true);
        }
    }

    public void HandleIncomingFileComplete(ClipboardFileCompletePayload complete)
    {
        IncomingFileTransfer? transfer;
        lock (_stateLock)
        {
            transfer = _incomingTransfer;
            if (transfer != null && string.Equals(transfer.TransferId, complete.TransferId, StringComparison.Ordinal))
            {
                _incomingTransfer = null;
            }
            else
            {
                transfer = null;
            }
        }

        if (transfer == null) return;

        if (!complete.Success)
        {
            transfer.AbortAndDelete();
            EmitProgress(false, complete.TransferId,
                string.IsNullOrEmpty(complete.ErrorMessage) ? "Clipboard file transfer failed." : complete.ErrorMessage,
                0, transfer.Offer.TotalBytes, isActive: false, isError: true);
            return;
        }

        try
        {
            transfer.FinalizeAllFiles();
            var topLevelPaths = ClipboardStagingHelper.ResolveTopLevelStagedPaths(transfer.TransferRoot, transfer.Offer.Entries);
            if (topLevelPaths.Count > 0)
            {
                string hash = ClipboardStagingHelper.ComputePathsHash(topLevelPaths);
                lock (_stateLock) { _lastSentHash = hash; }

                if (_provider.TrySetFileDropList(topLevelPaths, hash))
                {
                    int fileCount = transfer.Offer.Entries.Count(e => !e.IsDirectory);
                    EmitProgress(false, complete.TransferId,
                        $"Clipboard synced ({fileCount} file{(fileCount == 1 ? "" : "s")}, {ClipboardStagingHelper.FormatSize(transfer.Offer.TotalBytes)}) — ready to paste",
                        transfer.Offer.TotalBytes, transfer.Offer.TotalBytes, isActive: false, isError: false);
                }
            }
        }
        catch (Exception ex)
        {
            transfer.AbortAndDelete();
            EmitProgress(false, complete.TransferId, $"Failed to stage clipboard files: {ex.Message}", 0, transfer.Offer.TotalBytes, isActive: false, isError: true);
        }
    }

    public void HandleIncomingFileCancel(ClipboardFileCancelPayload cancel)
    {
        bool cancelledOutgoing = false;
        bool cancelledIncoming = false;

        lock (_stateLock)
        {
            if (_outgoingFileCts != null && string.Equals(_outgoingTransferId, cancel.TransferId, StringComparison.Ordinal))
            {
                _outgoingFileCts.Cancel();
                cancelledOutgoing = true;
            }

            if (_incomingTransfer != null && string.Equals(_incomingTransfer.TransferId, cancel.TransferId, StringComparison.Ordinal))
            {
                _incomingTransfer.AbortAndDelete();
                _incomingTransfer = null;
                cancelledIncoming = true;
            }
        }

        string msg = string.IsNullOrWhiteSpace(cancel.Reason) ? "Clipboard file transfer cancelled." : cancel.Reason;
        if (cancelledOutgoing)
        {
            EmitProgress(true, cancel.TransferId, msg, 0, 0, isActive: false, isError: false);
        }
        if (cancelledIncoming)
        {
            EmitProgress(false, cancel.TransferId, msg, 0, 0, isActive: false, isError: false);
        }
    }

    private void EmitProgress(bool isOutgoing, string transferId, string message, long bytes, long total, bool isActive, bool isError)
    {
        ProgressChanged?.Invoke(new ClipboardTransferProgressEventArgs(isOutgoing, transferId, message, bytes, total, isActive, isError));
    }

    private static string FormatPercent(long current, long total)
    {
        if (total <= 0) return "100%";
        int pct = (int)Math.Clamp(current * 100L / total, 0, 100);
        return $"{pct}%";
    }

    private static string SanitizeTransferId(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return Guid.NewGuid().ToString("N")[..12];
        var chars = transferId.Where(char.IsLetterOrDigit).Take(32).ToArray();
        return chars.Length > 0 ? new string(chars) : Guid.NewGuid().ToString("N")[..12];
    }

    public void Dispose()
    {
        _provider.ClipboardChanged -= OnLocalClipboardChanged;
        StopSession();
        if (_ownsProvider)
        {
            _provider.Dispose();
        }
    }

    private sealed class IncomingFileTransfer : IDisposable
    {
        public ClipboardFileOfferPayload Offer { get; }
        public string TransferId => Offer.TransferId;
        public string TransferRoot { get; }
        private readonly string[] _resolvedPaths;
        private int _openEntryIndex = -1;
        private FileStream? _openStream;
        private long _totalBytesReceived;

        public IncomingFileTransfer(ClipboardFileOfferPayload offer, string transferRoot, string[] resolvedPaths)
        {
            Offer = offer;
            TransferRoot = transferRoot;
            _resolvedPaths = resolvedPaths;
        }

        public long WriteChunk(ClipboardFileChunkPayload chunk)
        {
            if (chunk.EntryIndex < 0 || chunk.EntryIndex >= Offer.Entries.Count)
            {
                throw new InvalidDataException($"Chunk entry index out of range: {chunk.EntryIndex}");
            }

            var entry = Offer.Entries[chunk.EntryIndex];
            if (entry.IsDirectory)
            {
                throw new InvalidDataException("Received file chunk for a directory entry.");
            }

            if (_openEntryIndex != chunk.EntryIndex)
            {
                CloseCurrentStream();
                string path = _resolvedPaths[chunk.EntryIndex];
                _openStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                _openEntryIndex = chunk.EntryIndex;
            }

            if (_openStream!.Position != chunk.Offset)
            {
                _openStream.Seek(chunk.Offset, SeekOrigin.Begin);
            }

            _openStream.Write(chunk.Data, 0, chunk.Data.Length);
            _totalBytesReceived += chunk.Data.Length;
            return _totalBytesReceived;
        }

        public void FinalizeAllFiles()
        {
            CloseCurrentStream();

            // Create any 0-byte files that had no chunks sent, and restore timestamps
            for (int i = 0; i < Offer.Entries.Count; i++)
            {
                var entry = Offer.Entries[i];
                string path = _resolvedPaths[i];
                if (!entry.IsDirectory && !File.Exists(path))
                {
                    File.WriteAllBytes(path, Array.Empty<byte>());
                }

                if (entry.LastWriteUtcMs > 0)
                {
                    try
                    {
                        var dt = DateTimeOffset.FromUnixTimeMilliseconds(entry.LastWriteUtcMs).UtcDateTime;
                        if (entry.IsDirectory)
                            Directory.SetLastWriteTimeUtc(path, dt);
                        else
                            File.SetLastWriteTimeUtc(path, dt);
                    }
                    catch { }
                }
            }
        }

        private void CloseCurrentStream()
        {
            if (_openStream != null)
            {
                try { _openStream.Flush(); } catch { }
                try { _openStream.Dispose(); } catch { }
                _openStream = null;
                _openEntryIndex = -1;
            }
        }

        public void AbortAndDelete()
        {
            CloseCurrentStream();
            ClipboardStagingHelper.TryDeleteDirectory(TransferRoot);
        }

        public void Dispose()
        {
            CloseCurrentStream();
        }
    }
}
