using UnityEngine;

/// <summary>The ally robots' abilities (GDD "Proposed Robot Variants").</summary>
public enum RobotAbilityType
{
    /// <summary>Byte: movement only, no special ability.</summary>
    None = 0,

    /// <summary>PIXEL: immune to spikes, stands on spike cells and is a platform for Byte there.</summary>
    SpikeResistant = 1,

    /// <summary>ECHO: immune to lasers; its body stops a beam, so it can hold laser-covered plates.</summary>
    LaserResistant = 2,

    /// <summary>NOVA: a launch pad — a robot that jumps off NOVA's head jumps much higher.</summary>
    LeapAssist = 3,

    /// <summary>PATCH: still in design. Behaves as a plain robot (solid, standable) for now.</summary>
    Patch = 4,
}

/// <summary>
/// What a co-op ally robot can do, and how it looks.
///
/// LOCATION-BASED ACTIVATION (GDD "Ability Usage"): there is no ability button. The ability is
/// always on; it becomes visible the moment the robot reaches the obstacle it is built for —
/// PIXEL stepping into a spike cell, ECHO entering a beam, a team-mate taking off from NOVA.
/// At that moment the robot plays its activation effect (a ring burst, a label and a glow that
/// stays on while the obstacle is still touching it), and the obstacle simply does not affect it.
///
/// <see cref="PlayerController"/> asks this component at each of those points:
///   • spikes     → <see cref="IgnoresSpikes"/>
///   • lasers     → <see cref="IgnoresLasers"/> (and <see cref="BlocksLasers"/> in LaserShooter)
///   • jumps      → <see cref="LaunchBonusHeight"/> of the robot being jumped off
///
/// Put it on Player 2 (or any party member). A character without it is a plain robot like Byte.
/// When <see cref="m_Skin"/> is set, the robot is drawn with that sprite instead of Byte's
/// animation frames (the composited ally art in Sprites/CoopAllies).
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(PlayerController))]
public class RobotAbility : MonoBehaviour
{
    [SerializeField] private RobotAbilityType m_Type = RobotAbilityType.SpikeResistant;

    [Tooltip("Name shown on the HUD and over the robot's head.")]
    [SerializeField] private string m_DisplayName = "PIXEL";

    [Tooltip("Colour of the robot's tag, queue row and ability effects.")]
    [SerializeField] private Color m_Color = new Color(1f, 0.55f, 0.2f, 1f);

    [Tooltip("Drawn instead of Byte's frames. Leave empty to keep the existing sprite.")]
    [SerializeField] private Sprite m_Skin;

    [Header("ECHO")]
    [Tooltip("ECHO's body stops a laser beam, shielding whatever is behind it.")]
    [SerializeField] private bool m_BlocksLasers = true;

    [Header("NOVA")]
    [Tooltip("Extra jump height, in cells, for a robot that takes off from NOVA's head.")]
    [SerializeField, Min(0f)] private float m_LaunchBonusCells = 4f;

    [Header("Activation Effect")]
    [Tooltip("Seconds the shield glow lingers after the obstacle stops touching the robot.")]
    [SerializeField, Min(0f)] private float m_GlowLinger = 0.25f;

    private PlayerController m_Player;
    private SpriteRenderer m_Body;
    private Transform m_Glow;
    private SpriteRenderer m_GlowRenderer;
    private float m_ActiveUntil = -1f;
    private float m_LastPopup = -10f;
    private Color m_BodyBaseColor = Color.white;

    /// <summary>Raised on the frame an ability visibly kicks in (not every frame it stays on).</summary>
    public static event System.Action<RobotAbility, string> Activated;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => Activated = null;

    public RobotAbilityType Type => m_Type;
    public string DisplayName => string.IsNullOrEmpty(m_DisplayName) ? m_Type.ToString().ToUpperInvariant() : m_DisplayName;
    public Color Color => m_Color;
    public Sprite Skin => m_Skin;

    public bool IgnoresSpikes => m_Type == RobotAbilityType.SpikeResistant;
    public bool IgnoresLasers => m_Type == RobotAbilityType.LaserResistant;
    public bool BlocksLasers => IgnoresLasers && m_BlocksLasers;
    public bool IsLaunchPad => m_Type == RobotAbilityType.LeapAssist;
    public float LaunchBonusHeight => IsLaunchPad ? m_LaunchBonusCells * GridWorld.CellSize : 0f;

    /// <summary>True while the activation glow is showing.</summary>
    public bool IsActive => Time.time < m_ActiveUntil;

    /// <summary>Short description for menus and the HUD.</summary>
    public string AbilityLabel => m_Type switch
    {
        RobotAbilityType.SpikeResistant => "SPIKE PROOF",
        RobotAbilityType.LaserResistant => "LASER PROOF",
        RobotAbilityType.LeapAssist => "LAUNCH PAD",
        RobotAbilityType.Patch => "IN DEVELOPMENT",
        _ => "MOVEMENT",
    };

    /// <summary>The ability of a character, or null for a plain robot.</summary>
    public static RobotAbility Of(PlayerController player) =>
        player != null && player.TryGetComponent(out RobotAbility a) ? a : null;

    /// <summary>Authoring entry point for editor tools and level builders.</summary>
    public void Configure(RobotAbilityType type, string displayName, Color color, Sprite skin)
    {
        m_Type = type;
        m_DisplayName = displayName;
        m_Color = color;
        m_Skin = skin;
        ApplySkin();
    }

    private void Awake()
    {
        m_Player = GetComponent<PlayerController>();
        m_Body = GetComponent<SpriteRenderer>();
        if (m_Body != null) m_BodyBaseColor = m_Body.color;
        ApplySkin();
    }

    private void ApplySkin()
    {
        if (m_Skin == null) return;
        if (m_Body == null) m_Body = GetComponent<SpriteRenderer>();
        // Byte's frame animator would overwrite the sprite every frame.
        var animator = GetComponent<PlayerAnimator>();
        if (animator != null) animator.enabled = false;
        if (m_Body != null)
        {
            m_Body.sprite = m_Skin;
            m_Body.color = Color.white;
            m_BodyBaseColor = Color.white;
        }
    }

    // ─── Activation ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The robot's ability is taking effect right now (called every frame the obstacle touches
    /// it). The first call of a contact plays the burst and the label; later ones keep the
    /// glow alive.
    /// </summary>
    public void NotifyInEffect()
    {
        bool fresh = !IsActive;
        m_ActiveUntil = Time.time + m_GlowLinger;
        if (!fresh) return;

        Vector3 centre = m_Player != null ? m_Player.ColliderBounds.center : transform.position;
        CoopVfx.Burst(this, centre, m_Color);
        if (Time.time - m_LastPopup > 1.2f)
        {
            m_LastPopup = Time.time;
            CoopVfx.Popup(this, centre + Vector3.up * 1.1f, $"{DisplayName}: {AbilityLabel}", m_Color);
        }
        AudioManager.Instance?.PlayButton();
        Activated?.Invoke(this, AbilityLabel);
    }

    private void LateUpdate()
    {
        if (m_Skin != null && m_Body != null && m_Body.sprite != m_Skin) m_Body.sprite = m_Skin;

        bool on = IsActive && m_Body != null && m_Body.enabled;
        if (on && m_Glow == null) BuildGlow();
        if (m_Glow != null)
        {
            m_GlowRenderer.enabled = on;
            if (on)
            {
                float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 12f);
                m_Glow.position = m_Player != null ? m_Player.ColliderBounds.center : transform.position;
                float s = 1.9f + 0.25f * pulse;
                m_Glow.localScale = new Vector3(s, s, 1f);
                m_GlowRenderer.color = new Color(m_Color.r, m_Color.g, m_Color.b, 0.45f + 0.25f * pulse);
            }
        }

        // A light tint flash on the body while the ability is working.
        if (m_Body != null && m_Body.enabled)
        {
            Color target = on ? Color.Lerp(m_BodyBaseColor, m_Color, 0.35f + 0.2f * Mathf.Sin(Time.unscaledTime * 18f)) : m_BodyBaseColor;
            m_Body.color = target;
        }
    }

    private void BuildGlow()
    {
        var go = new GameObject($"{DisplayName} Ability Glow");
        go.transform.SetParent(null, false);
        m_Glow = go.transform;
        m_GlowRenderer = go.AddComponent<SpriteRenderer>();
        m_GlowRenderer.sprite = CoopVfx.Disc;
        m_GlowRenderer.sortingLayerID = m_Body != null ? m_Body.sortingLayerID : 0;
        m_GlowRenderer.sortingOrder = (m_Body != null ? m_Body.sortingOrder : 0) - 1;
    }

    private void OnDestroy()
    {
        if (m_Glow != null) Destroy(m_Glow.gameObject);
    }

    // ─── Laser blocking (used by LaserShooter) ───────────────────────────────────

    /// <summary>
    /// Shortens a beam segment so it ends where it first enters a laser-blocking robot (ECHO).
    /// Returns true when the beam was cut, with <paramref name="end"/> moved to the cut point.
    /// </summary>
    public static bool ClipBeam(Vector2 start, ref Vector2 end)
    {
        bool clipped = false;
        var players = PlayerController.All;
        for (int i = 0; i < players.Count; i++)
        {
            PlayerController p = players[i];
            if (p == null || !p.isActiveAndEnabled || p.IsDead || p.IsPortalAnimating) continue;
            RobotAbility a = Of(p);
            if (a == null || !a.BlocksLasers) continue;

            if (SegmentEntry(start, end, p.ColliderBounds, out float t) && t > 0.0001f)
            {
                end = Vector2.Lerp(start, end, t);
                clipped = true;
                a.NotifyInEffect();
            }
        }
        return clipped;
    }

    // Slab test: parameter (0..1) at which the segment first enters the box.
    private static bool SegmentEntry(Vector2 a, Vector2 b, Bounds box, out float tEnter)
    {
        tEnter = 0f;
        float tExit = 1f;
        Vector2 d = b - a;
        for (int axis = 0; axis < 2; axis++)
        {
            float o = axis == 0 ? a.x : a.y;
            float dir = axis == 0 ? d.x : d.y;
            float min = axis == 0 ? box.min.x : box.min.y;
            float max = axis == 0 ? box.max.x : box.max.y;
            if (Mathf.Abs(dir) < 1e-6f)
            {
                if (o < min || o > max) return false;
                continue;
            }
            float t1 = (min - o) / dir, t2 = (max - o) / dir;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tEnter = Mathf.Max(tEnter, t1);
            tExit = Mathf.Min(tExit, t2);
            if (tEnter > tExit) return false;
        }
        return true;
    }
}
