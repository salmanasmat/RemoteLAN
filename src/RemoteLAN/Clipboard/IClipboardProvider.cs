namespace RemoteLAN.Clipboard;

public enum ClipboardContentKind
{
    None = 0,
    Text = 1,
    Image = 2,
    Files = 3
}

public sealed record ClipboardSnapshot(
    ClipboardContentKind Kind,
    string? Text,
    byte[]? ImagePngBytes,
    IReadOnlyList<string>? FilePaths,
    string ContentHash);

/// <summary>
/// Abstraction over the OS clipboard for production (Windows Win32 STA) and unit/integration tests.
/// </summary>
public interface IClipboardProvider : IDisposable
{
    /// <summary>Raised when the local clipboard changes due to a user/local-app action (not a remote echo).</summary>
    event Action? ClipboardChanged;

    void StartListening();
    void StopListening();

    /// <summary>Reads the current clipboard content in priority order: Files -> Image -> Text.</summary>
    ClipboardSnapshot? TryReadSnapshot();

    bool TrySetText(string text, string contentHash);
    bool TrySetImage(byte[] pngBytes, string contentHash);
    bool TrySetFileDropList(IReadOnlyList<string> paths, string contentHash);

    /// <summary>Returns true if the given content hash matches a recently applied remote clipboard update.</summary>
    bool IsEchoOfLastApplied(string contentHash);
}
