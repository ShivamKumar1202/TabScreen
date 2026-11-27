# TabScreen: requirements and feature status

A running record of everything requested and where it stands. Status values:

- **Done** — built and verified (by test or on the device).
- **Built** — implemented and compiles; not yet exercised on real hardware.
- **Pending** — agreed, not started.
- **Deferred** — explicitly postponed by the user.

Last updated: 2026-11-20.

## Core streaming

| # | Requirement | Status | Notes |
|---|---|---|---|
| 1 | Windows host captures and streams the screen | Done | DXGI with verified GDI fallback. |
| 2 | Android client displays the stream full-screen | Done | Aspect-fit with letterboxing. |
| 3 | Works over the local network | Done | Verified on the user's tablet. |
| 4 | Smooth video playback (incl. video/movies) | Done | Confirmed by user. |
| 5 | Several capture resolutions, frame rates, quality | Done | Selectable in host UI. |
| 6 | Live diagnostics (fps, bitrate, round trip, dropped) | Done | In the host sidebar. |

## Input

| # | Requirement | Status | Notes |
|---|---|---|---|
| 7 | Tap = left click; drag = pointer move | Done | Confirmed by user. |
| 8 | Stylus drawing, responsive | Done | Confirmed by user (MS Paint). |
| 9 | Two-finger scroll | Done | |
| 10 | Smooth (non-stepped) scrolling | Done | Fractional wheel accumulation. |
| 11 | Scroll direction: drag-content semantics | Done | Inverted to follow the finger. |
| 12 | One-finger scroll mode (toggle) | Done | |
| 13 | On-screen keyboard for typing | Done | Sends Unicode text; backspace works. |
| 14 | Normal keyboard, not the restricted "secure" one | Done | inputType no longer forces secure mode; clipboard/floating keyboards work. |
| 15 | Ability to choose a keyboard | Done | Keyboard picker button in the top bar. |
| 16 | Modifier keys (Ctrl/Shift/Alt/Win) for shortcuts | Built | Implemented; not yet exercised end to end. |
| 17 | Pen pressure and tilt | Pending | Needs a virtual HID digitizer (v0.4). |

## UI (Android client)

| # | Requirement | Status | Notes |
|---|---|---|---|
| 18 | Tools/FPS/status in a single row | Done | One floating pill. |
| 19 | Bar does not cover content | Done | `wrap_content` pill, sized to its own contents; grows as controls are added. |
| 20 | Bar auto-hides after a few seconds | Done | 4 s idle, then slides up. |
| 21 | Reveal the bar on demand | Done | Draggable ball toggles it; no top-edge swipe (that pulled down the Android notification shade). |
| 22 | Keep bar reachable from the taskbar | Done | Anchored top-centre, away from the system taskbar. |
| 23 | No UI on top of the stream when idle | Done | Only the small ball remains, and it can be parked anywhere. |
| 55 | Draggable floating button so it never blocks content | Done | Drags anywhere in bounds; position remembered between launches. |
| 56 | Rounded corners on all four sides | Done | Pill shape, 22dp radius. |
| 57 | Toolbar width driven by content, not fixed | Done | `wrap_content`, top-centre. |

## Reliability and behaviour

| # | Requirement | Status | Notes |
|---|---|---|---|
| 24 | App does not auto-start streaming on launch | Done | First session always needs a click. |
| 25 | Resume listening for remote reconnect if it *was* streaming at close | Done | Toggleable; never on a fresh install. |
| 26 | Host "Stop streaming" returns tablet to connect screen | Done | Shows reason 1.2 s, then returns. |
| 27 | Real failure reason shown instead of silent bounce | Done | |
| 28 | Input keeps working while higher-integrity windows are open | Explained | Windows blocks synthetic input to elevated windows (UIPI). Symptom now diagnosed and named, not silent. True fix requires elevation or a signed driver. |
| 29 | Clear message when input is blocked | Done | Names the blocking window (e.g. Task Manager). |
| 58 | Reconnect after leaving and returning to the app | Done | Root cause was a host gate held for the whole session; a silent client blocked every new one. Now an atomic swap plus a 12 s liveness watchdog. Verified with a probe that failed before the fix. |
| 59 | Return from background does not leave a frozen frame | Done | Client detects 6 s of no frames (only while foreground, and only after the first frame), reports "Connection lost", and reconnects on resume. |
| 60 | Tell the host explicitly on exit | Done | Sends a Disconnect packet in `onDestroy` so the host frees the socket at once. |
| 61 | Host UI returns to "None connected" when a client vanishes | Done | Disconnect event now fires (was silently skipped by reading the endpoint after closing the socket). |
| 62 | A live idle session must never drop itself | Done | Fixed a self-inflicted regression: `onResume` ran before HelloAck and reconnected on every launch, producing "Replaced by a newer connection". Reconnect now requires an explicit lost-link signal. |
| 63 | Replaced client gets a readable reason | Done | Disconnect packet is written before the connection is cancelled (cancelling first truncated it). |
| 64 | Regression test for takeover + idle | Done | `CheckReconnectAndIdle` in the integration suite: a second client takes over, the survivor idles and must keep streaming. |
| 65 | A live idle session must never disconnect itself | Done | Two design faults fixed: the client watched the *frame* rate (Wi-Fi silence and slow decode looked like death), and the host sent **no traffic at all** when no new frame existed. The heartbeat is now independent of frames; liveness counts any byte and needs 30 s of true silence. Verified: 60 s idle soak, 0 disconnects. |
| 66 | Locking the screen or switching apps must not drop the session | Done | The tablet now tells the host when it is hidden (`CLIENT_VISIBILITY`), so the host stops encoding frames nobody reads and does not treat the silence as failure. Returning resets the liveness baseline. Verified: hidden 40 s with zero traffic → connection held; frames resumed in under a second. |
| 67 | Video must not lag behind input | Done | Root cause was over-subscription: 1920/45 fps/q85 is ~11 Mbps and ~30 ms encode per frame, more than the link and CPU could carry, so TCP buffered and frames arrived late. Fixed with frame pacing, congestion-driven quality, and a heartbeat moved off the encode path. |
| 68 | Show the cost of quality settings up front | Done | Host UI shows estimated Mbps *and* the fps this PC can actually encode at that size, with a one-click "Recommended" preset (1600×900/30/q70 — measured 29.6 fps). |
| 69 | Adapt quality instead of accumulating delay | Done | When a frame write exceeds the frame budget, quality steps down (measured 85→40 under a slow consumer) and recovers when the link is healthy. Frames are dropped rather than queued. |

## Audio

| # | Requirement | Status | Notes |
|---|---|---|---|
| 30 | Tablet plays the PC's audio | Done | WASAPI loopback, 16-bit PCM, AudioTrack. |
| 31 | Audio only captured while a client is connected | Done | Privacy and CPU. |
| 32 | Audio/video sync by timestamp | Pending | Currently arrival-ordered. v0.2. |
| 33 | Opus instead of raw PCM (bandwidth) | Pending | v0.2. |

## Connection and security

| # | Requirement | Status | Notes |
|---|---|---|---|
| 34 | Connect over the internet, not just LAN | Done (SSH) | SSH tunnel; needs a reachable SSH port (or Tailscale). |
| 35 | Minimum requirement: just internet, no port forwarding | Partial | SSH needs a reachable port or a mesh VPN; a relay that needs neither is v0.3. |
| 36 | Keep the laptop secure | Done | Loopback-only host; only SSH exposed; verified port is refused on LAN. |
| 37 | One-time login, then automatic | Done | Encrypted credential storage, remember-login. |
| 38 | Reject an impostor PC (MITM) | Done | TOFU host-key pinning; changed key is refused. |
| 39 | App can initiate the connection (so a dropped session is recoverable) | Done | Tablet dials in; host auto-listens when configured. |
| 40 | Accept only trusted devices | Partial | Currently trusts valid OS SSH credentials. Device pairing independent of the OS account is v0.3. |
| 41 | Survive a PC reboot without anyone present | Pending | Needs a startup entry or service; deliberately a deployment choice. |
| 42 | USB transport (AOA) | Pending | v0.3. |
| 43 | Automatic discovery (mDNS) | Pending | v0.3. |

## Settings

| # | Requirement | Status | Notes |
|---|---|---|---|
| 44 | Persist all host options between launches | Done | `TabScreen.settings.json`; round-trip verified. |
| 45 | Remember the SSH mode / security options | Done | Included in persistence. |

## Display modes

| # | Requirement | Status | Notes |
|---|---|---|---|
| 46 | Extend mode (second virtual monitor) | Deferred | User wants it, but after security/remote. IddCx research in `future/iddcx-driver/`. |
| 47 | Mirror mode | Done | Current mode. |

## Deferred / future

| # | Item | Status |
|---|---|---|
| 48 | Further UI changes | Pending (user will iterate) |
| 49 | H.264 hardware encoding | Pending (v0.2) |
| 50 | Adaptive quality under congestion | Pending (v0.2) |
| 51 | Relay-based remote access (no reachable port) | Pending (v0.3) |
| 52 | Clipboard text sync, shortcut buttons | Pending (v0.4) |
| 53 | macOS/Linux hosts | Out of scope |
| 54 | Cloud telemetry | Out of scope |

## Known limitations to keep in mind

- **UIPI / elevated windows:** a non-elevated TabScreen cannot inject input into an
  elevated window (Task Manager, UAC prompts, many admin tools). This is a Windows
  security boundary, not a bug. The app now *detects and explains* it rather than
  appearing frozen. Running TabScreen as administrator is the practical workaround;
  the architectural fix is a signed virtual-HID driver, which is a larger project.
- **PC reboot:** remote reconnection survives a dropped link but not a reboot until the
  host runs at startup.
- **SSH reachability:** SSH is secure but still needs the PC to be reachable (a forwarded
  port, or a mesh VPN such as Tailscale). The relay in v0.3 removes that last constraint.
