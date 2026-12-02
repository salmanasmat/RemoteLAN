using System.IO;
using System.Net.Sockets;
using RemoteLAN.Protocol.Messages;
using RemoteLAN.Protocol.Transport;

namespace RemoteLAN.Network;

public enum ControllerState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

public sealed class ControllerClient : IDisposable
{
    private TcpClient? _tcpClient;
    private NetworkStream? _networkStream;
    private CancellationTokenSource? _sessionCts;
    private readonly NetworkFrameWriter _writer = new();
    private readonly object _lock = new();

    public ControllerState State { get; private set; } = ControllerState.Disconnected;
    public int RemoteScreenWidth { get; private set; }
    public int RemoteScreenHeight { get; private set; }
    public bool IsRemoteLockScreenActive { get; private set; }
    public string? LastHost { get; private set; }
    public int LastPort { get; private set; }
    public string? LastPin { get; private set; }
    public bool LastAuthFailed { get; private set; }

    public event Action<ControllerState, string>? StateChanged;
    public event Action<byte[]>? FrameReceived;
    public event Action<int, int>? ScreenResolutionReceived;
    public event Action<ChatMessagePayload>? ChatMessageReceived;
    public event Action? RemoteTypingStarted;
    public event Action<ClipboardTextPayload>? ClipboardTextReceived;
    public event Action<ClipboardImagePayload>? ClipboardImageReceived;
    public event Action<ClipboardFileOfferPayload>? ClipboardFileOfferReceived;
    public event Action<ClipboardFileChunkPayload>? ClipboardFileChunkReceived;
    public event Action<ClipboardFileCompletePayload>? ClipboardFileCompleteReceived;
    public event Action<ClipboardFileCancelPayload>? ClipboardFileCancelReceived;

    public void UpdateRemoteResolution(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (RemoteScreenWidth != width || RemoteScreenHeight != height)
        {
            RemoteScreenWidth = width;
            RemoteScreenHeight = height;
            ScreenResolutionReceived?.Invoke(width, height);
        }
    }

    public async Task SendPinAsync(string pin)
    {
        NetworkStream? stream;
        lock (_lock)
        {
            stream = _networkStream;
        }

        if (stream == null) return;
        var authReq = new AuthRequest { Pin = pin, ClientMachineName = Environment.MachineName };
        await _writer.WriteFrameAsync(stream, MessageType.AuthRequest, authReq.Serialize(), _sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
    }

    public async Task ConnectAsync(string host, int port, string pin, CancellationToken externalCt = default)
    {
        LastHost = host;
        LastPort = port;
        LastPin = pin;
        LastAuthFailed = false;

        Disconnect();

        SetState(ControllerState.Connecting, $"Connecting to {host}:{port}...");

        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _sessionCts.Token;

        try
        {
            var client = new TcpClient();
            client.NoDelay = true;
            client.ReceiveBufferSize = 524288;
            client.SendBufferSize = 65536;

            await client.ConnectAsync(host, port, ct).ConfigureAwait(false);

            lock (_lock)
            {
                _tcpClient = client;
                _networkStream = client.GetStream();
            }

            // Send PIN Handshake
            var authReq = new AuthRequest { Pin = pin, ClientMachineName = Environment.MachineName };
            await _writer.WriteFrameAsync(_networkStream, MessageType.AuthRequest, authReq.Serialize(), ct).ConfigureAwait(false);

            // Await Auth Response
            var (respType, respLength) = await NetworkFrameReader.ReadFrameHeaderAsync(_networkStream, ct).ConfigureAwait(false);
            if (respType != MessageType.AuthResponse)
            {
                throw new InvalidDataException("Unexpected response header during handshake.");
            }

            byte[] authPayload = await NetworkFrameReader.ReadPayloadAsync(_networkStream, respLength, ct).ConfigureAwait(false);
            var authResp = AuthResponse.Deserialize(authPayload);

            if (!authResp.Success)
            {
                LastAuthFailed = true;
                Disconnect();
                SetState(ControllerState.Error, $"Authentication failed: {authResp.Message}");
                return;
            }

            RemoteScreenWidth = authResp.ScreenWidth;
            RemoteScreenHeight = authResp.ScreenHeight;
            IsRemoteLockScreenActive = authResp.IsLockScreenActive;
            ScreenResolutionReceived?.Invoke(RemoteScreenWidth, RemoteScreenHeight);

            SetState(ControllerState.Connected, "Connected");

            // Start receiving stream in background
            _ = Task.Run(() => ReceiveLoopAsync(_networkStream, _sessionCts), ct);
        }
        catch (OperationCanceledException)
        {
            Disconnect();
            SetState(ControllerState.Disconnected, "Connection cancelled.");
        }
        catch (Exception ex)
        {
            Disconnect();
            SetState(ControllerState.Error, $"Connection error: {ex.Message}");
        }
    }

    public Task ReconnectAsync(CancellationToken externalCt = default)
    {
        if (string.IsNullOrWhiteSpace(LastHost) || LastPort <= 0)
        {
            return Task.CompletedTask;
        }
        return ConnectAsync(LastHost, LastPort, LastPin ?? string.Empty, externalCt);
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (type, length) = await NetworkFrameReader.ReadFrameHeaderAsync(stream, ct).ConfigureAwait(false);
                byte[] payload = await NetworkFrameReader.ReadPayloadAsync(stream, length, ct).ConfigureAwait(false);

                if (type == MessageType.ScreenFrame)
                {
                    FrameReceived?.Invoke(payload);
                }
                else if (type == MessageType.ChatMessage)
                {
                    try
                    {
                        var msg = ChatMessagePayload.Deserialize(payload);
                        ChatMessageReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ChatTypingIndicator)
                {
                    RemoteTypingStarted?.Invoke();
                }
                else if (type == MessageType.ClipboardText)
                {
                    try
                    {
                        var msg = ClipboardTextPayload.Deserialize(payload);
                        ClipboardTextReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ClipboardImage)
                {
                    try
                    {
                        var msg = ClipboardImagePayload.Deserialize(payload);
                        ClipboardImageReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ClipboardFileOffer)
                {
                    try
                    {
                        var msg = ClipboardFileOfferPayload.Deserialize(payload);
                        ClipboardFileOfferReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ClipboardFileChunk)
                {
                    try
                    {
                        var msg = ClipboardFileChunkPayload.Deserialize(payload);
                        ClipboardFileChunkReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ClipboardFileComplete)
                {
                    try
                    {
                        var msg = ClipboardFileCompletePayload.Deserialize(payload);
                        ClipboardFileCompleteReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
                else if (type == MessageType.ClipboardFileCancel)
                {
                    try
                    {
                        var msg = ClipboardFileCancelPayload.Deserialize(payload);
                        ClipboardFileCancelReceived?.Invoke(msg);
                    }
                    catch { /* malformed payload — discard silently */ }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or OperationCanceledException)
        {
            // Disconnect occurred
        }
        catch (Exception ex)
        {
            SetState(ControllerState.Error, $"Stream error: {ex.Message}");
        }
        finally
        {
            Disconnect("Disconnected from remote host.");
        }
    }

    public async ValueTask SendMouseMoveAsync(double normalizedX, double normalizedY)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new MouseMoveMessage
            {
                NormalizedX = normalizedX,
                NormalizedY = normalizedY
            };
            await _writer.WriteFrameAsync(_networkStream, MessageType.MouseMove, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendMouseButtonAsync(MouseButtonType button, MouseButtonAction action)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new MouseButtonMessage
            {
                Button = button,
                Action = action
            };
            await _writer.WriteFrameAsync(_networkStream, MessageType.MouseButton, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendMouseWheelAsync(int delta)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new MouseWheelMessage
            {
                Delta = delta
            };
            await _writer.WriteFrameAsync(_networkStream, MessageType.MouseWheel, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendKeyboardKeyAsync(int virtualKeyCode, KeyAction action, bool isExtended)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new KeyboardKeyMessage
            {
                VirtualKeyCode = virtualKeyCode,
                Action = action,
                IsExtendedKey = isExtended
            };
            await _writer.WriteFrameAsync(_networkStream, MessageType.KeyboardKey, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendCtrlAltDelAsync()
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new SendCtrlAltDelMessage();
            await _writer.WriteFrameAsync(_networkStream, MessageType.SendCtrlAltDel, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendPowerActionAsync(PowerActionType action)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new PowerActionMessage { Action = action };
            await _writer.WriteFrameAsync(_networkStream, MessageType.PowerAction, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask SendUnlockWithOsPasswordAsync(string password)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;

        try
        {
            var msg = new UnlockWithOsPasswordMessage { Password = password };
            await _writer.WriteFrameAsync(_networkStream, MessageType.UnlockWithOsPassword, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>Sends a chat message to the Agent over the active session stream.</summary>
    public async ValueTask SendChatMessageAsync(string text)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;
        if (string.IsNullOrWhiteSpace(text)) return;

        // Truncate defensively — UI enforces this too, but belt-and-suspenders.
        if (text.Length > ChatMessagePayload.MaxTextLength)
            text = text[..ChatMessagePayload.MaxTextLength];

        try
        {
            var msg = new ChatMessagePayload
            {
                SenderName = Environment.MachineName,
                TimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Text = text
            };
            await _writer.WriteFrameAsync(_networkStream, MessageType.ChatMessage, msg.Serialize()).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>Sends a zero-payload typing indicator frame to the Agent.</summary>
    public async ValueTask SendTypingIndicatorAsync()
    {
        if (State != ControllerState.Connected || _networkStream == null) return;
        try
        {
            await _writer.WriteFrameAsync(_networkStream, MessageType.ChatTypingIndicator, Array.Empty<byte>()).ConfigureAwait(false);
        }
        catch { }
    }

    private async ValueTask SendFrameIfConnectedAsync(MessageType type, byte[] payload)
    {
        if (State != ControllerState.Connected || _networkStream == null) return;
        try
        {
            await _writer.WriteFrameAsync(_networkStream, type, payload).ConfigureAwait(false);
        }
        catch { }
    }

    public ValueTask SendClipboardTextAsync(ClipboardTextPayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardText, payload.Serialize());

    public ValueTask SendClipboardImageAsync(ClipboardImagePayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardImage, payload.Serialize());

    public ValueTask SendClipboardFileOfferAsync(ClipboardFileOfferPayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardFileOffer, payload.Serialize());

    public ValueTask SendClipboardFileChunkAsync(ClipboardFileChunkPayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardFileChunk, payload.Serialize());

    public ValueTask SendClipboardFileCompleteAsync(ClipboardFileCompletePayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardFileComplete, payload.Serialize());

    public ValueTask SendClipboardFileCancelAsync(ClipboardFileCancelPayload payload) =>
        SendFrameIfConnectedAsync(MessageType.ClipboardFileCancel, payload.Serialize());

    public void Disconnect(string reason = "Disconnected")
    {
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = null;

        lock (_lock)
        {
            try
            {
                _networkStream?.Dispose();
            }
            catch { }
            _networkStream = null;

            try
            {
                _tcpClient?.Close();
            }
            catch { }
            _tcpClient = null;
        }

        if (State != ControllerState.Disconnected)
        {
            SetState(ControllerState.Disconnected, reason);
        }
    }

    private void SetState(ControllerState state, string message)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    public void Dispose()
    {
        Disconnect();
    }
}
