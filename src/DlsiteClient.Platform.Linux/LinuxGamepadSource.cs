using System.Runtime.InteropServices;
using DlsiteClient.Platform;

namespace DlsiteClient.Platform.Linux;

public sealed class LinuxGamepadSource : IGamepadSource
{
    private const int O_RDONLY = 0;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;
    private const int Eintr = 4;
    private const int Eagain = 11;
    private const int Eio = 5;
    private const int EnoDevice = 19;
    private static readonly string[] DevicePaths = ["/dev/input/js0", "/dev/input/js1", "/dev/input/js2", "/dev/input/js3"];
    private readonly byte[] _packet = new byte[8];
    private int _fd = -1;
    private DateTimeOffset _nextProbe;
    private GamepadButtons _buttons;
    private float _stickX;
    private float _stickY;

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true, EntryPoint = "read")]
    private static extern nint Read(int fd, byte[] buffer, nuint count);
    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int Close(int fd);

    public bool TryPoll(out GamepadSnapshot snapshot)
    {
        snapshot = default;
        if (!OperatingSystem.IsLinux()) return false;
        if (_fd < 0)
        {
            if (DateTimeOffset.UtcNow < _nextProbe) return false;
            _nextProbe = DateTimeOffset.UtcNow.AddSeconds(2);
            foreach (var path in DevicePaths)
            {
                _fd = Open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
                if (_fd >= 0) break;
            }
            if (_fd < 0) return false;
        }

        while (true)
        {
            var read = Read(_fd, _packet, 8);
            if (read == 8)
            {
                ApplyPacket(_packet);
                continue;
            }
            var errno = Marshal.GetLastPInvokeError();
            if (read < 0 && errno == Eintr)
                continue;
            if (read < 0 && errno == Eagain)
            {
                snapshot = new(true, _buttons, _stickX, _stickY);
                return true;
            }
            if (read < 0 && errno is Eio or EnoDevice)
            {
                Disconnect();
                return false;
            }
            Disconnect();
            return false;
        }
    }

    private void ApplyPacket(byte[] packet)
    {
        var value = (short)(packet[4] | packet[5] << 8);
        var type = (byte)(packet[6] & ~0x80);
        var number = packet[7];
        if (type == 1)
        {
            var button = number switch
            {
                0 => GamepadButtons.A,
                1 => GamepadButtons.B,
                4 => GamepadButtons.LeftShoulder,
                5 => GamepadButtons.RightShoulder,
                _ => GamepadButtons.None
            };
            if (button != GamepadButtons.None)
                _buttons = value != 0 ? _buttons | button : _buttons & ~button;
        }
        else if (type == 2)
        {
            switch (number)
            {
                case 0: _stickX = Math.Clamp(value / 32767f, -1f, 1f); break;
                case 1: _stickY = Math.Clamp(-value / 32767f, -1f, 1f); break;
                case 6: SetAxisDirection(GamepadButtons.Left, GamepadButtons.Right, value); break;
                case 7: SetAxisDirection(GamepadButtons.Up, GamepadButtons.Down, value); break;
            }
        }
    }

    private void SetAxisDirection(GamepadButtons negative, GamepadButtons positive, short value)
    {
        _buttons &= ~(negative | positive);
        if (value < -16384) _buttons |= negative;
        else if (value > 16384) _buttons |= positive;
    }

    private void Disconnect()
    {
        if (_fd >= 0) Close(_fd);
        _fd = -1;
        _buttons = GamepadButtons.None;
        _stickX = _stickY = 0;
    }

    public void Dispose() => Disconnect();
}
