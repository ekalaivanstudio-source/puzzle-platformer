using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// A trigger the player stands in and presses E to drive one or more <see cref="ToggleSpike"/>s.
///
/// Modes:
///   • Toggle — each press flips every target spike (on ↔ off). The state sticks.
///   • Timed  — each press disarms every target spike for <see cref="m_DisableDuration"/>
///              seconds; they re-arm on their own when it runs out (blinking just before).
///              Pressing again while the timer runs restarts it. An optional timer bar
///              shrinks as the time runs down.
///
/// Flow:
///   1. Player enters the switch's trigger zone → "Press E" prompt appears.
///   2. Player presses E → the target spikes react per the mode. The player keeps going;
///      unlike <see cref="PlatformLever"/> there is no control mode and the run is
///      not aborted, so E works both while composing a sequence and mid-run.
///
/// E is ignored while gameplay input is locked (<see cref="DeviceInputProvider.IsEnabled"/>),
/// e.g. during death, door transitions, or while a lever/laser control mode owns input.
///
/// Range is polled with an overlap box rather than OnTrigger callbacks because the
/// player is a kinematic body (same approach as PlatformLever).
///
/// Requires a Collider2D (Is Trigger = true) on this GameObject.
/// </summary>
[RequireComponent(typeof(Collider2D))]
public class SpikeToggleSwitch : MonoBehaviour
{
    public enum SwitchMode
    {
        /// <summary>Each press flips the spikes; the new state sticks.</summary>
        Toggle,
        /// <summary>Each press disarms the spikes for a set time, then they re-arm.</summary>
        Timed,
    }

    [Header("Mode")]
    [Tooltip("Toggle: each press flips the spikes on/off. " +
             "Timed: each press turns the spikes OFF for 'Disable Duration' seconds, " +
             "then they switch back ON by themselves.")]
    [SerializeField] private SwitchMode m_Mode = SwitchMode.Toggle;

    [Tooltip("Timed mode only — how many seconds the spikes stay OFF after a press.")]
    [SerializeField, Min(0.1f)] private float m_DisableDuration = 3f;

    [Header("Targets")]
    [Tooltip("Spikes flipped by this switch. Each one toggles its own state, so mixing " +
             "on- and off-starting spikes lets one switch swap which cells are safe.")]
    [SerializeField] private ToggleSpike[] m_TargetSpikes;

    [Header("UI")]
    [Tooltip("Shown while the player is in range ('Press E').")]
    [SerializeField] private GameObject m_PromptUI;

    [Tooltip("Tag used to identify the player.")]
    [SerializeField] private string m_PlayerTag = "Player";

    [Header("Visuals (optional)")]
    [Tooltip("Shown while the first target spike is ON. Optional.")]
    [SerializeField] private GameObject m_OnVisual;
    [Tooltip("Shown while the first target spike is OFF. Optional.")]
    [SerializeField] private GameObject m_OffVisual;

    [Tooltip("Timed mode only, optional. Scaled on X from full to zero as the disable " +
             "timer runs down, and hidden while no timer is running. Point it at the " +
             "bar's fill object (its parent can hold a background track).")]
    [SerializeField] private Transform m_TimerBar;

    [Tooltip("Optional. Shown only while the timer runs (e.g. the bar's background track). " +
             "Leave empty to show/hide just the Timer Bar.")]
    [SerializeField] private GameObject m_TimerBarRoot;

    // ─── Private state ────────────────────────────────────────────────────────

    private Collider2D m_Collider;
    private InputAction m_InteractAction;
    private bool m_PlayerInRange;
    private bool m_LastShownOn;
    private bool m_VisualInitialized;

    // Timer bar's authored scale (its "full" size), and whether a timed disarm was
    // running last frame — used to play the re-arm sound once when it ends.
    private Vector3 m_TimerBarFullScale = Vector3.one;
    private bool m_TimerWasRunning;

    // Reused so the per-frame overlap check allocates no garbage.
    private readonly List<Collider2D> m_OverlapResults = new List<Collider2D>();
    private ContactFilter2D m_NoFilter;

    // ─── Lifecycle ────────────────────────────────────────────────────────────

    private void Awake()
    {
        m_Collider = GetComponent<Collider2D>();
        m_NoFilter = ContactFilter2D.noFilter;
        Show(m_PromptUI, false);

        if (m_TimerBar != null) m_TimerBarFullScale = m_TimerBar.localScale;
        ShowTimerBar(false);
    }

    private void Start()
    {
        InputActionAsset asset = DeviceInputProvider.Instance?.InputActionAsset;
        if (asset != null)
        {
            InputActionMap map = asset.FindActionMap("Player", throwIfNotFound: false);
            m_InteractAction = map?.FindAction("Interact", throwIfNotFound: false);
        }

        if (m_InteractAction == null)
            Debug.LogWarning("[SpikeToggleSwitch] 'Player/Interact' action not found — E will do nothing.", this);

        // Guarantee subscription after all Awake calls have run.
        if (m_InteractAction != null)
        {
            m_InteractAction.performed -= OnInteract;
            m_InteractAction.performed += OnInteract;
        }

        RefreshVisual();
    }

    private void OnEnable()
    {
        if (m_InteractAction != null) m_InteractAction.performed += OnInteract;
        GameManager.OnFullReset += OnFullReset;
    }

    private void OnDisable()
    {
        if (m_InteractAction != null) m_InteractAction.performed -= OnInteract;
        GameManager.OnFullReset -= OnFullReset;
        m_PlayerInRange = false;
        Show(m_PromptUI, false);
    }

    private void Update()
    {
        UpdatePlayerInRange();
        UpdateTimer();
        RefreshVisual();
    }

    // ─── Overlap detection ────────────────────────────────────────────────────

    private void UpdatePlayerInRange()
    {
        if (m_Collider == null) return;

        bool inside = false;
        int count = Physics2D.OverlapBox(
            m_Collider.bounds.center, m_Collider.bounds.size, 0f, m_NoFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            Collider2D h = m_OverlapResults[i];
            if (h.gameObject == gameObject) continue;
            if (h.CompareTag(m_PlayerTag)) { inside = true; break; }
        }

        if (inside == m_PlayerInRange) return;
        m_PlayerInRange = inside;
        Show(m_PromptUI, m_PlayerInRange);
    }

    // ─── Interact ─────────────────────────────────────────────────────────────

    private void OnInteract(InputAction.CallbackContext ctx)
    {
        if (!m_PlayerInRange) return;
        if (DeviceInputProvider.Instance != null && !DeviceInputProvider.Instance.IsEnabled) return;
        if (m_TargetSpikes == null || m_TargetSpikes.Length == 0) return;

        if (m_Mode == SwitchMode.Timed)
        {
            foreach (ToggleSpike spike in m_TargetSpikes)
                if (spike != null) spike.DisableFor(m_DisableDuration);

            AudioManager.Instance?.PlayControlExit();
            m_TimerWasRunning = true;
        }
        else
        {
            foreach (ToggleSpike spike in m_TargetSpikes)
                if (spike != null) spike.Toggle();

            if (FirstTargetIsOn()) AudioManager.Instance?.PlayControlEnter();
            else AudioManager.Instance?.PlayControlExit();
        }

        UpdateTimer();
        RefreshVisual();
    }

    // ─── Timed mode ───────────────────────────────────────────────────────────

    // A reset snaps the spikes back and cancels their timers; forget ours too so the
    // re-arm sound does not fire for a reset (or death) rather than a real timeout.
    private void OnFullReset() => m_TimerWasRunning = false;

    // Polled from the spikes (which own the countdown), so a level reset that snaps
    // them back cancels the bar too with no extra wiring.
    private void UpdateTimer()
    {
        if (m_Mode != SwitchMode.Timed) return;

        float remaining = TimedRemaining01();
        bool running = remaining > 0f;

        if (HasTimerBar())
        {
            ShowTimerBar(running);
            if (running && m_TimerBar != null)
            {
                Vector3 scale = m_TimerBarFullScale;
                scale.x *= remaining;
                m_TimerBar.localScale = scale;
            }
        }

        // Timer ran out on its own (not a reset): the spikes just came back — sound it.
        if (m_TimerWasRunning && !running && FirstTargetIsOn())
            AudioManager.Instance?.PlayControlEnter();

        m_TimerWasRunning = running;
    }

    // Longest time left across the targets, as a 0..1 fraction (0 = no timer running).
    private float TimedRemaining01()
    {
        if (m_TargetSpikes == null) return 0f;
        float max = 0f;
        foreach (ToggleSpike spike in m_TargetSpikes)
            if (spike != null && spike.IsTimedOff) max = Mathf.Max(max, spike.RearmRemaining01);
        return max;
    }

    private bool HasTimerBar() => m_TimerBar != null || m_TimerBarRoot != null;

    private void ShowTimerBar(bool visible)
    {
        if (m_TimerBarRoot != null) Show(m_TimerBarRoot, visible);
        else if (m_TimerBar != null) Show(m_TimerBar.gameObject, visible);
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    private bool FirstTargetIsOn()
    {
        if (m_TargetSpikes == null) return false;
        foreach (ToggleSpike spike in m_TargetSpikes)
            if (spike != null) return spike.IsOn;
        return false;
    }

    // Polled rather than event-driven so a full restart (which resets the spikes
    // themselves) re-syncs the switch art with no extra wiring.
    private void RefreshVisual()
    {
        bool on = FirstTargetIsOn();
        if (m_VisualInitialized && on == m_LastShownOn) return;

        m_VisualInitialized = true;
        m_LastShownOn = on;
        Show(m_OnVisual, on);
        Show(m_OffVisual, !on);
    }

    private static void Show(GameObject go, bool visible)
    {
        if (go != null) go.SetActive(visible);
    }

    private void OnDrawGizmosSelected()
    {
        if (m_TargetSpikes == null) return;
        Gizmos.color = new Color(0.3f, 1f, 0.6f, 0.8f);
        foreach (ToggleSpike spike in m_TargetSpikes)
            if (spike != null) Gizmos.DrawLine(transform.position, spike.transform.position);
    }
}
