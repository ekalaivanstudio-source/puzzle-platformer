using UnityEngine;

/// <summary>
/// A floor spike that a <see cref="SpikeToggleSwitch"/> turns on and off.
///
/// Unlike the always-lethal <see cref="SpikeAnimator"/> spike, this one has a real
/// state: ON holds it fully extended and lethal, OFF sinks it into its base and makes
/// it harmless. It does not idle-cycle — a puzzle element whose danger depends on its
/// state has to read that state at a glance.
///
/// Lethality is decided by <see cref="IsOn"/>, never by the animation: the frame the
/// spike happens to be showing mid-transition does not matter. The kill check itself
/// stays in <see cref="PlayerController"/> (tag + same grid cell); it asks this
/// component whether the spike is armed.
///
/// State is persistent across turns, and returns to <see cref="m_StartsOn"/> on a level
/// reset (<see cref="GameManager.OnFullReset"/>) — the same rule bricks and redirectors follow.
///
/// Timed disarm: <see cref="DisableFor"/> drops the spike for a set number of seconds and
/// then re-arms it on its own (used by a <see cref="SpikeToggleSwitch"/> in Timed mode).
/// For the last <see cref="m_WarningTime"/> seconds the spike blinks toward its armed look
/// so the player can see it is about to come back. Re-arming under a player kills them —
/// the continuous spike check in PlayerController reads <see cref="IsOn"/> every frame.
///
/// Setup: put this on the GameObject carrying the spike's SpriteRenderer, Collider2D
/// and "Spike" tag (in place of SpikeAnimator), and order <see cref="m_Frames"/>
/// fully-extended → fully-retracted.
/// </summary>
[RequireComponent(typeof(SpriteRenderer))]
public class ToggleSpike : MonoBehaviour
{
    [Header("Frames")]
    [Tooltip("Ordered fully-UP → fully-DOWN. Element 0 is the extended spike, the " +
             "last element is the spike sunk into its base.")]
    [SerializeField] private Sprite[] m_Frames;

    [Header("State")]
    [Tooltip("Whether the spike is armed when the level starts (and after a restart).")]
    [SerializeField] private bool m_StartsOn = true;

    [Header("Transition (seconds)")]
    [Tooltip("Time taken to rise from fully down to fully up when switched on.")]
    [SerializeField] private float m_ExtendTime = 0.12f;

    [Tooltip("Time taken to sink from fully up to fully down when switched off.")]
    [SerializeField] private float m_RetractTime = 0.2f;

    [Header("Off Look")]
    [Tooltip("Multiplied into the spike's colour when fully OFF, blended by extension. " +
             "The spike frames barely change shape between up and down, so this dim, " +
             "see-through look is what tells the player an OFF spike is safe.")]
    [SerializeField] private Color m_OffTint = new Color(0.45f, 0.45f, 0.45f, 0.4f);

    [Header("Timed Re-arm Warning")]
    [Tooltip("When disarmed by a timed switch, the spike blinks for this many seconds " +
             "before it re-arms. 0 = no warning.")]
    [SerializeField, Min(0f)] private float m_WarningTime = 1f;

    [Tooltip("Blinks per second during the re-arm warning.")]
    [SerializeField, Min(0.1f)] private float m_WarningBlinkRate = 6f;

    /// <summary>True while the spike is armed (extended and lethal).</summary>
    public bool IsOn { get; private set; }

    /// <summary>True while a timed disarm (<see cref="DisableFor"/>) is counting down.</summary>
    public bool IsTimedOff => m_RearmTimer > 0f;

    /// <summary>Fraction of the timed disarm still left: 1 just after the press, 0 when re-armed.</summary>
    public float RearmRemaining01 => m_RearmDuration > 0f ? Mathf.Clamp01(m_RearmTimer / m_RearmDuration) : 0f;

    /// <summary>True during the blink window right before a timed re-arm.</summary>
    public bool IsRearmWarning => IsTimedOff && m_RearmTimer <= m_WarningTime;

    private SpriteRenderer m_Renderer;

    // The authored (ON) colour, captured once so the off tint is applied on top of it.
    private Color m_OnColor;

    // How far out the spike currently is: 1 = fully extended, 0 = fully retracted.
    private float m_Extension;

    // Last sprite pushed to the renderer, so an unchanged frame costs nothing.
    private int m_FrameIndex = -1;

    // Seconds left until a timed disarm re-arms the spike (0 = no timer running),
    // and the length that timer started with (for RearmRemaining01).
    private float m_RearmTimer;
    private float m_RearmDuration;

    // Whether the previous frame was blinking, so the colour is restored once it stops.
    private bool m_WasWarning;

    // ─── Lifecycle ────────────────────────────────────────────────────────────

    private void Awake()
    {
        m_Renderer = GetComponent<SpriteRenderer>();
        m_OnColor = m_Renderer.color;
        SnapTo(m_StartsOn);
    }

    private void OnEnable() => GameManager.OnFullReset += OnFullReset;

    private void OnDisable() => GameManager.OnFullReset -= OnFullReset;

    private void OnFullReset() => SnapTo(m_StartsOn);

    private void Update()
    {
        TickRearmTimer();

        bool warning = IsRearmWarning;
        float target = IsOn ? 1f : 0f;
        bool moving = !Mathf.Approximately(m_Extension, target);

        if (moving)
        {
            float duration = IsOn ? m_ExtendTime : m_RetractTime;
            float rate = 1f / Mathf.Max(duration, 0.01f);
            m_Extension = Mathf.MoveTowards(m_Extension, target, rate * Time.deltaTime);
        }

        // Blinking changes the colour every frame; one more pass after it stops restores it.
        if (moving || warning || m_WasWarning) ApplyFrame();
        m_WasWarning = warning;
    }

    // ─── Public API ───────────────────────────────────────────────────────────

    /// <summary>
    /// Arms or disarms the spike. Lethality changes immediately; the art animates.
    /// Cancels any timed disarm in progress.
    /// </summary>
    public void SetOn(bool on)
    {
        m_RearmTimer = 0f;
        IsOn = on;
    }

    /// <summary>Flips the spike's state.</summary>
    public void Toggle() => SetOn(!IsOn);

    /// <summary>
    /// Disarms the spike for <paramref name="seconds"/>, then re-arms it automatically.
    /// Calling it again while the timer runs restarts the countdown at the new length.
    /// </summary>
    public void DisableFor(float seconds)
    {
        if (seconds <= 0f) { SetOn(true); return; }

        IsOn = false;
        m_RearmDuration = seconds;
        m_RearmTimer = seconds;
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    private void TickRearmTimer()
    {
        if (m_RearmTimer <= 0f) return;

        m_RearmTimer -= Time.deltaTime;
        if (m_RearmTimer > 0f) return;

        m_RearmTimer = 0f;
        IsOn = true;
    }

    private void SnapTo(bool on)
    {
        m_RearmTimer = 0f;
        m_WasWarning = false;
        IsOn = on;
        m_Extension = on ? 1f : 0f;
        m_FrameIndex = -1;
        ApplyFrame();
    }

    private void ApplyFrame()
    {
        if (m_Renderer == null) return;

        Color color = Color.Lerp(m_OnColor * m_OffTint, m_OnColor, m_Extension);

        if (IsRearmWarning)
        {
            // Pulse toward the armed colour, starting from the off look (cos(0) = 1 → pulse 0).
            float elapsed = m_WarningTime - m_RearmTimer;
            float pulse = 0.5f - 0.5f * Mathf.Cos(elapsed * m_WarningBlinkRate * 2f * Mathf.PI);
            color = Color.Lerp(color, m_OnColor, pulse);
        }

        m_Renderer.color = color;

        if (m_Frames == null || m_Frames.Length == 0) return;

        // Frames run extended → retracted, so frame 0 is extension 1.
        int last = m_Frames.Length - 1;
        int index = Mathf.Clamp(Mathf.RoundToInt((1f - m_Extension) * last), 0, last);

        if (index == m_FrameIndex) return;

        m_FrameIndex = index;
        if (m_Frames[index] != null) m_Renderer.sprite = m_Frames[index];
    }
}
