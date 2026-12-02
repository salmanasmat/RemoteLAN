using System.IO;
using System.Security.Cryptography;
using RemoteLAN.Clipboard;
using RemoteLAN.Network;
using RemoteLAN.Protocol.Messages;
using RemoteLAN.Security;

namespace RemoteLAN.Tests;

public class ClipboardSyncTests
{
    private sealed class MockClipboardProvider : IClipboardProvider
    {
        private readonly object _lock = new();
        private ClipboardSnapshot? _current;
        private string? _lastAppliedHash;
        private DateTime _lastAppliedUtc = DateTime.MinValue;

        public bool IsListening { get; private set; }
        public int SetTextCount { get; private set; }
        public int SetImageCount { get; private set; }
        public int SetFilesCount { get; private set; }

        public event Action? ClipboardChanged;
        public event Action<string>? TextApplied;
        public event Action<byte[]>? ImageApplied;
        public event Action<IReadOnlyList<string>>? FilesApplied;

        public void StartListening() => IsListening = true;
        public void StopListening() => IsListening = false;

        public ClipboardSnapshot? TryReadSnapshot()
        {
            lock (_lock) return _current;
        }

        public void SimulateLocalTextCopy(string text)
        {
            lock (_lock)
            {
                _current = new ClipboardSnapshot(
                    ClipboardContentKind.Text,
                    text,
                    null,
                    null,
                    ClipboardStagingHelper.ComputeTextHash(text));
            }
            ClipboardChanged?.Invoke();
        }

        public void SimulateLocalImageCopy(byte[] pngBytes)
        {
            lock (_lock)
            {
                _current = new ClipboardSnapshot(
                    ClipboardContentKind.Image,
                    null,
                    pngBytes,
                    null,
                    ClipboardStagingHelper.ComputeBytesHash(pngBytes));
            }
            ClipboardChanged?.Invoke();
        }

        public void SimulateLocalFilesCopy(IReadOnlyList<string> paths)
        {
            lock (_lock)
            {
                _current = new ClipboardSnapshot(
                    ClipboardContentKind.Files,
                    null,
                    null,
                    paths,
                    ClipboardStagingHelper.ComputePathsHash(paths));
            }
            ClipboardChanged?.Invoke();
        }

        public bool TrySetText(string text, string contentHash)
        {
            lock (_lock)
            {
                SetTextCount++;
                _lastAppliedHash = contentHash;
                _lastAppliedUtc = DateTime.UtcNow;
                _current = new ClipboardSnapshot(ClipboardContentKind.Text, text, null, null, contentHash);
            }
            TextApplied?.Invoke(text);
            // Simulate Windows firing WM_CLIPBOARDUPDATE right after SetText
            ClipboardChanged?.Invoke();
            return true;
        }

        public bool TrySetImage(byte[] pngBytes, string contentHash)
        {
            lock (_lock)
            {
                SetImageCount++;
                _lastAppliedHash = contentHash;
                _lastAppliedUtc = DateTime.UtcNow;
                _current = new ClipboardSnapshot(ClipboardContentKind.Image, null, pngBytes, null, contentHash);
            }
            ImageApplied?.Invoke(pngBytes);
            ClipboardChanged?.Invoke();
            return true;
        }

        public bool TrySetFileDropList(IReadOnlyList<string> paths, string contentHash)
        {
            lock (_lock)
            {
                SetFilesCount++;
                _lastAppliedHash = contentHash;
                _lastAppliedUtc = DateTime.UtcNow;
                _current = new ClipboardSnapshot(ClipboardContentKind.Files, null, null, paths, contentHash);
            }
            FilesApplied?.Invoke(paths);
            ClipboardChanged?.Invoke();
            return true;
        }

        public bool IsEchoOfLastApplied(string contentHash)
        {
            lock (_lock)
            {
                return string.Equals(_lastAppliedHash, contentHash, StringComparison.Ordinal) &&
                       (DateTime.UtcNow - _lastAppliedUtc) < TimeSpan.FromSeconds(3);
            }
        }

        public void Dispose() => StopListening();
    }

    private static ClipboardSyncManager WireControllerClipboard(
        ControllerClient client,
        IClipboardProvider provider,
        bool fileSyncEnabled = true,
        long maxBytes = 256L * 1024 * 1024)
    {
        var manager = new ClipboardSyncManager(
            provider,
            new ClipboardSyncCallbacks
            {
                SendTextAsync = p => client.SendClipboardTextAsync(p),
                SendImageAsync = p => client.SendClipboardImageAsync(p),
                SendFileOfferAsync = p => client.SendClipboardFileOfferAsync(p),
                SendFileChunkAsync = p => client.SendClipboardFileChunkAsync(p),
                SendFileCompleteAsync = p => client.SendClipboardFileCompleteAsync(p),
                SendFileCancelAsync = p => client.SendClipboardFileCancelAsync(p),
                IsSyncEnabled = () => client.State == ControllerState.Connected,
                IsFileSyncEnabled = () => fileSyncEnabled,
                MaxFileTransferBytes = () => maxBytes
            });

        client.ClipboardTextReceived += manager.HandleIncomingText;
        client.ClipboardImageReceived += manager.HandleIncomingImage;
        client.ClipboardFileOfferReceived += p => _ = manager.HandleIncomingFileOfferAsync(p);
        client.ClipboardFileChunkReceived += manager.HandleIncomingFileChunk;
        client.ClipboardFileCompleteReceived += manager.HandleIncomingFileComplete;
        client.ClipboardFileCancelReceived += manager.HandleIncomingFileCancel;
        return manager;
    }

    [Fact]
    public void Protocol_AllClipboardPayloads_RoundTrip_Successfully()
    {
        var text = new ClipboardTextPayload { TransferId = "t1", Text = "Hello 世界 🚀" };
        var textOut = ClipboardTextPayload.Deserialize(text.Serialize());
        Assert.Equal("t1", textOut.TransferId);
        Assert.Equal("Hello 世界 🚀", textOut.Text);

        var img = new ClipboardImagePayload { TransferId = "i1", PngBytes = [137, 80, 78, 71, 13, 10, 26, 10] };
        var imgOut = ClipboardImagePayload.Deserialize(img.Serialize());
        Assert.Equal("i1", imgOut.TransferId);
        Assert.Equal(img.PngBytes, imgOut.PngBytes);

        var offer = new ClipboardFileOfferPayload
        {
            TransferId = "f1",
            TotalBytes = 1234,
            Entries =
            [
                new ClipboardFileEntry { RelativePath = "docs", IsDirectory = true, SizeBytes = 0, LastWriteUtcMs = 1000 },
                new ClipboardFileEntry { RelativePath = "docs/readme.txt", IsDirectory = false, SizeBytes = 1234, LastWriteUtcMs = 2000 }
            ]
        };
        var offerOut = ClipboardFileOfferPayload.Deserialize(offer.Serialize());
        Assert.Equal("f1", offerOut.TransferId);
        Assert.Equal(1234, offerOut.TotalBytes);
        Assert.Equal(2, offerOut.Entries.Count);
        Assert.True(offerOut.Entries[0].IsDirectory);
        Assert.Equal("docs/readme.txt", offerOut.Entries[1].RelativePath);

        var chunk = new ClipboardFileChunkPayload { TransferId = "f1", EntryIndex = 1, Offset = 512, Data = [1, 2, 3, 4] };
        var chunkOut = ClipboardFileChunkPayload.Deserialize(chunk.Serialize());
        Assert.Equal("f1", chunkOut.TransferId);
        Assert.Equal(1, chunkOut.EntryIndex);
        Assert.Equal(512, chunkOut.Offset);
        Assert.Equal(chunk.Data, chunkOut.Data);

        var complete = new ClipboardFileCompletePayload { TransferId = "f1", Success = true, ErrorMessage = "" };
        var completeOut = ClipboardFileCompletePayload.Deserialize(complete.Serialize());
        Assert.True(completeOut.Success);

        var cancel = new ClipboardFileCancelPayload { TransferId = "f1", Reason = "Too large" };
        var cancelOut = ClipboardFileCancelPayload.Deserialize(cancel.Serialize());
        Assert.Equal("Too large", cancelOut.Reason);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("sub/../../evil.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("\\rooted\\file.txt")]
    [InlineData("file.txt:ads")]
    [InlineData("")]
    public void StagingHelper_RejectsUnsafePaths(string unsafePath)
    {
        string root = Path.Combine(Path.GetTempPath(), "RemoteLAN_TestRoot");
        Assert.Throws<InvalidDataException>(() => ClipboardStagingHelper.ValidateAndResolveSafePath(root, unsafePath));
    }

    [Fact]
    public void StagingHelper_AcceptsValidNestedRelativePath()
    {
        string root = Path.Combine(Path.GetTempPath(), "RemoteLAN_TestRoot");
        string resolved = ClipboardStagingHelper.ValidateAndResolveSafePath(root, "Project/SubFolder/notes.txt");
        Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("notes.txt", resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Bidirectional_Text_And_Image_Sync_With_NoEchoLoop()
    {
        const int port = 9241;
        const int discoveryPort = 9242;
        const string pin = "654321";

        using var agentClip = new MockClipboardProvider();
        using var controllerClip = new MockClipboardProvider();
        var injector = new TestInputInjector();

        using var agent = new AgentServer(port, jpegQuality: 60, initialPin: pin, discoveryPort: discoveryPort,
            inputInjector: injector, clipboardProvider: agentClip);
        agent.Start();

        try
        {
            using var controller = new ControllerClient();
            using var controllerSync = WireControllerClipboard(controller, controllerClip);

            await controller.ConnectAsync("127.0.0.1", port, pin);
            Assert.Equal(ControllerState.Connected, controller.State);
            controllerSync.StartSession();

            // Wait for first frame so session is fully active
            var frameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.FrameReceived += b => frameTcs.TrySetResult(b);
            await Task.WhenAny(frameTcs.Task, Task.Delay(5000));

            // 1. Controller -> Agent Text
            var agentGotText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            agentClip.TextApplied += t => agentGotText.TrySetResult(t);

            controllerClip.SimulateLocalTextCopy("Copy from Controller!");
            var completed1 = await Task.WhenAny(agentGotText.Task, Task.Delay(4000));
            Assert.Same(agentGotText.Task, completed1);
            Assert.Equal("Copy from Controller!", await agentGotText.Task);

            // Allow time to verify NO echo loop back to Controller
            await Task.Delay(200);
            Assert.Equal(0, controllerClip.SetTextCount);

            // 2. Agent -> Controller Text
            var controllerGotText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            controllerClip.TextApplied += t => controllerGotText.TrySetResult(t);

            agentClip.SimulateLocalTextCopy("Reply copy from Agent!");
            var completed2 = await Task.WhenAny(controllerGotText.Task, Task.Delay(4000));
            Assert.Same(controllerGotText.Task, completed2);
            Assert.Equal("Reply copy from Agent!", await controllerGotText.Task);

            // 3. Controller -> Agent Image
            byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03];
            var agentGotImg = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            agentClip.ImageApplied += b => agentGotImg.TrySetResult(b);

            controllerClip.SimulateLocalImageCopy(fakePng);
            var completed3 = await Task.WhenAny(agentGotImg.Task, Task.Delay(4000));
            Assert.Same(agentGotImg.Task, completed3);
            Assert.Equal(fakePng, await agentGotImg.Task);

            controllerSync.StopSession();
            controller.Disconnect();
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public async Task Bidirectional_FileAndFolder_Sync_PreservesHierarchyAndBytes()
    {
        const int port = 9243;
        const int discoveryPort = 9244;
        const string pin = "998877";

        string tempSourceDir = Path.Combine(Path.GetTempPath(), "RemoteLAN_ClipTestSrc_" + Guid.NewGuid().ToString("N")[..8]);
        string subDir = Path.Combine(tempSourceDir, "MyFolder", "Nested");
        Directory.CreateDirectory(subDir);

        byte[] largePayload = new byte[600 * 1024]; // 600 KB -> spans multiple 256 KB chunks
        RandomNumberGenerator.Fill(largePayload);
        string file1 = Path.Combine(tempSourceDir, "single.bin");
        string file2 = Path.Combine(subDir, "nested.txt");
        await File.WriteAllBytesAsync(file1, largePayload);
        await File.WriteAllTextAsync(file2, "Nested folder content!");

        using var agentClip = new MockClipboardProvider();
        using var controllerClip = new MockClipboardProvider();
        var injector = new TestInputInjector();

        using var agent = new AgentServer(port, jpegQuality: 60, initialPin: pin, discoveryPort: discoveryPort,
            inputInjector: injector, clipboardProvider: agentClip);
        agent.Start();

        try
        {
            using var controller = new ControllerClient();
            using var controllerSync = WireControllerClipboard(controller, controllerClip);

            await controller.ConnectAsync("127.0.0.1", port, pin);
            Assert.Equal(ControllerState.Connected, controller.State);
            controllerSync.StartSession();

            var frameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.FrameReceived += b => frameTcs.TrySetResult(b);
            await Task.WhenAny(frameTcs.Task, Task.Delay(5000));

            var agentGotFiles = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            agentClip.FilesApplied += paths => agentGotFiles.TrySetResult(paths);

            // Copy both a standalone file and a nested folder
            controllerClip.SimulateLocalFilesCopy([file1, Path.Combine(tempSourceDir, "MyFolder")]);

            var completed = await Task.WhenAny(agentGotFiles.Task, Task.Delay(10000));
            Assert.Same(agentGotFiles.Task, completed);

            var stagedPaths = await agentGotFiles.Task;
            Assert.Equal(2, stagedPaths.Count);

            string stagedFile1 = stagedPaths.Single(p => Path.GetFileName(p) == "single.bin");
            string stagedFolder = stagedPaths.Single(p => Path.GetFileName(p) == "MyFolder");

            Assert.True(File.Exists(stagedFile1));
            Assert.Equal(largePayload, await File.ReadAllBytesAsync(stagedFile1));

            string stagedNested = Path.Combine(stagedFolder, "Nested", "nested.txt");
            Assert.True(File.Exists(stagedNested));
            Assert.Equal("Nested folder content!", await File.ReadAllTextAsync(stagedNested));

            controllerSync.StopSession();
            controller.Disconnect();
        }
        finally
        {
            agent.Stop();
            ClipboardStagingHelper.TryDeleteDirectory(tempSourceDir);
        }
    }

    [Fact]
    public async Task FileOffer_ExceedingMaxSize_IsRejectedCleanly()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"RemoteLAN_Oversize_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(tempFile, new byte[4096]);

        try
        {
            var result = ClipboardStagingHelper.BuildOfferFromPaths([tempFile], maxTotalBytes: 1024);
            Assert.Null(result.Offer);
            Assert.NotNull(result.ErrorMessage);
            Assert.Contains("exceed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void SettingsManager_PersistsClipboardSettings()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"RemoteLAN_ClipSettings_{Guid.NewGuid():N}.json");
        try
        {
            var s1 = new SettingsManager(tempPath);
            Assert.True(s1.ClipboardSyncEnabled);
            Assert.True(s1.ClipboardFileSyncEnabled);
            Assert.Equal(256, s1.ClipboardMaxFileTransferMb);

            s1.ClipboardSyncEnabled = false;
            s1.ClipboardFileSyncEnabled = false;
            s1.ClipboardMaxFileTransferMb = 512;

            var s2 = new SettingsManager(tempPath);
            Assert.False(s2.ClipboardSyncEnabled);
            Assert.False(s2.ClipboardFileSyncEnabled);
            Assert.Equal(512, s2.ClipboardMaxFileTransferMb);
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }
}
