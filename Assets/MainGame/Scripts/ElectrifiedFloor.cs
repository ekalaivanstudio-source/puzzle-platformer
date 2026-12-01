using UnityEngine;

/// <summary>
/// A run of floor that an <see cref="ElectricFloorSwitch"/> powers on and off.
///
/// THE RULE. The floor is always solid ground — the player can walk onto it, stand on it and
/// jump from it in either state. While it is ON, a player standing on it dies. While it is OFF
/// it is ordinary floor. Jumping over a live floor is safe; only touching down on it kills.
///
/// "Standing on it" means the cell under the player's centre is a live floor cell, exactly as
/// a spike kills only once the player is more than half-way into its cell: stepping from safe
/// floor onto live floor dies at the half-way point of the step, and a body whose centre is
/// still over safe floor survives with its back foot on the live edge. The check itself lives
/// in <see cref="PlayerController"/>, next to the spike check, and uses the player's own
/// ground probe — so "on a live floor" can never disagree with "on the ground". This component
/// only owns the state and the art.
///
/// Lethality follows <see cref="IsOn"/> immediately; the art swaps on the same frame. A player
/// already standing on the floor when it is switched on dies on that frame too.
///
/// State persists from one turn to the next and returns to <see cref="m_StartsOn"/> on
/// <see cref="GameManager.OnFullReset"/> — which fires on a death (SoftResetLevel) as well as a
/// restart, so dying puts every floor back the way the level started. The same rule ToggleSpike,
/// bricks and redirectors follow.
///
/// LAYOUT. Like <see cref="ConveyorBelt"/>: the root sits on the centre of the LEFTMOST cell and
/// the floor extends <see cref="LengthInCells"/> cells to the right. The collider fills exactly
/// those cells, one cell tall. The art is a single seamless 72 x 96 px tile — one 72 px floor
/// cell plus 24 px of headroom above it for the arcs — repeated along the run, so any length
/// from one cell up works.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(BoxCollider2D))]
public class ElectrifiedFloor : MonoBehaviour
{
    [Header("Floor")]
    [Tooltip("How many cells long the floor is, extending to the right of this object.")]
    [Min(1)]
    [SerializeField] private int m_LengthInCells = 3;

    [Header("State")]
    [Tooltip("Whether the floor is live when the level starts (and after a restart).")]
    [SerializeField] private bool m_StartsOn = true;

    [Header("Visuals")]
    [Tooltip("Tiled-mode renderer showing the floor. Lives on a child so it can be centred on " +
             "the run while the root stays on the leftmost cell.")]
    [SerializeField] private SpriteRenderer m_Renderer;

    [Tooltip("Shown while the floor is OFF (safe).")]
    [SerializeField] private Sprite m_OffSprite;

    [Tooltip("Crackle loop played while the floor is ON (lethal).")]
    [SerializeField] private Sprite[] m_OnFrames;

    [Tooltip("Playback speed of the ON crackle loop.")]
    [SerializeField] private float m_FramesPerSecond = 14f;

    // Art height in cells: the 72 px floor cell plus 24 px of arc headroom on top.
    private const float k_ArtHeightCells = 96f / 72f;

    /// <summary>True while the floor is live (lethal to stand on).</summary>
    public bool IsOn { get; private set; }

    /// <summary>Length of the floor in cells.</summary>
    public int LengthInCells => m_LengthInCells;

    private BoxCollider2D m_Collider;

    // --- Unity Lifecycle --------------------------------------------------------

    private void Awake()
    {
        ApplyLayout();
        IsOn = m_StartsOn;
        ApplySprite();
    }

    private void OnEnable() => GameManager.OnFullReset += OnFullReset;

    private void OnDisable() => GameManager.OnFullReset -= OnFullReset;

    private void OnFullReset() => SetOn(m_StartsOn);

    private void OnValidate()
    {
        if (m_LengthInCells < 1) m_LengthInCells = 1;
        if (m_FramesPerSecond <= 0f) m_FramesPerSecond = 14f;

#if UNITY_EDITOR
        // Deferred for the same reason as ConveyorBelt: resizing a collider or a tiled
        // renderer from inside OnValidate trips "SendMessage cannot be called during OnValidate".
        UnityEditor.EditorApplication.delayCall += () =>
        {
            if (this == null) return;
            ApplyLayout();
            if (!Application.isPlaying) ShowEditorPreview();
        };
#endif
    }

    private void Update()
    {
        if (IsOn) ApplySprite();
    }

    // --- Public API -------------------------------------------------------------

    /// <summary>Powers the floor on or off. Lethality and art change on this frame.</summary>
    public void SetOn(bool on)
    {
        IsOn = on;
        ApplySprite();
    }

    /// <summary>Flips the floor's state.</summary>
    public void Toggle() => SetOn(!IsOn);

    // --- Visuals ----------------------------------------------------------------

    private void ApplySprite()
    {
        if (m_Renderer == null) return;

        Sprite sprite = m_OffSprite;
        if (IsOn && m_OnFrames != null && m_OnFrames.Length > 0)
        {
            // Derived from the clock so every live floor in the level crackles in step.
            int frame = Mathf.FloorToInt(Time.time * m_FramesPerSecond) % m_OnFrames.Length;
            if (frame < 0) frame += m_OnFrames.Length;
            sprite = m_OnFrames[frame];
        }

        if (sprite != null && m_Renderer.sprite != sprite) m_Renderer.sprite = sprite;
    }

#if UNITY_EDITOR
    // Outside play mode, show the state the level will start in.
    private void ShowEditorPreview()
    {
        IsOn = m_StartsOn;
        ApplySprite();
    }
#endif

    // --- Layout -----------------------------------------------------------------

    /// <summary>
    /// Sizes the collider and the tiled renderer to the floor's length. Idempotent — called
    /// from Awake, OnValidate and the prefab builder alike.
    /// </summary>
    public void ApplyLayout()
    {
        // Middle of N cells whose first centre is at local x = 0.
        float centreX = (m_LengthInCells - 1) * GridWorld.HalfCell;

        if (m_Collider == null) m_Collider = GetComponent<BoxCollider2D>();
        if (m_Collider != null)
        {
            m_Collider.offset = new Vector2(centreX, 0f);
            m_Collider.size = new Vector2(m_LengthInCells * GridWorld.CellSize, GridWorld.CellSize);
        }

        if (m_Renderer == null) return;

        if (m_Renderer.sprite == null) m_Renderer.sprite = m_OffSprite;

        // The sprite pivot sits on the centre of the floor cell (not of the whole image), so the
        // renderer is centred on the run and the headroom simply hangs above it.
        m_Renderer.transform.localPosition = new Vector3(centreX, 0f, 0f);
        m_Renderer.drawMode = SpriteDrawMode.Tiled;
        m_Renderer.tileMode = SpriteTileMode.Continuous;
        m_Renderer.size = new Vector2(m_LengthInCells * GridWorld.CellSize, k_ArtHeightCells * GridWorld.CellSize);
    }

#if UNITY_EDITOR
    // Outline of the floor's cells, red when it starts live, so the run reads in the Scene view
    // even before any art is assigned.
    private void OnDrawGizmos()
    {
        float centreX = transform.position.x + (m_LengthInCells - 1) * GridWorld.HalfCell;
        Vector3 centre = new Vector3(centreX, transform.position.y, 0f);
        Vector3 size = new Vector3(m_LengthInCells * GridWorld.CellSize, GridWorld.CellSize, 0f);

        bool on = Application.isPlaying ? IsOn : m_StartsOn;
        Gizmos.color = on ? new Color(1f, 0.3f, 0.2f, 0.9f) : new Color(0.4f, 0.6f, 1f, 0.6f);
        Gizmos.DrawWireCube(centre, size);
    }
#endif
}
