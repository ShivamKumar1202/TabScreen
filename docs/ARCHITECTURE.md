# Architecture

TabScreen v0.1 is a mirror-mode screen streamer. This document explains the design, the
boundaries between components, and the decisions that matter when extending it.

## Data flow

```
 ┌──────────────────────────── Windows host ────────────────────────────┐
 │                                                                       │
 │  MonitorEnumerator ──> CaptureBackendSelector                         │
 │                             │  probes + picks                         │
 │                             ▼                                         │
 │                      IScreenCapture (DXGI or GDI)                     │
 │                             │  BGRA frame                             │
 │                             ▼                                         │
 │                      IFrameEncoder (JPEG) ──> JPEG bytes              │
 │                             │                                         │
 │                      StreamingServer                                  │
 │                        │ per client                                   │
 │                        ▼                                              │
 │                  ClientConnection  ── video pump ──> TCP ──┐          │
 │                        ▲                                   │          │
 │                        └── control pump <── TCP ───────────┼──────┐   │
 │                                    │                       │      │   │
 │                                    ▼                       │      │   │
 │                             IInputSink (SendInput)         │      │   │
 └───────────────────────────────────────────────────────────┼──────┼───┘
                                                             │      │
                                        ┌────────────────────┘      │
                                        ▼                           │
                              ┌──────────────── Android ────────────┴──┐
                              │  TabScreenClient                      │
                              │   read loop -> decode JPEG -> frames  │
                              │   writer     <- input gestures         │
                              │  ScreenView (aspect-fit + cursor)     │
                              └───────────────────────────────────────┘
```

The Windows host is the TCP **server**; the tablet is the client. Video and control share one
TCP connection using length-prefixed framing (see `protocol/README.md`).

## Why JPEG over H.264 (for v0.1)

The eventual product wants hardware H.264 for lower bandwidth. v0.1 deliberately does not.
The reference product's most common severe failure mode is a black screen when the hardware
encoder path misbehaves — exactly what the user experienced. JPEG has no such negotiation:

- No MFT enumeration, no codec feature levels, no GPU adapter coupling.
- Every Android device decodes JPEG via `BitmapFactory`.
- Performance at 720p–1080p / 15–30 fps is more than adequate for a mirror.

The encoder sits behind `IFrameEncoder`, so an H.264 implementation can be added and chosen
at runtime once it can be probed and validated the same way capture backends are. That is the
planned v0.2 work.

## Why two capture backends

- **DXGI Desktop Duplication** is the low-overhead path and reports only changed regions.
- **GDI BitBlt** is the universally compatible path. On this project's hybrid AMD laptop,
  Desktop Duplication returns `DXGI_ERROR_UNSUPPORTED`, and in some remote/streamed sessions
  it does too.

`CaptureBackendSelector` always probes a backend with a real frame grab before using it.
A backend that cannot produce a frame is rejected, not trusted. This is the structural reason
TabScreen cannot present a silently black stream.

## Component responsibilities

| Type | Single responsibility |
|------|-----------------------|
| `MonitorEnumerator` | List capturable displays |
| `IScreenCapture` / `GdiScreenCapture` / `DxgiScreenCapture` | Produce BGRA frames |
| `CaptureBackendSelector` | Probe and choose a working capture backend |
| `IFrameEncoder` / `JpegFrameEncoder` | Compress frames to a transport payload |
| `GdiPlusBootstrap` | One-time, crash-safe GDI+ initialization |
| `PacketWriter` / `PacketReader` | Encode/decode wire frames |
| `StreamingServer` | Own the listener, capture loop, lifecycle, events |
| `ClientConnection` | One client's video + control pumps and backpressure |
| `IInputSink` / `SendInputSink` | Translate normalized events into Windows input |
| `InputMapping` | Map tablet coordinates to monitor/desktop coordinates |
| `StreamMetrics` | Rolling fps/bitrate/rtt/dropped numbers |

Each of these can be replaced without touching the others, which is the practical payoff of
SOLID here: adding extend mode (a third `IScreenCapture` backed by an IddCx swap-chain), H.264
(a second `IFrameEncoder`), or USB transport (a transport adapter under `ClientConnection`)
does not require editing the rest.

## Notable engineering details

- **GDI+ initialization order.** On machines that also load Vortice/Windows.Win32 interop,
  the first GDI+ call being `GetImageEncoders` can fault inside
  `GdipGetImageEncodersSize`. `GdiPlusBootstrap` creates a throwaway bitmap first, which
  initializes the runtime cleanly. This was found and fixed by testing, not assumed.
- **Backpressure.** The video queue caps at two frames. If the tablet cannot keep up, frames
  are dropped rather than queued, so latency does not grow without bound.
- **Separate pumps.** Video writes and control reads run on independent tasks, so a slow
  frame write never delays input.
- **Input safety.** `SendInputSink` tracks button state and releases held buttons on
  disconnect, so a dropped connection cannot leave a mouse button stuck.
- **Coordinate mapping.** The client normalizes touches to 0..65535 over the *image* rect
  (excluding letterbox bars); the host maps that onto the selected monitor's rectangle, then
  SendInput maps it across the virtual desktop.

## Known limitations (v0.1)

- Mirror only. No extend/duplicate topology control yet (that needs the driver).
- One tablet at a time.
- No encryption or pairing; intended for trusted LAN / USB tethering only.
- Touch is forwarded as a single left-button pointer; multi-touch gestures and pen pressure
  are declared but not yet differentiated.
- No audio forwarding.
