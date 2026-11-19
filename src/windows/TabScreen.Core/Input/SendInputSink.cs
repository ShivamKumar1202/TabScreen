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
                    SendKey((ushort)inputEvent.KeyCode, down: true);
                    break;
                case InputKind.KeyUp:
                    SendKey((ushort)inputEvent.KeyCode, down: false);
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
        InputNative.SendInput(1, inputs, Marshal.SizeOf<InputNative.INPUT>());
    }

    private static void SendKey(ushort vk, bool down)
    {
        var ki = new InputNative.KEYBDINPUT
        {
            wVk = vk,
            dwFlags = down ? 0u : InputNative.KEYEVENTF_KEYUP,
        };
        var inputs = new[] { new InputNative.INPUT { type = InputNative.INPUT_KEYBOARD, u = new InputNative.INPUTUNION { ki = ki } } };
        InputNative.SendInput(1, inputs, Marshal.SizeOf<InputNative.INPUT>());
    }

    public void Dispose() => ReleaseAll();
}
