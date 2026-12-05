using DlsiteClient.Platform;

namespace DlsiteClient.Core.Services;

public sealed class GamepadActionTranslator(TimeProvider? timeProvider = null)
{
    public const float StickDeadzone = 0.5f;
    public static readonly TimeSpan InitialRepeatDelay = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(120);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private GamepadAction? _heldDirection;
    private long _heldSince;
    private long _lastRepeat;
    private GamepadButtons _prevButtons;
    private bool _requireNeutral;

    public void Reset(bool requireNeutral = true)
    {
        _heldDirection = null;
        _heldSince = _lastRepeat = 0;
        _prevButtons = GamepadButtons.None;
        _requireNeutral = requireNeutral;
    }

    public IReadOnlyList<GamepadAction> Update(GamepadSnapshot snapshot)
    {
        if (!snapshot.Connected) { Reset(); return []; }
        var direction = GetDirection(snapshot);
        var active = snapshot.Buttons & (GamepadButtons.A | GamepadButtons.B | GamepadButtons.LeftShoulder | GamepadButtons.RightShoulder);
        if (_requireNeutral)
        {
            if (direction is not null || active != GamepadButtons.None) return [];
            _requireNeutral = false;
            _prevButtons = GamepadButtons.None;
            return [];
        }
        var actions = new List<GamepadAction>(5);
        Edge(GamepadButtons.A, GamepadAction.Confirm);
        Edge(GamepadButtons.B, GamepadAction.Cancel);
        Edge(GamepadButtons.LeftShoulder, GamepadAction.PrevTab);
        Edge(GamepadButtons.RightShoulder, GamepadAction.NextTab);
        var now = _timeProvider.GetTimestamp();
        if (direction != _heldDirection)
        {
            _heldDirection = direction;
            if (direction is { } initial)
            {
                actions.Add(initial);
                _heldSince = _lastRepeat = now;
            }
        }
        else if (direction is not null
            && _timeProvider.GetElapsedTime(_heldSince, now) >= InitialRepeatDelay
            && _timeProvider.GetElapsedTime(_lastRepeat, now) >= RepeatInterval)
        {
            actions.Add(direction.Value);
            _lastRepeat = now;
        }
        _prevButtons = active;
        return actions;

        void Edge(GamepadButtons button, GamepadAction action)
        {
            if ((active & button) != 0 && (_prevButtons & button) == 0) actions.Add(action);
        }
    }

    private static GamepadAction? GetDirection(GamepadSnapshot snapshot)
    {
        foreach (var (button, action) in new[]
        {
            (GamepadButtons.Up, GamepadAction.Up), (GamepadButtons.Down, GamepadAction.Down),
            (GamepadButtons.Left, GamepadAction.Left), (GamepadButtons.Right, GamepadAction.Right)
        })
            if ((snapshot.Buttons & button) != 0) return action;
        if (MathF.Max(MathF.Abs(snapshot.LeftStickX), MathF.Abs(snapshot.LeftStickY)) < StickDeadzone) return null;
        if (MathF.Abs(snapshot.LeftStickX) > MathF.Abs(snapshot.LeftStickY))
            return snapshot.LeftStickX < 0 ? GamepadAction.Left : GamepadAction.Right;
        return snapshot.LeftStickY < 0 ? GamepadAction.Down : GamepadAction.Up;
    }
}
