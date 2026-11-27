# TabScreen

Use your Android tablet as a second screen for a Windows PC — over your local network, or
securely over the internet through an SSH tunnel.

TabScreen has two halves that work together:

- **Windows host**: captures this PC's screen and audio and streams them.
- **Android app**: shows the screen full-screen, plays the audio, and sends your touch,
  stylus and keyboard input back to the PC.

This is **mirror mode**. A true Windows "extend" virtual monitor (an IddCx driver) is a later
milestone; see [docs/ROADMAP.md](docs/ROADMAP.md).

## Features

- **Video** captured with DXGI Desktop Duplication, with a verified automatic fallback to GDI.
- **Audio** from the PC's system output (WASAPI loopback), no virtual cable needed.
- **Input**: tap as left click, drag as pointer move, one- or two-finger scroll,
  Ctrl/Shift/Alt shortcuts, and a soft keyboard that types real Unicode into the PC.
- **Works over Wi-Fi**, paced and congestion-aware so the picture stays in step with your
  input instead of drifting seconds behind.
- **Secure remote access** through an SSH tunnel with pinned host keys, so only SSH is ever
  exposed and the stream port stays unreachable from the network.
- **Honest diagnostics**: live fps, bitrate, round-trip time, dropped frames, current
  encoder quality, and an up-front estimate of the bandwidth and frame rate your chosen
  settings will actually achieve on this machine.

## Why JPEG rather than H.264 (for now)

JPEG needs no GPU, so the display cannot come up black because a hardware-encoder path
silently failed. The trade-off is CPU cost: on a typical laptop 1920×1080 encodes in about
29 ms per frame, which caps the frame rate near 33 fps regardless of network. The encoder sits
behind `IFrameEncoder`, so hardware H.264 can be added — see
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Quick start

### 1. Run the Windows host

Requires the .NET 9 Desktop Runtime. Then:

1. Pick your monitor, resolution and frame rate. Press **Recommended** for a profile that
   Wi-Fi carries comfortably (1600×900 at 30 fps).
2. Click **Start streaming**.
3. Note the address shown under **ADDRESSES**, e.g. `192.168.1.20:1445`.

Allow TabScreen through Windows Firewall if prompted (private networks).

### 2. Run the Android app

Install the APK, open it, choose **Local network** or **Secure (SSH)**, enter the details and
tap **Connect**.

- **Tap** = left click; **drag** = move the pointer.
- **One- or two-finger swipe** = scroll (the one-finger mode is a toggle in the toolbar).
- The floating ball shows and hides the toolbar and can be dragged anywhere on screen.
- The **Keyboard** button opens your tablet's own keyboard and types into the PC.

For internet access, see [docs/REMOTE-ACCESS.md](docs/REMOTE-ACCESS.md).

## Building from source

Prerequisites: .NET SDK 9, JDK 21, Android SDK with build-tools 36.

```bash
# Windows host
dotnet build TabScreen.sln
dotnet publish src/windows/TabScreen.Host/TabScreen.Host.csproj -c Release -r win-x64 \
  --self-contained false -p:PublishSingleFile=true -o dist/windows

# Android app
cd android
./gradlew assembleDebug
# -> app/build/outputs/apk/debug/app-debug.apk
```

### Verifying the pipeline without a tablet

The Android emulator needs a hardware hypervisor. When you cannot boot it, run the headless
integration test, which exercises the real server, wire protocol, JPEG encoding, capture,
audio, text input and the reconnect path over TCP:

```bash
dotnet run --project test/windows/TabScreen.IntegrationTests/TabScreen.IntegrationTests.csproj
```

It prints PASS/FAIL for the handshake, frame decoding, audio format, input routing, a client
takeover, and an idle session that must not be disconnected.

## Project layout

```
src/windows/TabScreen.Core/     Shared host engine
  Capture/                      IScreenCapture, GDI + DXGI backends, selector
  Encoding/                     IFrameEncoder, JPEG encoder, GDI+ bootstrap
  Audio/                        WASAPI loopback capture
  Protocol/                     Wire format, packet reader/writer
  Input/                        SendInput sink, coordinate mapping
  Session/                      StreamingServer, ClientConnection
  Diagnostics/                  StreamMetrics
src/windows/TabScreen.Host/     WPF control panel
android/                        Kotlin Android client (incl. SSH tunnel)
protocol/README.md              Byte-level wire protocol (source of truth)
docs/                           Architecture, roadmap, requirements, remote access
future/iddcx-driver/            Preserved IddCx research for extend mode
test/windows/                   Headless integration test
```

## Design principles

- **Interface-driven.** Capture and encoding are interfaces (`IScreenCapture`,
  `IFrameEncoder`) with swap-in implementations, so adding H.264 or the IddCx virtual monitor
  does not disturb the session or UI.
- **No data is never a failure.** The heartbeat is independent of screen content, and dead
  peers are detected at the OS level, so a quiet screen or a locked tablet never drops a
  healthy session.
- **Never send faster than the link allows.** Capture is paced to the target frame rate and
  quality adapts under congestion, because a streamer that queues stale frames is worse than
  one that drops them.
- **Fail visibly, recover silently.** Bad input packets are ignored, not fatal. A failed
  capture backend is probed out before a session starts.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the reasoning,
[docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) for the full feature status, and
[docs/ROADMAP.md](docs/ROADMAP.md) for what comes next.

