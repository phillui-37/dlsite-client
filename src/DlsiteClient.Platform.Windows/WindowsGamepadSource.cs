using System.Runtime.InteropServices;
using DlsiteClient.Platform;

namespace DlsiteClient.Platform.Windows;

public sealed class WindowsGamepadSource : IGamepadSource
{
    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint PacketNumber;
        public Gamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Gamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint userIndex, out State state);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetStateLegacy(uint userIndex, out State state);

    private bool _useLegacy;
    private bool _unavailable;

    public bool TryPoll(out GamepadSnapshot snapshot)
    {
        snapshot = default;
        if (!OperatingSystem.IsWindows() || _unavailable) return false;
        try
        {
            for (uint index = 0; index < 4; index++)
            {
                var result = _useLegacy
                    ? XInputGetStateLegacy(index, out var state)
                    : XInputGetState(index, out state);
                if (result != 0) continue;
                var buttons = (GamepadButtons)0;
                var raw = state.Gamepad.Buttons;
                if ((raw & 0x0001) != 0) buttons |= GamepadButtons.Up;
                if ((raw & 0x0002) != 0) buttons |= GamepadButtons.Down;
                if ((raw & 0x0004) != 0) buttons |= GamepadButtons.Left;
                if ((raw & 0x0008) != 0) buttons |= GamepadButtons.Right;
                if ((raw & 0x0100) != 0) buttons |= GamepadButtons.LeftShoulder;
                if ((raw & 0x0200) != 0) buttons |= GamepadButtons.RightShoulder;
                if ((raw & 0x1000) != 0) buttons |= GamepadButtons.A;
                if ((raw & 0x2000) != 0) buttons |= GamepadButtons.B;
                snapshot = new(true, buttons,
                    Math.Clamp(state.Gamepad.ThumbLX / 32767f, -1f, 1f),
                    Math.Clamp(state.Gamepad.ThumbLY / 32767f, -1f, 1f));
                return true;
            }
            return false;
        }
        catch (DllNotFoundException) when (!_useLegacy)
        {
            _useLegacy = true;
            return TryPoll(out snapshot);
        }
        catch (EntryPointNotFoundException) when (!_useLegacy)
        {
            _useLegacy = true;
            return TryPoll(out snapshot);
        }
        catch (DllNotFoundException) { _unavailable = true; return false; }
        catch (EntryPointNotFoundException) { _unavailable = true; return false; }
    }

    public void Dispose() { }
}
