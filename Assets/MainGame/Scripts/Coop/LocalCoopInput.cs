using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Local two-player input (GDD "Connection structure 1: one system / console"): two people on
/// one screen, each typing their own robot's sequence at the same time on their own device.
///
/// SEATS AND DEVICES
///   Each robot has a seat with its own keys. Seats are re-dealt whenever a controller is
///   plugged in or out:
///     • two or more pads → P1 = pad 1 (+ arrow keys),  P2 = pad 2 (+ WASD keys)
///     • one pad          → P1 = arrow keys,            P2 = the pad (+ WASD keys)
///     • no pads          → P1 = arrow keys,            P2 = WASD keys (shared keyboard)
///
///   Keyboard, right hand (P1): ← → move · ↑ jump · Enter confirm · Backspace undo · Delete clear
///   Keyboard, left hand  (P2): A D move  · W jump · F confirm     · Q undo         · Z clear
///   Gamepad: D-pad move · RT or X jump · A confirm · Y undo · View/Select clear
///   A direction and jump together queue a directional jump, exactly as in single player.
///
/// CONFIRM AND RUN (GDD "Execution rules")
///   Confirm marks the seat ready (<see cref="PlayerParty.SetReady"/>); pressing it again takes
///   it back, and so does any edit. The moment every seat is ready, the run starts — so the
///   player who confirms last is the one who executes. Both queues then run together.
///
/// Active only in a co-op level with <see cref="CoopSession.Mode"/> = LocalTwoPlayer; in that
/// mode <see cref="DeviceInputProvider"/> leaves the gameplay keys to this component (Restart,
/// Pause and LastTry stay there).
/// </summary>
public class LocalCoopInput : MonoBehaviour
{
    /// <summary>A key on a seat, for <see cref="Simulate"/>.</summary>
    public enum SeatKey { Left, Right, Jump, Confirm, Undo, Clear }

    public static LocalCoopInput Instance { get; private set; }

    /// <summary>Raised with (slot, message) for HUD feedback: "READY", "FULL", "WAITING", ...</summary>
    public static event System.Action<int, string> SeatFeedback;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        Instance = null;
        SeatFeedback = null;
    }

    private sealed class Seat
    {
        public int Slot;
        public string Label;
        public InputActionMap Map;
        public bool JumpHeld, JumpUsed, LeftHeld, LeftUsed, RightHeld, RightUsed, RightLast;
    }

    private readonly List<Seat> m_Seats = new List<Seat>();
    private bool m_DevicesDirty = true;

    /// <summary>True while this component is the one taking the gameplay keys.</summary>
    public static bool IsActive =>
        Instance != null && Instance.isActiveAndEnabled && CoopSession.IsLocalTwoPlayer && PlayerParty.Coop != null;

    /// <summary>Which device(s) a seat is on, e.g. "PAD 1" or "KEYS  A D W  ·  F".</summary>
    public string SeatLabel(int slot)
    {
        if (m_DevicesDirty) RebuildSeats();
        return slot >= 0 && slot < m_Seats.Count ? m_Seats[slot].Label : "";
    }

    // ─── Lifecycle ───────────────────────────────────────────────────────────────

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
    }

    private void OnEnable()
    {
        InputSystem.onDeviceChange += OnDeviceChange;
        m_DevicesDirty = true;
    }

    private void OnDisable()
    {
        InputSystem.onDeviceChange -= OnDeviceChange;
        DisposeSeats();
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (device is Gamepad && (change == InputDeviceChange.Added || change == InputDeviceChange.Removed ||
                                  change == InputDeviceChange.Reconnected || change == InputDeviceChange.Disconnected))
            m_DevicesDirty = true;
    }

    private void Update()
    {
        if (m_DevicesDirty) RebuildSeats();

        bool live = IsActive;
        foreach (Seat s in m_Seats)
        {
            if (s.Map == null) continue;
            if (live && !s.Map.enabled) s.Map.Enable();
            else if (!live && s.Map.enabled) { s.Map.Disable(); ResetChord(s); }
        }
    }

    // ─── Seats ───────────────────────────────────────────────────────────────────

    private void RebuildSeats()
    {
        m_DevicesDirty = false;
        DisposeSeats();

        var pads = new List<Gamepad>(Gamepad.all);
        pads.Sort((a, b) => a.deviceId.CompareTo(b.deviceId));
        Keyboard kb = Keyboard.current;

        Gamepad p1Pad = pads.Count >= 2 ? pads[0] : null;
        Gamepad p2Pad = pads.Count >= 2 ? pads[1] : pads.Count == 1 ? pads[0] : null;

        m_Seats.Add(BuildSeat(0, kb, rightHand: true, p1Pad, p1Pad != null ? "PAD 1  ·  or  ARROWS  ENTER" : "KEYS  ARROWS  ·  ENTER"));
        m_Seats.Add(BuildSeat(1, kb, rightHand: false, p2Pad, p2Pad != null ? $"PAD {(pads.Count >= 2 ? 2 : 1)}  ·  or  A D W  F" : "KEYS  A D W  ·  F"));
    }

    private Seat BuildSeat(int slot, Keyboard kb, bool rightHand, Gamepad pad, string label)
    {
        var seat = new Seat { Slot = slot, Label = label };
        var map = new InputActionMap($"Co-op Seat {slot + 1}");

        InputAction left = map.AddAction("Left", InputActionType.Button);
        InputAction right = map.AddAction("Right", InputActionType.Button);
        InputAction jump = map.AddAction("Jump", InputActionType.Button);
        InputAction confirm = map.AddAction("Confirm", InputActionType.Button);
        InputAction undo = map.AddAction("Undo", InputActionType.Button);
        InputAction clear = map.AddAction("Clear", InputActionType.Button);

        if (kb != null)
        {
            if (rightHand)
            {
                left.AddBinding("<Keyboard>/leftArrow");
                right.AddBinding("<Keyboard>/rightArrow");
                jump.AddBinding("<Keyboard>/upArrow");
                confirm.AddBinding("<Keyboard>/enter");
                confirm.AddBinding("<Keyboard>/numpadEnter");
                undo.AddBinding("<Keyboard>/backspace");
                clear.AddBinding("<Keyboard>/delete");
            }
            else
            {
                left.AddBinding("<Keyboard>/a");
                right.AddBinding("<Keyboard>/d");
                jump.AddBinding("<Keyboard>/w");
                confirm.AddBinding("<Keyboard>/f");
                undo.AddBinding("<Keyboard>/q");
                clear.AddBinding("<Keyboard>/z");
            }
        }

        if (pad != null)
        {
            left.AddBinding("<Gamepad>/dpad/left");
            right.AddBinding("<Gamepad>/dpad/right");
            jump.AddBinding("<Gamepad>/rightTrigger");
            jump.AddBinding("<Gamepad>/buttonWest");
            confirm.AddBinding("<Gamepad>/buttonSouth");
            undo.AddBinding("<Gamepad>/buttonNorth");
            clear.AddBinding("<Gamepad>/select");
        }

        // Each seat only hears its own devices, so pad 1 can never type for P2.
        var devices = new List<InputDevice>();
        if (kb != null) devices.Add(kb);
        if (pad != null) devices.Add(pad);
        map.devices = devices.ToArray();

        left.started += _ => DirectionDown(seat, right: false);
        right.started += _ => DirectionDown(seat, right: true);
        left.canceled += _ => DirectionUp(seat, right: false);
        right.canceled += _ => DirectionUp(seat, right: true);
        jump.started += _ => JumpDown(seat);
        jump.canceled += _ => JumpUp(seat);
        confirm.performed += _ => Confirm(seat);
        undo.performed += _ => Undo(seat);
        clear.performed += _ => Clear(seat);

        seat.Map = map;
        return seat;
    }

    private void DisposeSeats()
    {
        foreach (Seat s in m_Seats)
        {
            if (s.Map == null) continue;
            s.Map.Disable();
            s.Map.Dispose();
        }
        m_Seats.Clear();
    }

    // ─── Key handling (the same chord rules as DeviceInputProvider) ──────────────

    private static bool CanType(out PlayerParty party)
    {
        party = PlayerParty.Coop;
        if (party == null || !CoopSession.IsLocalTwoPlayer) return false;
        if (CoopModeMenu.IsOpen) return false;
        if (MainGame.UI.Unified.PauseMenuScreen.IsPaused || RestartConfirmationUI.IsOpen) return false;
        if (DeviceInputProvider.Instance != null && !DeviceInputProvider.Instance.IsEnabled) return false;
        return !party.IsBusy;
    }

    private void DirectionDown(Seat s, bool right)
    {
        if (!CanType(out _)) return;
        if (right) { s.RightHeld = true; s.RightUsed = false; } else { s.LeftHeld = true; s.LeftUsed = false; }
        s.RightLast = right;
        if (s.JumpHeld && !s.JumpUsed)
        {
            s.JumpUsed = true;
            if (right) s.RightUsed = true; else s.LeftUsed = true;
            Queue(s, right ? ActionTypeEnum.JumpRight : ActionTypeEnum.JumpLeft);
        }
    }

    private void DirectionUp(Seat s, bool right)
    {
        bool queue = right ? s.RightHeld && !s.RightUsed : s.LeftHeld && !s.LeftUsed;
        if (right) { s.RightHeld = false; s.RightUsed = false; } else { s.LeftHeld = false; s.LeftUsed = false; }
        if (queue && CanType(out _)) Queue(s, right ? ActionTypeEnum.Right : ActionTypeEnum.Left);
    }

    private void JumpDown(Seat s)
    {
        if (!CanType(out _)) return;
        s.JumpHeld = true;
        s.JumpUsed = false;

        bool r = s.RightHeld && !s.RightUsed;
        bool l = s.LeftHeld && !s.LeftUsed;
        if (r && l) { r = s.RightLast; l = !r; }
        if (r) { s.RightUsed = s.JumpUsed = true; Queue(s, ActionTypeEnum.JumpRight); }
        else if (l) { s.LeftUsed = s.JumpUsed = true; Queue(s, ActionTypeEnum.JumpLeft); }
    }

    private void JumpUp(Seat s)
    {
        bool queue = s.JumpHeld && !s.JumpUsed;
        s.JumpHeld = false;
        s.JumpUsed = false;
        if (queue && CanType(out _)) Queue(s, ActionTypeEnum.Jump);
    }

    private static void ResetChord(Seat s)
    {
        s.JumpHeld = s.JumpUsed = s.LeftHeld = s.LeftUsed = s.RightHeld = s.RightUsed = false;
    }

    private void Queue(Seat s, ActionTypeEnum action)
    {
        SequenceManager seq = SequenceManager.Instance;
        if (seq == null) return;

        if (seq.AddAction(s.Slot, action))
        {
            AudioManager.Instance?.PlayQueue();
            Unready(s.Slot);
        }
        else
        {
            SeatFeedback?.Invoke(s.Slot, "FULL");
        }
    }

    private void Undo(Seat s)
    {
        if (!CanType(out _)) return;
        if (SequenceManager.Instance != null && SequenceManager.Instance.RemoveLastAction(s.Slot))
        {
            AudioManager.Instance?.PlayUndo();
            Unready(s.Slot);
        }
    }

    private void Clear(Seat s)
    {
        if (!CanType(out _)) return;
        if (SequenceManager.Instance != null && SequenceManager.Instance.ClearSequence(s.Slot))
        {
            AudioManager.Instance?.PlayClear();
            Unready(s.Slot);
        }
    }

    private static void Unready(int slot)
    {
        PlayerParty party = PlayerParty.Coop;
        if (party != null && party.SetReady(slot, false))
            SeatFeedback?.Invoke(slot, "EDITING");
    }

    private void Confirm(Seat s)
    {
        if (!CanType(out PlayerParty party)) return;

        bool ready = !party.IsReady(s.Slot);
        party.SetReady(s.Slot, ready);
        AudioManager.Instance?.PlayButton();
        SeatFeedback?.Invoke(s.Slot, ready ? "READY" : "EDITING");

        if (!ready || !party.AllReady) return;

        // Everyone has confirmed: this press is the one that executes.
        SequenceManager seq = SequenceManager.Instance;
        if (seq == null || !seq.CanExecute)
        {
            // Nobody queued anything — there is nothing to run. Keep the confirmations.
            SeatFeedback?.Invoke(s.Slot, "ADD COMMANDS");
            return;
        }
        GameManager.Instance?.OnPlayClicked();
        AudioManager.Instance?.PlaySubmit();
    }

    // ─── Scripted input (demos, tests) ───────────────────────────────────────────

    /// <summary>
    /// Presses or releases a seat's key through exactly the code a real key reaches —
    /// used by the recorded demos, which cannot rely on the Game view having keyboard focus.
    /// </summary>
    public void Simulate(int slot, SeatKey key, bool down)
    {
        if (m_DevicesDirty) RebuildSeats();
        if (slot < 0 || slot >= m_Seats.Count) return;
        Seat s = m_Seats[slot];
        switch (key)
        {
            case SeatKey.Left: if (down) DirectionDown(s, false); else DirectionUp(s, false); break;
            case SeatKey.Right: if (down) DirectionDown(s, true); else DirectionUp(s, true); break;
            case SeatKey.Jump: if (down) JumpDown(s); else JumpUp(s); break;
            case SeatKey.Confirm: if (down) Confirm(s); break;
            case SeatKey.Undo: if (down) Undo(s); break;
            case SeatKey.Clear: if (down) Clear(s); break;
        }
    }

    /// <summary>Taps the keys that queue <paramref name="action"/> on a seat (press + release).</summary>
    public void SimulateAction(int slot, ActionTypeEnum action)
    {
        switch (action)
        {
            case ActionTypeEnum.Left: Simulate(slot, SeatKey.Left, true); Simulate(slot, SeatKey.Left, false); break;
            case ActionTypeEnum.Right: Simulate(slot, SeatKey.Right, true); Simulate(slot, SeatKey.Right, false); break;
            case ActionTypeEnum.Jump: Simulate(slot, SeatKey.Jump, true); Simulate(slot, SeatKey.Jump, false); break;
            case ActionTypeEnum.JumpRight:
                Simulate(slot, SeatKey.Right, true); Simulate(slot, SeatKey.Jump, true);
                Simulate(slot, SeatKey.Jump, false); Simulate(slot, SeatKey.Right, false); break;
            case ActionTypeEnum.JumpLeft:
                Simulate(slot, SeatKey.Left, true); Simulate(slot, SeatKey.Jump, true);
                Simulate(slot, SeatKey.Jump, false); Simulate(slot, SeatKey.Left, false); break;
        }
    }
}
