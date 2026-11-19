# TabScreen

Use your Android tablet as a second screen for a Windows PC over your local network.

TabScreen has two halves that work together:

- **Windows host** (`dist/windows/TabScreen.exe`): captures this PC's screen and streams it.
- **Android app** (`dist/tabscreen-android-debug.apk`): shows the screen full-screen and sends your touches back to the PC.

This is **v0.1 — mirror mode**. The tablet mirrors an existing desktop. A true Windows
"extend" virtual monitor (the IddCx driver) is the next milestone; see [docs/ROADMAP.md](docs/ROADMAP.md).

## Why mirror mode first

The commercial product this was inspired by could show a blank screen when its hardware
encoder failed. TabScreen v0.1 avoids that entire class of failure by design:

1. **GPU-independent streaming.** Frames are captured with GDI and encoded as JPEG on the
   CPU. There is no hardware-encoder negotiation to go wrong, so the display cannot come
   up black because a GPU path silently failed.
2. **Verified backends.** Where a faster DXGI capture path is available it is used, but only
   after a real frame grab succeeds. If it cannot produce a frame, TabScreen falls back to
   GDI automatically. You should never have to guess.
3. **Honest diagnostics.** The host shows live fps, bitrate, round-trip time and dropped
   frames so you can see what the pipeline is actually doing.

## Quick start

### 1. Run the Windows host

Double-click `dist/windows/TabScreen.exe` (requires the .NET 9 Desktop Runtime, which is
already installed if you built this repo). Then:

1. Pick your monitor, resolution and frame rate.
2. Click **Start streaming**.
3. Note the address shown under **ADDRESSES**, e.g. `192.168.1.20:1445`.

Allow TabScreen through Windows Firewall if prompted (private networks).

### 2. Run the Android app

Install `dist/tabscreen-android-debug.apk` on the tablet, open it, enter the PC address and
port, and tap **Connect**. The PC screen appears full-screen.

- **Tap** = left click at that point.
- **Drag** = move the pointer.
- **Two-finger swipe** = scroll wheel.
- The small arrow drawn on the tablet shows where the remote pointer is.

The PC and tablet must be on the same network. If you are on a corporate or guest network
that isolates clients, the two may not see each other.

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

The Android emulator needs a hardware hypervisor. If you cannot boot it, run the headless
integration test, which exercises the real server, wire protocol, JPEG encoding, capture and
input path over TCP:

```bash
dotnet run --project test/windows/TabScreen.IntegrationTests/TabScreen.IntegrationTests.csproj
```

It prints PASS/FAIL for the handshake, frame decoding, dimensions and shutdown.

## Project layout

```
src/windows/TabScreen.Core/     Shared host engine
  Capture/                      IScreenCapture, GDI + DXGI backends, selector
  Encoding/                     IFrameEncoder, JPEG encoder, GDI+ bootstrap
  Protocol/                     Wire format, packet reader/writer
  Input/                        SendInput sink, coordinate mapping
  Session/                      StreamingServer, ClientConnection
  Diagnostics/                  StreamMetrics
src/windows/TabScreen.Host/     WPF control panel
android/                        Kotlin Android client
protocol/README.md              Byte-level wire protocol (source of truth)
docs/                           Architecture and roadmap
future/iddcx-driver/            Preserved IddCx research for extend mode
test/windows/                   Headless integration test
```

## Design principles

- **Interface-driven.** Capture and encoding are interfaces (`IScreenCapture`,
  `IFrameEncoder`) with swap-in implementations, so adding H.264 or the IddCx virtual monitor
  does not disturb the session or UI.
- **Fail visibly, recover silently.** Bad input packets are ignored, not fatal. A failed
  capture backend is probed out before a session starts.
- **Small, single-responsibility types.** The server, per-client connection, encoder, capture
  backend and input sink each own one concern.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the reasoning and
[docs/ROADMAP.md](docs/ROADMAP.md) for what comes next.
