using UnityEngine;

/// <summary>
/// A run of belt that carries the player along it in one fixed direction.
///
/// THE RULE. At the end of every beat — after the queued command's own motion has finished —
/// a player standing on a belt is carried along it one cell at a time until they are off the
/// end, the next cell is blocked, or the belt sends them back onto a cell they already crossed
/// this beat. Then the next queued command runs. The carry spends no command of its own, so a
/// sequence is planned as "my move, then wherever the belt takes me".
///
/// It is applied BETWEEN commands rather than during them, so every command still covers its
/// exact distance and the result is as deterministic as the rest of the game: walking two
/// cells along a belt walks two cells, and the belt then finishes the job. A jump from a belt
/// is an ordinary jump from that cell.
///
/// This component only DESCRIBES the belt — direction, length, speed — and animates it. The
/// carrying itself is done by <see cref="PlayerController"/>, which owns the kinematic body and
/// already has the step, blocked-cell, ledge and fall logic the carry is built from. It finds
/// the belt with the same footprint probe it uses for "am I grounded", so the belt must sit on
/// one of the player's ground layers (Ground, by default) to be stood on at all.
///
/// LAYOUT. The root sits on the centre of the LEFTMOST cell — an integer pair on the grid (see
/// <see cref="GridWorld"/>) — and the belt extends <see cref="LengthInCells"/> cells to the
/// right of it whichever way it runs. The collider fills exactly those cells, a whole cell
/// tall, so the belt is solid ground the player walks onto from either side and stops against.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(BoxCollider2D))]
public class ConveyorBelt : MonoBehaviour
{
    /// <summary>Which way the top surface runs.</summary>
    public enum BeltDirection { Right = 1, Left = -1 }

    // A belt is drawn as a left cap, a tiling middle and a right cap, each one cell wide.
    // Shorter than two cells and the caps would be squashed into each other.
    private const int k_MinLength = 2;

    [Header("Belt")]
    [Tooltip("Which way the belt carries whatever stands on it.")]
    [SerializeField] private BeltDirection m_Direction = BeltDirection.Right;

    [Tooltip("How many cells long the belt is, extending to the right of this object.")]
    [Min(k_MinLength)]
    [SerializeField] private int m_LengthInCells = 3;

    [Tooltip("How fast the belt carries the player, in cells per second. Also drives the tread " +
             "animation, so the player always rides at exactly the speed the tread moves.")]
    [SerializeField] private float m_CellsPerSecond = 4f;

    [Header("Visuals")]
    [Tooltip("Tiled-mode renderer showing the belt. Lives on a child so it can be centred on " +
             "the belt while the root stays on the leftmost cell.")]
    [SerializeField] private SpriteRenderer m_Renderer;

    [Tooltip("Tread animation frames, drawn running to the RIGHT. A left-running belt plays " +
             "the same frames mirrored. Each frame is a 3-cell strip sliced into caps and a " +
             "tiling middle (sprite borders of one cell on the left and right).")]
    [SerializeField] private Sprite[] m_Frames;

    [Tooltip("How many frames the tread takes to advance one whole cell. The authored frames " +
             "step the tread 6 px each on a 72 px cell, so 12.")]
    [SerializeField] private int m_FramesPerCell = 12;

    private BoxCollider2D m_Collider;

    /// <summary>+1 for a belt running right, -1 for one running left.</summary>
    public float DirectionSign => (int)m_Direction;

    /// <summary>Seconds the belt takes to carry something one cell.</summary>
    public float CellDuration => 1f / m_CellsPerSecond;

    /// <summary>Length of the belt in cells.</summary>
    public int LengthInCells => m_LengthInCells;

    // --- Unity Lifecycle --------------------------------------------------------

    private void Awake()
    {
        ApplyLayout();
    }

    private void OnValidate()
    {
        if (m_LengthInCells < k_MinLength) m_LengthInCells = k_MinLength;
        if (m_CellsPerSecond <= 0f) m_CellsPerSecond = 4f;
        if (m_FramesPerCell < 1) m_FramesPerCell = 12;

#if UNITY_EDITOR
        // Deferred: resizing a collider or a tiled renderer from inside OnValidate trips
        // Unity's "SendMessage cannot be called during OnValidate" warning. The null check
        // covers the object having been deleted before the call comes round.
        UnityEditor.EditorApplication.delayCall += () =>
        {
            if (this != null) ApplyLayout();
        };
#endif
    }

    private void Update()
    {
        if (m_Renderer == null || m_Frames == null || m_Frames.Length == 0) return;

        // Derived from the clock rather than accumulated, so every belt in the level runs in
        // step and the tread speed is exactly m_CellsPerSecond whatever the frame rate.
        // Scaled time on purpose: the hit-stops freeze the carry, and the tread with it.
        int frame = Mathf.FloorToInt(Time.time * m_CellsPerSecond * m_FramesPerCell);
        frame %= m_Frames.Length;
        if (frame < 0) frame += m_Frames.Length;

        Sprite sprite = m_Frames[frame];
        if (sprite != null && m_Renderer.sprite != sprite) m_Renderer.sprite = sprite;
    }

    // --- Layout -----------------------------------------------------------------

    /// <summary>
    /// Sizes the collider and the renderer to the belt's length and points the art the right
    /// way. Idempotent — called from Awake, OnValidate and the prefab builder alike.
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

        if (m_Renderer.sprite == null && m_Frames != null && m_Frames.Length > 0)
            m_Renderer.sprite = m_Frames[0];

        m_Renderer.transform.localPosition = new Vector3(centreX, 0f, 0f);
        m_Renderer.drawMode = SpriteDrawMode.Tiled;
        m_Renderer.tileMode = SpriteTileMode.Continuous;
        m_Renderer.size = new Vector2(m_LengthInCells * GridWorld.CellSize, GridWorld.CellSize);
        m_Renderer.flipX = m_Direction == BeltDirection.Left;
    }

#if UNITY_EDITOR
    // Direction arrow along the top of the belt, so the run can be read in the Scene view
    // even with the art hidden or before any is assigned.
    private void OnDrawGizmos()
    {
        float sign = DirectionSign;
        float y = transform.position.y + GridWorld.HalfCell + 0.15f;
        float left = transform.position.x - GridWorld.HalfCell + 0.2f;
        float right = transform.position.x + (m_LengthInCells - 1) * GridWorld.CellSize + GridWorld.HalfCell - 0.2f;

        Vector3 from = new Vector3(sign > 0f ? left : right, y, 0f);
        Vector3 to = new Vector3(sign > 0f ? right : left, y, 0f);

        Gizmos.color = new Color(0.63f, 0.89f, 0.01f);
        Gizmos.DrawLine(from, to);
        Gizmos.DrawLine(to, to + new Vector3(-sign * 0.25f, 0.15f, 0f));
        Gizmos.DrawLine(to, to + new Vector3(-sign * 0.25f, -0.15f, 0f));
    }
#endif
}
