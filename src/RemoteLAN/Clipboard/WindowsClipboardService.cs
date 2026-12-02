using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RemoteLAN.Protocol.Messages;
using RemoteLAN.Security;

namespace RemoteLAN.Clipboard;

/// <summary>
/// Headless-safe Windows clipboard monitor and accessor running on a dedicated STA thread
/// with a Win32 message-only window (HWND_MESSAGE) and AddClipboardFormatListener.
/// Works reliably both when MainWindow is open and when AgentServer runs headlessly under SYSTEM.
/// </summary>
public sealed class WindowsClipboardService : IClipboardProvider
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int WM_APP_INVOKE = 0x8001;
    private const int WM_QUIT = 0x0012;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private readonly object _lifecycleLock = new();
    private Thread? _staThread;
    private MessageOnlyClipboardWindow? _window;
    private readonly ConcurrentQueue<Action> _staQueue = new();
    private ManualResetEventSlim? _readyEvent;
    private volatile bool _isListening;
    private volatile bool _isDisposed;
    private volatile bool _isApplyingRemote;

    private uint _lastAppliedSequenceNumber;
    private string? _lastAppliedHash;
    private DateTime _lastAppliedUtc = DateTime.MinValue;
    private System.Threading.Timer? _debounceTimer;
    private readonly object _debounceLock = new();

    public event Action? ClipboardChanged;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    public void StartListening()
    {
        lock (_lifecycleLock)
        {
            if (_isDisposed || _isListening) return;
            _isListening = true;

            _readyEvent = new ManualResetEventSlim(false);
            _staThread = new Thread(RunStaMessageLoop)
            {
                IsBackground = true,
                Name = "RemoteLAN-ClipboardSTA"
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();

            // Wait briefly for message-only window creation
            _readyEvent.Wait(TimeSpan.FromSeconds(3));
        }
    }

    public void StopListening()
    {
        lock (_lifecycleLock)
        {
            if (!_isListening) return;
            _isListening = false;

            lock (_debounceLock)
            {
                _debounceTimer?.Dispose();
                _debounceTimer = null;
            }

            var win = _window;
            if (win != null && win.Handle != IntPtr.Zero)
            {
                PostMessage(win.Handle, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            try
            {
                _staThread?.Join(TimeSpan.FromSeconds(2));
            }
            catch { }

            _staThread = null;
            _window = null;
            _readyEvent?.Dispose();
            _readyEvent = null;
        }
    }

    private void RunStaMessageLoop()
    {
        MessageOnlyClipboardWindow? win = null;
        try
        {
            win = new MessageOnlyClipboardWindow(this);
            _window = win;
            AddClipboardFormatListener(win.Handle);
            _readyEvent?.Set();

            Application.Run();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WindowsClipboardService] STA loop error: {ex.Message}");
            _readyEvent?.Set();
        }
        finally
        {
            try
            {
                if (win != null && win.Handle != IntPtr.Zero)
                {
                    RemoveClipboardFormatListener(win.Handle);
                    win.DestroyHandle();
                }
            }
            catch { }
            _window = null;
        }
    }

    private void OnNativeClipboardUpdate()
    {
        if (!_isListening || _isDisposed || _isApplyingRemote) return;
        if (DesktopManager.IsLockScreenActive()) return;

        uint seq = GetClipboardSequenceNumber();
        if (seq != 0 && seq == _lastAppliedSequenceNumber)
        {
            return;
        }

        // Debounce rapid clipboard updates (e.g. apps that clear then populate multiple formats)
        lock (_debounceLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new System.Threading.Timer(_ =>
            {
                if (_isListening && !_isDisposed && !_isApplyingRemote)
                {
                    ClipboardChanged?.Invoke();
                }
            }, null, 80, Timeout.Infinite);
        }
    }

    private void DrainStaQueue()
    {
        while (_staQueue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsClipboardService] STA invoke error: {ex.Message}");
            }
        }
    }

    private T ExecuteOnSta<T>(Func<T> func, T fallback)
    {
        if (_isDisposed || DesktopManager.IsLockScreenActive()) return fallback;

        // If already on the STA thread, run directly
        if (Thread.CurrentThread == _staThread)
        {
            return func();
        }

        var win = _window;
        if (win != null && win.Handle != IntPtr.Zero && _isListening)
        {
            T result = fallback;
            using var done = new ManualResetEventSlim(false);
            _staQueue.Enqueue(() =>
            {
                try
                {
                    result = func();
                }
                finally
                {
                    done.Set();
                }
            });
            PostMessage(win.Handle, WM_APP_INVOKE, IntPtr.Zero, IntPtr.Zero);
            done.Wait(TimeSpan.FromSeconds(5));
            return result;
        }

        // Fallback: spin up a short-lived STA thread if called before StartListening
        T directResult = fallback;
        var tempThread = new Thread(() =>
        {
            try { directResult = func(); } catch { }
        })
        {
            IsBackground = true,
            Name = "RemoteLAN-ClipboardOneShot"
        };
        tempThread.SetApartmentState(ApartmentState.STA);
        tempThread.Start();
        tempThread.Join(TimeSpan.FromSeconds(3));
        return directResult;
    }

    public ClipboardSnapshot? TryReadSnapshot()
    {
        return ExecuteOnSta(() =>
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (System.Windows.Forms.Clipboard.ContainsFileDropList())
                    {
                        StringCollection files = System.Windows.Forms.Clipboard.GetFileDropList();
                        if (files.Count > 0)
                        {
                            var list = new List<string>(files.Count);
                            foreach (string? f in files)
                            {
                                if (!string.IsNullOrWhiteSpace(f))
                                    list.Add(f);
                            }
                            if (list.Count > 0)
                            {
                                string hash = ClipboardStagingHelper.ComputePathsHash(list);
                                return new ClipboardSnapshot(ClipboardContentKind.Files, null, null, list, hash);
                            }
                        }
                    }

                    if (System.Windows.Forms.Clipboard.ContainsImage())
                    {
                        using Image? img = System.Windows.Forms.Clipboard.GetImage();
                        if (img != null)
                        {
                            using var ms = new MemoryStream();
                            img.Save(ms, ImageFormat.Png);
                            byte[] pngBytes = ms.ToArray();
                            if (pngBytes.Length > 0 && pngBytes.Length <= ClipboardImagePayload.MaxImageBytes)
                            {
                                string hash = ClipboardStagingHelper.ComputeBytesHash(pngBytes);
                                return new ClipboardSnapshot(ClipboardContentKind.Image, null, pngBytes, null, hash);
                            }
                        }
                    }

                    if (System.Windows.Forms.Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    {
                        string text = System.Windows.Forms.Clipboard.GetText(TextDataFormat.UnicodeText);
                        if (!string.IsNullOrEmpty(text) && text.Length <= ClipboardTextPayload.MaxTextLength)
                        {
                            string hash = ClipboardStagingHelper.ComputeTextHash(text);
                            return new ClipboardSnapshot(ClipboardContentKind.Text, text, null, null, hash);
                        }
                    }

                    return null;
                }
                catch (ExternalException)
                {
                    Thread.Sleep(25);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WindowsClipboardService] Read failed: {ex.Message}");
                    return null;
                }
            }

            return null;
        }, null);
    }

    public bool TrySetText(string text, string contentHash)
    {
        if (string.IsNullOrEmpty(text)) return false;

        return ExecuteOnSta(() =>
        {
            _isApplyingRemote = true;
            try
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        System.Windows.Forms.Clipboard.SetText(text, TextDataFormat.UnicodeText);
                        RecordApplied(contentHash);
                        return true;
                    }
                    catch (ExternalException)
                    {
                        Thread.Sleep(25);
                    }
                }
                return false;
            }
            finally
            {
                _isApplyingRemote = false;
            }
        }, false);
    }

    public bool TrySetImage(byte[] pngBytes, string contentHash)
    {
        if (pngBytes == null || pngBytes.Length == 0) return false;

        return ExecuteOnSta(() =>
        {
            _isApplyingRemote = true;
            try
            {
                using var ms = new MemoryStream(pngBytes);
                using var bmp = new Bitmap(ms);
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        System.Windows.Forms.Clipboard.SetImage(bmp);
                        RecordApplied(contentHash);
                        return true;
                    }
                    catch (ExternalException)
                    {
                        Thread.Sleep(25);
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsClipboardService] SetImage failed: {ex.Message}");
                return false;
            }
            finally
            {
                _isApplyingRemote = false;
            }
        }, false);
    }

    public bool TrySetFileDropList(IReadOnlyList<string> paths, string contentHash)
    {
        if (paths == null || paths.Count == 0) return false;

        return ExecuteOnSta(() =>
        {
            _isApplyingRemote = true;
            try
            {
                var sc = new StringCollection();
                foreach (var p in paths)
                {
                    sc.Add(p);
                }

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        System.Windows.Forms.Clipboard.SetFileDropList(sc);
                        RecordApplied(contentHash);
                        return true;
                    }
                    catch (ExternalException)
                    {
                        Thread.Sleep(25);
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsClipboardService] SetFileDropList failed: {ex.Message}");
                return false;
            }
            finally
            {
                _isApplyingRemote = false;
            }
        }, false);
    }

    public bool IsEchoOfLastApplied(string contentHash)
    {
        if (string.IsNullOrEmpty(contentHash)) return false;
        return string.Equals(_lastAppliedHash, contentHash, StringComparison.Ordinal) &&
               (DateTime.UtcNow - _lastAppliedUtc) < TimeSpan.FromSeconds(3);
    }

    private void RecordApplied(string contentHash)
    {
        _lastAppliedHash = contentHash;
        _lastAppliedUtc = DateTime.UtcNow;
        _lastAppliedSequenceNumber = GetClipboardSequenceNumber();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        StopListening();
    }

    private sealed class MessageOnlyClipboardWindow : NativeWindow
    {
        private readonly WindowsClipboardService _owner;

        public MessageOnlyClipboardWindow(WindowsClipboardService owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams
            {
                Caption = "RemoteLAN_ClipboardListener",
                Parent = HWND_MESSAGE
            });
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                _owner.OnNativeClipboardUpdate();
                return;
            }

            if (m.Msg == WM_APP_INVOKE)
            {
                _owner.DrainStaQueue();
                return;
            }

            if (m.Msg == WM_QUIT)
            {
                Application.ExitThread();
                return;
            }

            base.WndProc(ref m);
        }
    }
}
