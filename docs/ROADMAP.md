# Roadmap

## v0.1 — Mirror mode (delivered)

- Windows WPF host: monitor selection, resolution, fps, capture backend, quality, port,
  privacy pause, live diagnostics, connection addresses (real LAN ranked first, host-only
  virtual adapters flagged so they are not mistaken for reachable addresses).
- Capture: DXGI desktop duplication with automatic, verified fallback to GDI.
- Encoding: JPEG (CPU), aspect-preserving downscale.
- Transport: TCP, length-prefixed protocol, per-client backpressure, serialized socket writes.
- Input: tap/drag as left-button pointer, two-finger scroll, stylus drawing.
- Android client: connect screen with remembered address, full-screen display, cursor
  overlay, and in-place display of the real failure reason instead of a silent bounce-back.
- Headless integration test proving video, audio format announcement, PCM flow, and text routing.

## v0.1.1 — Input and audio polish (delivered)

- **On-screen keyboard:** a Keyboard widget opens the tablet IME. Typed text is sent as a
  Unicode `TEXT` packet and typed on the PC with `KEYEVENTF_UNICODE`, so it does not depend
  on the PC's keyboard layout. Backspace becomes VK_BACK events; Enter submits.
- **One-finger scroll mode:** a toggle turns a one-finger vertical swipe into wheel scroll,
  for one-handed use. Two-finger scroll works in both modes.
- **Smooth scrolling:** fractional wheel accumulation carries sub-notch movement between
  events instead of rounding each one away, so scrolling no longer steps.
- **Modifier keys:** Ctrl/Shift/Alt/Win state is synced before each key, so shortcuts work.
- **Audio:** system audio captured with WASAPI loopback and streamed as 16-bit PCM
  (`AUDIO_FORMAT` + `AUDIO`), played back with `AudioTrack` on a dedicated thread. Capture
  runs only while a client is connected.
- **Toolbar moved to the top** so it is not hidden behind the tablet's system taskbar.
- **Clean disconnect handling:** when the host stops streaming, the tablet shows the reason
  briefly and returns to the connect screen instead of freezing on the last frame.

## v0.1.2 — Secure remote access (delivered)

- **SSH tunnel:** the tablet connects to the PC's OpenSSH Server and forwards the streaming
  port, so audio/video/input travel encrypted and authenticated. No port forwarding of the
  unencrypted stream port is needed.
- **Loopback-only host mode:** the streaming port binds to `127.0.0.1` and is unreachable
  from the network. Verified by test (loopback accepts, LAN address refuses).
- **Host-key pinning:** trust-on-first-use fingerprint check; a changed PC identity is
  refused rather than silently accepted.
- **Encrypted credential storage** on the tablet (Android Keystore) with remember-login.
- **Auto-listen + app-initiated reconnect:** the host listens on launch, so a dropped remote
  session is re-established from the tablet without anyone at the PC.

## v0.2 — Performance and extend mode

1. **H.264 hardware encoding** behind `IFrameEncoder`, selected only after a verified encode
   probe, with JPEG fallback retained. This is the path to lower bandwidth and higher fps.
2. **IddCx virtual monitor (extend mode).** The driver research in `future/iddcx-driver/`
   compiles; the milestone is a monitor that appears in Windows Display Settings and supports
   Extend/Duplicate/Show-only. Requires a signed driver install path (never test-signing).
3. **Adaptive quality:** reduce resolution/quality under frame delay rather than dropping
   silently.
4. **Audio/video sync** anchored to capture timestamps rather than arrival time, and **Opus**
   instead of raw PCM (roughly 20x less audio bandwidth).

## v0.3 — Transport and reach

1. **Relay-assisted remote access:** no port forwarding and no reachable SSH port. Both
   devices dial out to a relay that forwards ciphertext. See `docs/REMOTE-ACCESS.md`.
   This removes the last "the PC must be reachable" requirement that SSH still has.
2. **Device pairing:** a pinned device identity independent of the OS account, so the PC
   accepts a trusted tablet without relying on a Windows password, and a lost tablet can be
   revoked.
3. **USB transport** via Android Open Accessory (AOA) with a WinUSB INF; USB tethering as a
   no-driver fallback.
4. **Discovery:** mDNS/NSD so the tablet finds the PC without typing an address.
5. **Detached host process:** keep listening when the PC reboots (startup entry or service),
   so remote recovery survives a restart, not just a dropped connection.

## v0.4 — Input depth and polish

1. **Pen pressure and tilt** via a virtual HID digitizer (modeled on the open-source `vmulti`
   approach) for drawing-app compatibility; Windows Ink and Wintab.
2. **Configurable shortcut buttons** and clipboard text sync.
3. **Multi-touch gestures** (pinch-zoom, pan) and a zoomable view.
4. **Profiles**, saved devices, one-tap reconnect.
5. **Packaging:** MSI/MSIX installer with a signed driver; Play Store release build.

## Non-goals for now

- macOS/Linux hosts.
- Cloud telemetry. Diagnostics stay local unless explicitly approved.
