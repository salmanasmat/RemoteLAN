# Social Media Announcements

## [1.6.0] - 2026-12-02

### LinkedIn

RemoteLAN v1.6.0 is now live!

One of the most requested features from our community (GitHub Issue #2) — and honestly something I missed myself every single day while using the app — is finally here: automatic, TeamViewer-style Bidirectional Clipboard Synchronization!

RemoteLAN is our open-source, zero-cloud, peer-to-peer LAN remote desktop tool for Windows built with C#, .NET 8, WPF, and DXGI.

What is new in v1.6.0:

1. Seamless Text and Screenshot Copy-Paste
Copy text or capture a screenshot with Win+Shift+S on one PC and press Ctrl+V immediately on the other. Images are losslessly PNG-encoded and synced automatically in both directions with dual sequence-number and SHA-256 loop prevention so updates never echo back.

2. Native Explorer File and Folder Copy-Paste
Copy single files, multiple files, or entire nested folders in Windows Explorer on one machine and paste them directly into Explorer on the remote machine. Files stream in 256 KB chunks so your 60 FPS screen stream and mouse/keyboard input never stutter, with an inline progress bar and Cancel button right in the session status bar.

3. Security and Cleanliness Built In
Incoming files are strictly sanitized against path traversal and NTFS alternate data streams, staged cleanly in a per-session temp directory with a configurable size cap (default 256 MB, up to 1 GB in Settings), and wiped automatically when the session disconnects.

4. Headless and SYSTEM-Safe Architecture
Because RemoteLAN runs headlessly under SYSTEM for pre-logon access, we built a dedicated STA Win32 message-only clipboard listener (AddClipboardFormatListener) that works reliably with or without a main window open.

Backed by 148 passing automated tests and a standalone Windows installer (RemoteLAN_Setup_v1.6.0.exe).

Check out the release and source code on GitHub:
https://github.com/salmanasmat/RemoteLAN

#OpenSource #DotNet #CSharp #RemoteDesktop #WindowsDev #SysAdmin #SelfHosted #Networking #Update

---

### Reddit

**Suggested Subreddits**:
- r/csharp
- r/dotnet
- r/selfhosted
- r/sysadmin
- r/homelab
- r/opensource
- r/programming
- r/windows

**Post Title**:
RemoteLAN v1.6.0 — Bidirectional Clipboard Sync for Text, Screenshots & Explorer Files/Folders over LAN (C# / .NET 8 / WPF)

**Post Body**:
Hey everyone!

Just released **RemoteLAN v1.6.0** — our open-source, zero-cloud, peer-to-peer LAN remote desktop app for Windows built with C#, .NET 8, WPF, and DXGI.

This release implements community feature request [`#2`](https://github.com/salmanasmat/RemoteLAN/issues/2): **automatic bidirectional copy-paste between host and client**, including **text, images/screenshots, and native Windows Explorer files & folders** (`CF_HDROP`).

### How We Built It (Technical Highlights)

1. **Headless-Safe Win32 Clipboard Listener (`WindowsClipboardService`)**
   - RemoteLAN's `AgentServer` can run headlessly (no `MainWindow`) under `NT AUTHORITY\SYSTEM` in the interactive console session so you can connect at the Windows sign-in screen.
   - Instead of hooking a WPF window handle, we spin up a dedicated `STA` background thread with a Win32 message-only window (`HWND_MESSAGE`) registered via `AddClipboardFormatListener` (`WM_CLIPBOARDUPDATE`), an 80 ms debounce, a 5-attempt retry loop for transient `CLIPBRD_E_CANT_OPEN` locks, and a lock-screen guard so we never touch the clipboard on `Winlogon`.

2. **Echo-Loop Prevention**
   - Writing a remote clipboard update locally triggers `WM_CLIPBOARDUPDATE` on the receiver. To guarantee zero ping-pong storms, we combine Win32 `GetClipboardSequenceNumber()` with a SHA-256 content hash window.

3. **Native Explorer File & Folder Copy-Paste Without Starving Video/Input**
   - Rather than brittle COM delayed-rendering streams that can hang Explorer on network drops, we recursively scan `CF_HDROP` items (skipping reparse points/symlinks), stream them over our framed TCP protocol (`0x50–0x55`) in **256 KB chunks** with yields between chunks, stage them into `%TEMP%\RemoteLAN\Clipboard\<sessionId>\<transferId>\`, and set `CF_HDROP` on the receiver.
   - Result: `Ctrl+V` works natively in File Explorer, Desktop, VS Code, Paint, etc., while 60 FPS video and input keep flowing smoothly.
   - Every relative path is validated against `..` traversal, rooted paths, drive letters, and NTFS alternate data streams (`:`), and the staging directory is automatically cleaned up on disconnect (plus 24h stale pruning on startup).

4. **Per-Session & Settings Controls**
   - Toggle clipboard sync live in the session `⚡ Actions ▾` menu, watch or cancel large file transfers via the inline status-bar progress pill, and configure file sync + size cap (`50 MB` – `1 GB`, default `256 MB`) in **Settings → General & System**.

All **148 xUnit tests** (including end-to-end TCP bidirectional text, image, and multi-chunk nested folder tests) pass with zero warnings, and the self-contained Windows installer (`RemoteLAN_Setup_v1.6.0.exe`) is ready.

GitHub: https://github.com/salmanasmat/RemoteLAN

Would love your feedback or ideas for what to tackle next!

---

### X (Twitter)

RemoteLAN v1.6.0 is out! 🚀

📋 Auto bidirectional clipboard sync (Text, Screenshots & Files/Folders)
⚡ 256 KB chunked streaming — zero video lag
🛡️ Path-traversal guard & auto cleanup
⚙️ Live toggle + size cap

https://github.com/salmanasmat/RemoteLAN

---

## [1.5.0] - 2026-12-01

### LinkedIn

RemoteLAN v1.5.0 is now live!

RemoteLAN is our open-source, LAN-only peer-to-peer remote desktop tool for Windows built with C#, .NET 8, WPF, and DXGI — zero cloud relays, zero accounts, and instant local network speed.

In v1.5.0, we focused on community feedback, high-framerate responsiveness, and rock-solid Windows sign-in security:

1. Configurable and Uncapped Streaming FPS (Community Request #1)
Previously capped at 15 FPS, desktop streaming now supports 15, 24, 30 (new default), 60 FPS, and Uncapped directly from Settings or settings.json — applying live to active sessions without reconnecting. We also optimized the full pipeline: 8 ms DXGI acquire timeouts, reusable JPEG encoding buffers, 512 KB TCP buffers, drift-compensated frame pacing, and latest-frame-wins WPF UI rendering to keep latency low.

2. Seamless Post-Unlock Auto-Reconnect
When unlocking a remote Windows PC from the sign-in screen, Windows often transitions console sessions (e.g., Session 1 to Session 2). Our Session 0 supervisor now recovers in under 500 ms while the viewer shows a clean reconnecting overlay and resumes automatically on the unlocked desktop — no more manual reconnects after sign-in.

3. Lock-Screen Security Guard for OS Password Auto-Entry
Connecting to an already-unlocked PC will never risk typing your OS password into an open app like Excel or Notepad. Both the protocol handshake and host desktop verifier now strictly enforce that keystrokes are only injected when the Windows lock desktop (Winlogon / Screen-saver) is active.

4. Instant Active Session Focus
Clicking a PC card that already has an active session immediately brings that session window to the foreground instead of prompting for credentials again.

Backed by 135 automated tests and a standalone Windows installer (dist/RemoteLAN_Setup_v1.5.0.exe).

Check out the release and source code on GitHub:
https://github.com/salmanasmat/RemoteLAN

#OpenSource #DotNet #CSharp #RemoteDesktop #WindowsDev #SysAdmin #SelfHosted #Networking #Update

---

### Reddit

**Suggested Subreddits**:
- r/csharp
- r/dotnet
- r/selfhosted
- r/sysadmin
- r/homelab
- r/opensource
- r/programming

**Post Title**:
RemoteLAN v1.5.0 — Configurable/Uncapped FPS (60+ FPS on LAN), Seamless Post-Unlock Auto-Reconnect & Lock-Screen Password Safety Guard (.NET 8 / DXGI)

**Post Body**:
Hey everyone!

Just shipped **RemoteLAN v1.5.0** — our open-source, zero-cloud, peer-to-peer LAN remote desktop app for Windows built with C#, .NET 8, WPF, and DirectX 11 DXGI.

This release directly addresses our first community feature request (`#1`) along with three real-world usability and security bugs we hit during daily office use:

### What's New in v1.5.0

1. **Configurable & Uncapped Streaming FPS (Issue `#1`)**
   - Desktop streaming was previously hardcoded to `15 FPS`. You can now choose **15, 24, 30 (default), 60 FPS, or Uncapped** live in **Settings → General & System** (or via `StreamFps` in `settings.json`), and **WebBridge** browser streaming now goes up to **60 FPS**.
   - To make higher FPS actually feel crisp instead of piling up input lag, we tuned the whole pipeline:
     - Dropped `IDXGIOutputDuplication.AcquireNextFrame` timeout from `50 ms` → `8 ms`
     - Reused an internal `MemoryStream` in `JpegFrameEncoder` to cut LOH GC churn
     - Bumped TCP send/receive buffers to `512 KB` and added drift-compensated pacing
     - Implemented **latest-frame-wins** UI coalescing (`Interlocked.Exchange`) in WPF so stale frames never queue up on the dispatcher thread

2. **Seamless Post-Unlock Auto-Reconnect**
   - Previously, after entering the Windows OS password at the sign-in screen, Windows transitioning console sessions (`Session 1 → Session 2`, terminating the logon session with `0x40010004`) would drop the TCP connection and close the viewer.
   - Now `Session0Supervisor` uses `WaitForSingleObject(..., 500)` + clean stale-session cleanup to respawn in **< 500 ms**, while `SessionWindow` displays a non-blocking **Reconnecting** overlay and automatically resumes on the unlocked desktop without re-typing the OS password.

3. **Defense-in-Depth Lock-Screen Guard (Security Fix)**
   - Connecting to an already-unlocked PC with Auto-Enter OS Password enabled could previously type the saved OS password into whatever window had focus (Excel, Notepad, etc.).
   - Fixed on **both** ends: `AuthResponse` now includes a backward-compatible `IsLockScreenActive` flag so the client skips auto-unlock when unlocked, **and** `DesktopManager.UnlockWithPassword` enforces pre-flight + post-wake checks that the active desktop is `Winlogon` or `Screen-saver` — injecting **zero keystrokes** otherwise.

4. **Active Session Window Focus**
   - Clicking a PC card (or Connect) for a machine you're already connected to now immediately restores and focuses its existing `SessionWindow` instead of prompting for the PIN again.

All **135 xUnit tests** pass with zero warnings, and the self-contained Windows installer (`RemoteLAN_Setup_v1.5.0.exe`) is ready.

GitHub repo: https://github.com/salmanasmat/RemoteLAN

Feedback, issues, and PRs are always welcome!

---

### X (Twitter)

RemoteLAN v1.5.0 is out! 🚀

⚡ Configurable & Uncapped FPS (60+ FPS on LAN)
🔄 Auto-reconnect after Windows sign-in
🛡️ Lock-screen guard blocks password typing into open apps
🪟 Click active PC card to focus session

Check it out: https://github.com/salmanasmat/RemoteLAN

---

## [1.1.5] - 2026-09-17

### LinkedIn

Excited to share the v1.1.5 update for RemoteLAN, our open-source, LAN-only peer-to-peer remote desktop application built with C# and .NET 8!

When using remote desktop software across local machines, desktop real estate and session control need to feel native, responsive, and distraction-free. In this release, we focused on major UX improvements and session workflow ergonomics:

- Immersive True Fullscreen: Both the top control bar and bottom status bar automatically hide when entering fullscreen mode, giving you edge-to-edge access to the remote display.
- Floating Peek Toolbar: Need quick access to session controls? Simply hover your cursor near the top edge of the screen to smoothly reveal the floating toolbar without resizing the remote video stream or causing frame jitter.
- Unified Actions Control Center: We replaced cluttered individual buttons with a streamlined "Actions" menu, grouping remote input toggles, saved Windows OS credential unlocking, Ctrl+Alt+Del injection, and remote system power controls (Lock, Sleep, Restart, Shutdown).
- Polished Installer Lifecycle: The installer now enables the "Launch" checkbox by default and eliminates background process race conditions, ensuring clean single-instance startup after installation.

Coupled with our recent breakthroughs in Windows Secure Desktop SYSTEM token duplication and automated OS login, RemoteLAN provides a fast, cloud-free alternative for local office and lab remote support.

Explore the open-source repository, check out the architecture specs, and download the standalone Windows installer:
https://github.com/salmanasmat/RemoteLAN

#OpenSource #DotNet #CSharp #RemoteDesktop #SoftwareEngineering #SysAdmin #Networking #WindowsDev #DevCommunity

---

### Reddit

**Suggested Subreddits**:
- r/csharp
- r/dotnet
- r/sysadmin
- r/selfhosted
- r/programming

**Post Title**:
RemoteLAN v1.1.5 — Added borderless fullscreen with auto-hiding peek toolbar, unified Actions menu, and automated Windows lock screen unlock (.NET 8 / DXGI)

**Post Body**:
Hey everyone!

Quick follow-up update on **RemoteLAN**, the open-source, LAN-only remote desktop tool built with C#, .NET 8, and DirectX 11. We just tagged **v1.1.5** with several significant UX and desktop control upgrades.

### What's New in v1.1.5:

1. **True Borderless Fullscreen & Auto-Hiding Peek Toolbar**:
   - In fullscreen mode, the remote desktop fills 100% of the display from edge to edge with zero borders or permanent bars.
   - Moving your cursor to the top edge of the screen reveals a floating control bar overlay. Moving the cursor back down smoothly hides it.
   - Crucially, peeking the toolbar does not resize or reflow the DirectX video viewport, avoiding aspect-ratio jumps or rendering stutter.

2. **Unified Actions Control Center**:
   - Consolidated individual toolbar buttons into a clean `⚡ Actions ▾` dropdown.
   - Provides instant access to:
     - **Send Remote Input** (toggleable mouse/keyboard forwarding)
     - **Windows OS Login** (auto-entering saved OS credentials to unlock remote sign-in screens)
     - **Send Ctrl+Alt+Del** (to wake the lock screen or summon credential tiles)
     - **Remote Power Controls** (Lock, Sleep, Restart, Shutdown)

3. **Installer & Startup Polishing**:
   - The Inno Setup installer now checks "Launch RemoteLAN" by default upon setup completion.
   - Eliminated a race condition between the background service spawn and interactive post-install launch using single-instance mutex validation (`CheckForMutexes`).

### Background on the Technical Stack:
If you missed our earlier updates, RemoteLAN is designed for environments where you want AnyDesk-like peer-to-peer control between PCs on the same LAN without external cloud relays:
- **Display Pipeline**: DirectX 11 DXGI Desktop Duplication (`60+ FPS`) with dynamic pillarbox/letterbox coordinate mapping.
- **Lock Screen / UAC Bypass**: Dynamically elevates to `SYSTEM` within the active interactive session (`CreateProcessWithTokenW` on `winlogon.exe`), allowing reliable remote input injection and credential unlocking even on the Windows Secure Desktop.
- **Hardware Scan Code Fidelity**: Translates keys using `VkKeyScan` and physical scan codes (`MapVirtualKey`) with automatic Shift/Ctrl/Alt modifier synthesis so Windows Credential Providers accept automated inputs.

Check out the project on GitHub:
https://github.com/salmanasmat/RemoteLAN

Installer download:
`dist/RemoteLAN_Setup_v1.1.5.exe`

Would love to hear your thoughts, feedback, or feature requests!

---

### X (Twitter)

RemoteLAN v1.1.5 is out! 🚀

Now featuring true borderless fullscreen with an auto-hiding peek toolbar, a unified Actions control center, and polished Windows installer defaults.

High-performance, zero-cloud LAN remote desktop with .NET 8 & DXGI.

Check it out:
https://github.com/salmanasmat/RemoteLAN

---

## [1.0.0] - 2026-09-16

### LinkedIn

Excited to announce the official 1.0.0 release of RemoteLAN, an open-source, high-performance remote desktop tool designed specifically for local area networks!

Most modern remote desktop tools rely heavily on third-party cloud infrastructure, relay servers, and third-party accounts just to connect two machines sitting on the exact same office switch. That introduces latency, privacy concerns, and unnecessary bandwidth overhead.

RemoteLAN solves this by bringing an AnyDesk-style, bidirectional remote control workflow strictly to your local network with zero cloud dependencies.

Key highlights in our 1.0.0 milestone:
- Bidirectional Peer-to-Peer Control: Every installation can initiate remote connections and receive incoming sessions simultaneously.
- Ultra-Low Latency Streaming: Powered by DirectX 11 DXGI Desktop Duplication for smooth 60+ FPS performance with automatic GDI fallback.
- Windows Lock Screen & Sign-In Support: Seamlessly controls Winlogon desktop sessions, dismisses lock screens, and sends Ctrl+Alt+Del to unlock remote PCs.
- Resilient Input Architecture: Thread-safe key state tracking, duplicate keypress suppression, and disconnect cleanup to completely eliminate stuck keys or phantom inputs.
- Security-First Hardening: Constant-time password validation, automatic IP brute-force lockouts, and zero cloud telemetry.

Built entirely with C#, .NET 8, and WPF. Check out the project on GitHub and download the self-contained Windows installer today!

#OpenSource #DotNet #CSharp #RemoteDesktop #SoftwareEngineering #SysAdmin #Networking #WindowsDev #DevCommunity

---

### Reddit

**Suggested Subreddits**:
- r/csharp
- r/dotnet
- r/programming
- r/sysadmin
- r/selfhosted

**Post Title**:
RemoteLAN v1.0.0 — An open-source, AnyDesk-style peer-to-peer remote desktop built with .NET 8, WPF, and DXGI (Zero Cloud Relay)

**Post Body**:
Hey everyone!

I built **RemoteLAN**, a high-performance LAN-only remote desktop tool, and we just hit our official **v1.0.0 release**!

### Why build this?
In many office, lab, or home network setups, you just want to quickly take control of another PC on your subnet without setting up third-party accounts, paying SaaS subscriptions, or bouncing display video frames off an external cloud relay server.

RemoteLAN provides a unified AnyDesk-style desktop experience: every PC runs the exact same client, automatically discovers nearby machines via UDP, and allows direct, high-throughput TCP socket connections between machines.

### Tech Stack & Architecture:
- **Framework**: C# / .NET 8 / WPF (Desktop GUI in clean Light Mode)
- **Capture Engine**: DirectX 11 DXGI Desktop Duplication (`Vortice.Direct3D11` / `Vortice.DXGI`) with GDI fallback for legacy compatibility.
- **Wire Protocol**: Custom lightweight framing (`MessageType` byte + big-endian length + JPEG-compressed frame / input payload).
- **Lock Screen & UAC**: Uses Windows desktop switching (`DesktopManager`) to attach to `Winlogon` and `sas.dll` / hardware key simulation to wake lock screens and allow remote login as Administrator.
- **Input Pipeline**: State-tracked input injection via Win32 `SendInput` with session isolation, automatic focus-loss release, and duplicate `KeyDown` suppression.
- **Security Hardening**: Constant-time credential checks (`CryptographicOperations.FixedTimeEquals`), automated brute-force IP rate limiting, and parameter-safe system power control (`ProcessStartInfo.ArgumentList`).

### Packaging & Installation:
Bundled with a standalone Inno Setup installer that includes the complete .NET 8 desktop runtime. It configures background Windows startup, system tray minimization, and single-instance activation.

The repository includes a comprehensive test suite (73 automated tests) and full OWASP security documentation (`SECURITY.md`).

Check out the code, read the architecture specs, or grab the Windows installer:
https://github.com/salmanasmat/RemoteLAN

Feedback, issue reports, and contributions are very welcome!

---

### X (Twitter)

RemoteLAN v1.0.0 is live! 🚀

A high-performance, LAN-only remote desktop tool for Windows built with .NET 8 & DirectX 11. Zero cloud relays, 60+ FPS streaming, lock-screen control, and AnyDesk-style auto-discovery.

Download the installer & explore the code:
https://github.com/salmanasmat/RemoteLAN
