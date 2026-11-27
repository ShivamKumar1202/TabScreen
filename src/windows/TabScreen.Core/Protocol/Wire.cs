namespace TabScreen.Core.Protocol;

/// <summary>Wire message identifiers. Must match protocol/README.md and the Android client.</summary>
public enum MessageType : byte
{
    Hello = 1,
    HelloAck = 2,
    Frame = 3,
    Input = 4,
    Ping = 5,
    Pong = 6,
    Status = 7,
    RequestKeyframe = 8,
    Disconnect = 9,
    Audio = 10,
    AudioFormat = 11,
    Text = 12,
    /// <summary>Client -> host: the tablet's screen is off or the app is backgrounded.</summary>
    ClientVisibility = 13,
}

/// <summary>Fixed framing constants for the TabScreen v1 wire protocol.</summary>
public static class Wire
{
    public const byte ProtocolMajor = 1;
    public const byte ProtocolMinor = 0;
    public const int HeaderSize = 6;
    public const byte FlagJpeg = 0x01;
    public const int DefaultPort = 1445;
}

/// <summary>A parsed protocol header: type, flags and declared payload length.</summary>
public readonly record struct PacketHeader(MessageType Type, byte Flags, int Length);

/// <summary>Input event kinds (mirrors Android InputEvent.kind).</summary>
public enum InputKind : byte
{
    PointerMove = 0,
    PointerDown = 1,
    PointerUp = 2,
    Scroll = 3,
    KeyDown = 4,
    KeyUp = 5,
}

public enum PointerButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
}

public enum SessionState : byte
{
    Idle = 0,
    Streaming = 1,
    Paused = 2,
    Failed = 3,
}
