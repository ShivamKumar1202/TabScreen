using System.Runtime.InteropServices;
using TabScreen.Core.Protocol;

namespace TabScreen.Core.Input;

/// <summary>
/// Injects input into Windows using SendInput with absolute virtual-desktop
/// coordinates. Tracks button state so a disconnect mid-drag cannot leave a
/// button stuck down (see <see cref="ReleaseAll"/>).
/// </summary>
public sealed class SendInputSink : IInputSink, IDisposable
{
    private readonly InputMapping _mapping;
    private readonly object _gate = new();
    private bool _leftDown;
    private bool _rightDown;
    private bool _middleDown;
    private (int X, int Y) _lastPosition;
    private bool _hasPosition;
    private uint _heldModifiers;
    // Throttle: SendInput fails on every event while an elevated window has
    // focus, so report the first failure, then at most once every few seconds.
    private const int BlockedReportIntervalMs = 4000;
    private long _lastBlockedReportTicks;

    /// <summary>
    /// Raised when Windows refuses synthetic input, with a human-readable reason.
    /// This happens when a higher-integrity (elevated) window has focus: User
    /// Interface Privilege Isolation discards input from a non-elevated process.
    /// Without surfacing this, the tablet simply appears to stop working.
    /// </summary>
    public event Action<string>? InputBlocked;

    public SendInputSink(InputMapping mapping)
    {
        _mapping = mapping;
    }

    public void Handle(in InputEvent inputEvent)
    {
        lock (_gate)
        {
            switch (inputEvent.Kind)
            {
                case InputKind.PointerMove:
                    MoveTo(inputEvent.X, inputEvent.Y);
                    break;
                case InputKind.PointerDown:
                    MoveTo(inputEvent.X, inputEvent.Y);
                    ButtonDown(inputEvent.Button);
                    break;
                case InputKind.PointerUp:
                    MoveTo(inputEvent.X, inputEvent.Y);
                    ButtonUp(inputEvent.Button);
                    break;
                case InputKind.Scroll:
                    MoveTo(inputEvent.X, inputEvent.Y);
                    SendWheel(inputEvent.Wheel);
                    break;
                case InputKind.KeyDown:
                    SendKey((ushort)inputEvent.KeyCode, down: true, inputEvent.Modifiers);
                    break;
                case InputKind.KeyUp:
                    SendKey((ushort)inputEvent.KeyCode, down: false, inputEvent.Modifiers);
                    break;
            }
        }
    }

    /// <summary>Releases any held buttons and key state. Safe to call on disconnect.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_leftDown) EmitMouse(0, 0, 0, InputNative.MOUSEEVENTF_LEFTUP, false);
            if (_rightDown) EmitMouse(0, 0, 0, InputNative.MOUSEEVENTF_RIGHTUP, false);
            if (_middleDown) EmitMouse(0, 0, 0, InputNative.MOUSEEVENTF_MIDDLEUP, false);
            _leftDown = _rightDown = _middleDown = false;
            if (_heldModifiers != 0) SyncModifiers(0);
        }
    }

    private void MoveTo(int normX, int normY)
    {
        var (x, y) = _mapping.ToDesktop(normX, normY);
        _lastPosition = (x, y);
        _hasPosition = true;
        EmitMouse(x, y, 0, InputNative.MOUSEEVENTF_MOVE, absolute: true);
    }

    private void ButtonDown(PointerButton button)
    {
        switch (button)
        {
            case PointerButton.Left:
                _leftDown = true;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_LEFTDOWN, absolute: _hasPosition);
                break;
            case PointerButton.Right:
                _rightDown = true;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_RIGHTDOWN, absolute: _hasPosition);
                break;
            case PointerButton.Middle:
                _middleDown = true;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_MIDDLEDOWN, absolute: _hasPosition);
                break;
        }
    }

    private void ButtonUp(PointerButton button)
    {
        switch (button)
        {
            case PointerButton.Left:
                if (!_leftDown) return;
                _leftDown = false;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_LEFTUP, absolute: _hasPosition);
                break;
            case PointerButton.Right:
                if (!_rightDown) return;
                _rightDown = false;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_RIGHTUP, absolute: _hasPosition);
                break;
            case PointerButton.Middle:
                if (!_middleDown) return;
                _middleDown = false;
                EmitMouse(_lastPosition.X, _lastPosition.Y, 0, InputNative.MOUSEEVENTF_MIDDLEUP, absolute: _hasPosition);
                break;
        }
    }

    private void SendWheel(int wheel)
    {
        EmitMouse(_lastPosition.X, _lastPosition.Y, wheel, InputNative.MOUSEEVENTF_WHEEL, absolute: _hasPosition);
    }

    private void EmitMouse(int desktopX, int desktopY, int wheel, uint flags, bool absolute)
    {
        int vx = InputNative.GetSystemMetrics(InputNative.SM_XVIRTUALSCREEN);
        int vy = InputNative.GetSystemMetrics(InputNative.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, InputNative.GetSystemMetrics(InputNative.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, InputNative.GetSystemMetrics(InputNative.SM_CYVIRTUALSCREEN));

        var mi = new InputNative.MOUSEINPUT { mouseData = wheel, dwFlags = flags };
        if (absolute)
        {
            // SendInput absolute coordinates are 0..65535 across the virtual desktop.
            long nx = (long)Math.Round((desktopX - vx) * 65535.0 / Math.Max(1, vw - 1));
            long ny = (long)Math.Round((desktopY - vy) * 65535.0 / Math.Max(1, vh - 1));
            mi.dx = (int)Math.Clamp(nx, 0, 65535);
            mi.dy = (int)Math.Clamp(ny, 0, 65535);
            mi.dwFlags |= InputNative.MOUSEEVENTF_ABSOLUTE | InputNative.MOUSEEVENTF_VIRTUALDESK;
        }

        var inputs = new[] { new InputNative.INPUT { type = InputNative.INPUT_MOUSE, u = new InputNative.INPUTUNION { mi = mi } } };
        Emit(inputs);
    }

    private void SendKey(ushort vk, bool down, uint modifiers)
    {
        var inputs = new List<InputNative.INPUT>(2);
        if (down) SyncModifiers(modifiers);
        if (vk != 0)
        {
            var ki = new InputNative.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = down ? 0u : InputNative.KEYEVENTF_KEYUP,
            };
            inputs.Add(new InputNative.INPUT { type = InputNative.INPUT_KEYBOARD, u = new InputNative.INPUTUNION { ki = ki } });
        }
        if (inputs.Count > 0)
        {
            Emit(inputs.ToArray());
        }
    }

    /// <summary>
    /// Sends input and checks the result. SendInput returns the number of events
    /// successfully inserted; 0 means Windows discarded them, which happens when
    /// a higher-integrity window (Task Manager, UAC prompts, most admin tools)
    /// has focus. Reporting this turns a silent dead session into a visible,
    /// explainable state.
    /// </summary>
    private void Emit(InputNative.INPUT[] inputs)
    {
        uint sent = InputNative.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<InputNative.INPUT>());
        if (sent == inputs.Length) return;
        ReportBlocked();
    }

    private void ReportBlocked()
    {
        long now = Environment.TickCount64;
        if (now - _lastBlockedReportTicks < BlockedReportIntervalMs) return;
        _lastBlockedReportTicks = now;
        InputBlocked?.Invoke(DescribeBlockingWindow());
    }

    /// <summary>
    /// Names the window that is swallowing input, so the user is told what to do
    /// (close Task Manager, or run TabScreen as administrator).
    /// </summary>
    private static string DescribeBlockingWindow()
    {
        string window = "";
        try
        {
            var hwnd = InputNative.GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                var buffer = new char[256];
                int len = InputNative.GetWindowTextW(hwnd, buffer, buffer.Length);
                if (len > 0) window = new string(buffer, 0, len);
            }
        }
        catch { /* best effort */ }

        string name = string.IsNullOrWhiteSpace(window) ? "an elevated window" : $"\"{window}\"";
        return $"Input is blocked because {name} is running with administrator rights. " +
               "Windows does not let a normal app send input to an elevated window. " +
               "Close that window or leave it minimised, or run TabScreen as administrator.";
    }

    /// <summary>
    /// Presses/releases Shift, Ctrl and Alt so their state matches the
    /// <paramref name="modifiers"/> bitmask (bit0 shift, bit1 ctrl, bit2 alt,
    /// bit3 meta) before a key is injected. Without this, Ctrl+C from the
    /// tablet would arrive as a bare 'c'.
    /// </summary>
    private void SyncModifiers(uint modifiers)
    {
        (uint Bit, ushort Vk)[] map =
        {
            (1u, 0xA0), // VK_LSHIFT
            (2u, 0xA2), // VK_LCONTROL
            (4u, 0xA4), // VK_LMENU (Alt)
            (8u, 0x5B), // VK_LWIN
        };

        var inputs = new List<InputNative.INPUT>(4);
        foreach (var (bit, vk) in map)
        {
            bool want = (modifiers & bit) != 0;
            bool have = (_heldModifiers & bit) != 0;
            if (want == have) continue;
            var ki = new InputNative.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = want ? 0u : InputNative.KEYEVENTF_KEYUP,
            };
            inputs.Add(new InputNative.INPUT { type = InputNative.INPUT_KEYBOARD, u = new InputNative.INPUTUNION { ki = ki } });
            if (want) _heldModifiers |= bit; else _heldModifiers &= ~bit;
        }

        if (inputs.Count > 0)
        {
            Emit(inputs.ToArray());
        }
    }

    /// <summary>
    /// Types a Unicode string with KEYEVENTF_UNICODE, which inserts the exact
    /// characters regardless of the active keyboard layout. Surrogate pairs
    /// (emoji and other characters above U+FFFF) are emitted as two UTF-16 units.
    /// '\n' is sent as a real Enter key so it activates default buttons.
    /// </summary>
    public void HandleText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate)
        {
            foreach (char ch in text)
            {
                if (ch == '\n' || ch == '\r') { SendKey(0x0D, down: true, 0); SendKey(0x0D, down: false, 0); continue; }
                if (ch == '\t') { SendKey(0x09, down: true, 0); SendKey(0x09, down: false, 0); continue; }

                var down = new InputNative.INPUT
                {
                    type = InputNative.INPUT_KEYBOARD,
                    u = new InputNative.INPUTUNION
                    {
                        ki = new InputNative.KEYBDINPUT { wScan = ch, dwFlags = InputNative.KEYEVENTF_UNICODE },
                    },
                };
                var up = new InputNative.INPUT
                {
                    type = InputNative.INPUT_KEYBOARD,
                    u = new InputNative.INPUTUNION
                    {
                        ki = new InputNative.KEYBDINPUT { wScan = ch, dwFlags = InputNative.KEYEVENTF_UNICODE | InputNative.KEYEVENTF_KEYUP },
                    },
                };
                Emit(new[] { down, up });
            }
        }
    }

    public void Dispose() => ReleaseAll();
}
