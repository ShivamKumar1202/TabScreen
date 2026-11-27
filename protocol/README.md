# TabScreen wire protocol (v1)

TabScreen mirrors a Windows desktop to an Android tablet. The Android client connects to
the Windows host over TCP, receives JPEG frame packets, and sends back input events.

This document is the single source of truth for the byte layout. Both the C# host
(`src/windows/TabScreen.Core/Protocol`) and the Kotlin client
(`android/app/src/main/java/app/tabscreen/protocol`) implement it, and
`protocol/README.md` is kept in sync with those implementations.

## Transport

- TCP, IPv4, any local interface.
- **The host is the server.** It listens on a configurable port (default `1445`).
- The client dials in. For USB tethering or Wi-Fi, the client is given the host's address.
- Default port `1445` is chosen to avoid collisions with common services.

## Framing

Every message is a header followed by an optional payload:

```
offset size  field        notes
0      1     type         MessageType (see below)
1      1     flags        bit0 = payload is JPEG-encoded (video only)
2      4     length       payload length in bytes, little-endian uint32
6      N     payload      message body
```

All multi-byte integers are **little-endian**. The header is exactly 6 bytes.

Frames are sent as large as needed; the client must read the full `length` before
parsing. A single TCP connection carries video (host -> client) and input
(client -> host) simultaneously using this same framing.

## Message types

| id | name            | direction        | payload                          |
|----|-----------------|------------------|----------------------------------|
| 1  | `HELLO`         | client -> host   | `Hello`                          |
| 2  | `HELLO_ACK`     | host -> client   | `HelloAck`                       |
| 3  | `FRAME`         | host -> client   | JPEG bytes                       |
| 4  | `INPUT`         | client -> host   | `InputEvent`                     |
| 5  | `PING`          | either           | 8-byte client timestamp (us)     |
| 6  | `PONG`          | either           | 8-byte echoed timestamp (us)     |
| 7  | `STATUS`        | host -> client   | `Status`                         |
| 8  | `REQUEST_KEYFRAME` | client -> host | empty                            |
| 9  | `DISCONNECT`    | either           | UTF-8 reason string              |
| 10 | `AUDIO`         | host -> client   | PCM bytes (format from `AUDIO_FORMAT`) |
| 11 | `AUDIO_FORMAT`  | host -> client   | `AudioFormat`                    |
| 12 | `TEXT`          | client -> host   | UTF-8 text run from soft keyboard |

## Payload layouts

### `Hello` (client -> host)

```
u8   protocolMajor    = 1
u8   protocolMinor    = 0
u16  nameLength
utf8 name[nameLength]
u32  deviceWidth      native tablet pixels
u32  deviceHeight
u8   capabilities     bit0 touch, bit1 pen
```

### `HelloAck` (host -> client)

```
u8   protocolMajor
u8   protocolMinor
u16  nameLength
utf8 hostName[nameLength]
u32  frameWidth
u32  frameHeight
u32  targetFps
u16  encoderNameLength
utf8 encoderName[encoderNameLength]
```

### `FRAME` (host -> client)

Payload is the raw JPEG image. `flags` bit0 is set. Dimensions must match the most
recent `HelloAck` (or a `STATUS` update after a resolution change).

### `InputEvent` (client -> host)

```
u8   kind              0 pointerMove, 1 pointerDown, 2 pointerUp,
                       3 scroll, 4 keyDown, 5 keyUp
u8   button            0 none, 1 left, 2 right, 3 middle (for down/up)
u16  reserved
u32  x                 normalized 0..65535 in the letterboxed image
u32  y                 normalized 0..65535
i32  wheel              +/-120 units * notches
u32  keyCode           virtual-key code (Windows VK_*) for key events
u32  modifiers         bit0 shift, bit1 ctrl, bit2 alt, bit3 meta
u32  pointerId         multi-touch id
```

The `InputEvent` payload is exactly **28 bytes**.

The host maps normalized coordinates onto the target monitor rectangle,
clamping to the image and ignoring letterbox margins.

### `Status` (host -> client)

```
u8   state            0 idle, 1 streaming, 2 paused, 3 failed
u16  messageLength
utf8 message[messageLength]
u32  actualFps
u32  bitrateKbps
u32  droppedFrames
u32  roundTripMs
```

### `PING` / `PONG`

8-byte `int64` little-endian microsecond timestamp. The peer echoes it verbatim;
the sender computes round-trip time from the difference.

### `TEXT` (client -> host)

Payload is a UTF-8 string typed on the tablet's soft keyboard. It is a separate
message rather than an `InputEvent` because it is variable-length. The host types
it with Unicode `SendInput`, so the result does not depend on the PC's keyboard
layout. Deletions are not expressible as text; the client sends a `KEY_DOWN`/`KEY_UP`
`InputEvent` with `keyCode = 0x08` (VK_BACK) instead.

### `AUDIO_FORMAT` (host -> client)

```
u32  sampleRate       e.g. 48000
u32  channels         1 or 2
u32  bitsPerSample    always 16 (the host converts)
```

Sent once per connection, before the first `AUDIO` packet. The client uses it to
build an `AudioTrack`; a format it cannot play is simply not played, and video
continues.

### `AUDIO` (host -> client)

Raw interleaved 16-bit little-endian PCM in exactly the format announced by
`AUDIO_FORMAT`. Captured from the PC's system audio via WASAPI loopback, so it is
whatever the speakers are playing. Packets are sent on a dedicated pump with a
shallow queue: under congestion the oldest audio is dropped, because audio that
lags the video is worse than audio that briefly gaps.

## Design rules

- **Never crash the stream on a bad input packet.** Validate lengths, ignore and
  continue; log at debug level.
- **Backpressure:** the host drops frames rather than queueing unboundedly. The
  client's decode is the natural rate limit.
- **No encryption in v1.** TabScreen v1 is intended for trusted local networks and
  USB tethering. Pairing and authenticated encryption are v2 scope (see
  `docs/ROADMAP.md`).
- **Progress over cleverness:** JPEG keeps the pipeline GPU-independent, which is
  deliberate — see the "why not H.264 yet" note in `docs/ARCHITECTURE.md`.
