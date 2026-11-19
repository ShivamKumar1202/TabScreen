# Roadmap

## v0.1 — Mirror mode (current)

Delivered and testable:

- Windows WPF host: monitor selection, resolution, fps, capture backend, quality, port,
  privacy pause, live diagnostics, connection addresses.
- Capture: DXGI desktop duplication with automatic, verified fallback to GDI.
- Encoding: JPEG (CPU), aspect-preserving downscale.
- Transport: TCP, length-prefixed protocol, per-client backpressure.
- Input: tap/drag as left-button pointer, two-finger swipe as wheel.
- Android client: connect screen with remembered address, full-screen display, cursor
  overlay, automatic reconnect-to-connect-screen on failure.
- Headless integration test proving the end-to-end path.

## v0.2 — Performance and extend mode

1. **H.264 hardware encoding** behind `IFrameEncoder`, selected only after a verified encode
   probe, with JPEG fallback retained. This is the path to lower bandwidth and higher fps.
2. **IddCx virtual monitor (extend mode).** The driver research in `future/iddcx-driver/`
   compiles; the milestone is a monitor that appears in Windows Display Settings and supports
   Extend/Duplicate/Show-only. Requires a signed driver install path (never test-signing).
3. **Adaptive quality:** reduce resolution/quality under frame delay rather than dropping
   silently.

## v0.3 — Transport and trust

1. **USB transport** via Android Open Accessory (AOA) with a WinUSB INF — the approach the
   reference product uses. USB tethering as a no-driver fallback.
2. **Discovery:** mDNS/NSD so the tablet finds the PC instead of manual IP entry.
3. **Pairing and encryption:** authenticated session keys over the control channel; do not
   trust a device merely because it shares a LAN.

## v0.4 — Input depth and polish

1. **Pen pressure and tilt** via a virtual HID digitizer (modeled on the open-source `vmulti`
   approach) for drawing-app compatibility; Windows Ink and Wintab.
2. **Keyboard forwarding** and configurable shortcut buttons.
3. **Multi-touch gestures** (pinch-zoom, pan) and a zoomable view.
4. **Profiles**, saved devices, one-tap reconnect.
5. **Packaging:** MSI/MSIX installer with signed driver; Play Store release build.

## Non-goals for now

- Audio forwarding (not requested; adds codec and sync complexity).
- macOS/Linux hosts.
- Cloud telemetry. Diagnostics stay local unless explicitly approved.
