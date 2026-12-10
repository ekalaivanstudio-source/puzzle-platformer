using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A gate that lets things through in one horizontal direction only.
///
/// THE RULE. The gate fills one grid column, <see cref="HeightInCells"/> cells tall. Anything
/// moving in the gate's pass direction goes straight through it as if it were empty air.
/// Anything moving the other way treats it as a wall: it cannot enter the gate's cells, and a
/// body already standing inside the gate can only leave it forwards. So once the player has
/// stepped into a right-facing gate, the only horizontal way out is to the right.
///
/// Only the HORIZONTAL part of a motion is judged. Falling or jumping straight up and down
/// through a gate is never refused, and a diagonal jump against the gate loses its sideways
/// run on contact and rides the rest of its arc up and down the gate's face — exactly what a
/// wall does to it.
///
/// What it stops: the player (walks, jump arcs, ledge hops, conveyor carries) and pushed
/// <see cref="PushBrick"/>s. Both ask <see cref="FirstBlocking"/> alongside their usual wall
/// sweeps. The gate has no collider of its own, deliberately: a solid collider would be a wall
/// both ways, would be stood on by the ground probes, and would have to live on a layer every
/// one of those queries then learns to ignore half the time. Answering the question in one
/// place keeps "can this move go through the gate" from ever having two answers.
///
/// LAYOUT. The root sits on the centre of the BOTTOM cell — an integer pair on the grid (see
/// <see cref="GridWorld"/>) — and the gate extends <see cref="HeightInCells"/> cells upward.
/// It does not need anything under it, and it is not ground: nothing can stand on top of it.
/// Put a ceiling over it, or make it as tall as the opening, if the player must not jump over.
///
/// The gate has no gameplay state, so restarts and deaths need nothing from it; the visuals
/// just settle back to rest.
/// </summary>
[DisallowMultipleComponent]
public class OneWayGate : MonoBehaviour
{
    /// <summary>The one direction the gate lets things through.</summary>
    public enum PassDirection { Right = 1, Left = -1 }

    [Header("Gate")]
    [Tooltip("The direction the gate can be passed in. Moving the other way, it is a wall.")]
    [SerializeField] private PassDirection m_Direction = PassDirection.Right;

    [Tooltip("How many cells tall the gate is, extending upward from this object.")]
    [Min(1)]
    [SerializeField] private int m_HeightInCells = 1;

    [Header("Visuals")]
    [Tooltip("Hinge the flap swings from. Sits on the top edge of the gate; rotating it about Z " +
             "swings the flap.")]
    [SerializeField] private Transform m_Hinge;

    [Tooltip("The swinging flap. Sliced, hung from the hinge, stretched to the gate's height.")]
    [SerializeField] private SpriteRenderer m_Flap;

    [Tooltip("Direction chevrons, drawn pointing RIGHT, tiled one per cell up the gate. A " +
             "left gate shows the same art mirrored.")]
    [SerializeField] private SpriteRenderer m_Arrows;

    [Tooltip("Rail across the top of the gate that the flap hangs from.")]
    [SerializeField] private SpriteRenderer m_TopRail;

    [Tooltip("Plate across the bottom of the gate.")]
    [SerializeField] private SpriteRenderer m_BottomRail;

    [Tooltip("Width of the flap, in world units.")]
    [SerializeField] private float m_FlapWidth = 0.2f;

    [Header("Colours")]
    [Tooltip("Chevron colour at rest. Pulses gently so the direction reads at a glance.")]
    [SerializeField] private Color m_ArrowColor = new Color(0.35f, 1f, 0.85f, 1f);

    [Tooltip("Chevron colour flashed when something is turned away.")]
    [SerializeField] private Color m_RejectColor = new Color(1f, 0.3f, 0.3f, 1f);

    [Tooltip("Lowest chevron alpha in the idle pulse (the peak is the colour's own alpha).")]
    [Range(0f, 1f)]
    [SerializeField] private float m_ArrowPulseMin = 0.45f;

    [Tooltip("Idle pulses per second.")]
    [SerializeField] private float m_ArrowPulseRate = 1.2f;

    [Header("Motion")]
    [Tooltip("How far the flap swings open, in degrees, when something passes through.")]
    [SerializeField] private float m_SwingAngle = 75f;

    [Tooltip("Spring stiffness of the flap. Higher snaps back faster.")]
    [SerializeField] private float m_FlapStiffness = 120f;

    [Tooltip("Spring damping of the flap. Lower wobbles longer after swinging shut.")]
    [SerializeField] private float m_FlapDamping = 9f;

    [Tooltip("Seconds the flap is held open while a body is inside the gate.")]
    [SerializeField] private float m_HoldOpenTime = 0.05f;

    [Tooltip("Degrees the flap rattles against its stop when something is turned away.")]
    [SerializeField] private float m_RejectKick = 14f;

    [Tooltip("Seconds the reject flash takes to fade.")]
    [SerializeField] private float m_RejectFlashTime = 0.35f;

    [Header("Audio (optional)")]
    [SerializeField] private AudioClip m_PassClip;
    [SerializeField] private AudioClip m_RejectClip;

    // Every enabled gate, so a sweep can ask all of them without a physics query or a layer.
    private static readonly List<OneWayGate> s_Active = new List<OneWayGate>();

    // Tolerance on the sweep: faces that only touch, and motion that only grazes a corner,
    // are not entering the gate. Positions here are cell-snapped, so contact is exact.
    private const float k_Epsilon = 1e-4f;

    // Flap spring state (degrees, degrees/second), and how long it stays held open.
    private float m_FlapAngle;
    private float m_FlapVelocity;
    private float m_HoldOpenTimer;

    private float m_RejectTimer;
    private bool m_PlayerInside;

    /// <summary>+1 for a gate passable to the right, -1 for one passable to the left.</summary>
    public float DirectionSign => (int)m_Direction;

    /// <summary>Height of the gate in cells.</summary>
    public int HeightInCells => m_HeightInCells;

    /// <summary>World-space rectangle the gate occupies: one cell wide, HeightInCells tall.</summary>
    public Rect WorldRect
    {
        get
        {
            Vector2 p = transform.position;
            return new Rect(
                p.x - GridWorld.HalfCell,
                p.y - GridWorld.HalfCell,
                GridWorld.CellSize,
                m_HeightInCells * GridWorld.CellSize);
        }
    }

    // --- Unity Lifecycle --------------------------------------------------------

    private void Awake() => ApplyLayout();

    private void OnEnable()
    {
        s_Active.Add(this);
        GameManager.OnFullReset += ResetVisuals;
    }

    private void OnDisable()
    {
        s_Active.Remove(this);
        GameManager.OnFullReset -= ResetVisuals;
    }

    private void Update()
    {
        DetectPassage();
        UpdateFlap(Time.deltaTime);
        UpdateArrows(Time.deltaTime);
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        // Deferred: OnValidate may not touch renderers directly without Unity complaining.
        UnityEditor.EditorApplication.delayCall += () => { if (this != null) ApplyLayout(); };
    }

    private void OnDrawGizmos()
    {
        Rect r = WorldRect;
        Gizmos.color = new Color(m_ArrowColor.r, m_ArrowColor.g, m_ArrowColor.b, 0.8f);
        Gizmos.DrawWireCube(r.center, r.size);

        // An arrow through the gate in its pass direction, readable even with no art.
        float s = DirectionSign;
        Vector3 c = r.center;
        Vector3 tail = c - new Vector3(s * 0.4f, 0f);
        Vector3 head = c + new Vector3(s * 0.4f, 0f);
        Gizmos.DrawLine(tail, head);
        Gizmos.DrawLine(head, head + new Vector3(-s * 0.15f, 0.15f));
        Gizmos.DrawLine(head, head + new Vector3(-s * 0.15f, -0.15f));
    }
#endif

    // --- Rule -------------------------------------------------------------------

    /// <summary>
    /// True when this gate refuses motion along <paramref name="direction"/> — that is, when
    /// the motion has a horizontal component against the pass direction.
    /// </summary>
    public bool Refuses(Vector2 direction) => direction.x * DirectionSign < -k_Epsilon;

    /// <summary>
    /// Sweeps an axis-aligned box (centre <paramref name="origin"/>, full <paramref name="size"/>)
    /// along <paramref name="direction"/> for up to <paramref name="maxDistance"/>, and returns
    /// the first gate that would refuse it, or null. <paramref name="distance"/> is how far the
    /// box gets before touching that gate — 0 when it already overlaps it — and is
    /// <paramref name="maxDistance"/> when nothing refuses the move.
    ///
    /// Callers pass the same box and reach they sweep walls with, so a gate stops a body at
    /// exactly the point a wall in the same place would.
    /// </summary>
    public static OneWayGate FirstBlocking(
        Vector2 origin, Vector2 size, Vector2 direction, float maxDistance, out float distance)
    {
        distance = maxDistance;
        if (maxDistance <= 0f || direction.sqrMagnitude < k_Epsilon) return null;

        Vector2 dir = direction.normalized;
        Vector2 half = size * 0.5f;
        OneWayGate first = null;

        for (int i = 0; i < s_Active.Count; i++)
        {
            OneWayGate gate = s_Active[i];
            if (!gate.Refuses(dir)) continue;

            if (SweepEntry(origin, half, dir, gate.WorldRect, out float entry) && entry < distance)
            {
                distance = entry;
                first = gate;
            }
        }

        return first;
    }

    // Slab test of a moving box against a rectangle: the box is shrunk to its centre point
    // and the rectangle grown by the box's half-size, then the centre's ray is clipped
    // against each axis. Overlap is STRICT on both axes, so a body merely touching a face —
    // standing flush beside the gate, or passing level with its top edge — is not inside it.
    private static bool SweepEntry(Vector2 c, Vector2 half, Vector2 d, Rect r, out float entry)
    {
        float tMin = 0f;
        float tMax = float.PositiveInfinity;
        entry = 0f;

        if (!ClipAxis(c.x, d.x, r.xMin - half.x, r.xMax + half.x, ref tMin, ref tMax)) return false;
        if (!ClipAxis(c.y, d.y, r.yMin - half.y, r.yMax + half.y, ref tMin, ref tMax)) return false;

        entry = tMin;
        return true;
    }

    private static bool ClipAxis(float p, float d, float min, float max, ref float tMin, ref float tMax)
    {
        if (Mathf.Abs(d) < k_Epsilon)
            return p > min + k_Epsilon && p < max - k_Epsilon; // parallel: must already be inside

        float a = (min - p) / d;
        float b = (max - p) / d;
        if (a > b) (a, b) = (b, a);

        tMin = Mathf.Max(tMin, a);
        tMax = Mathf.Min(tMax, b);
        return tMin < tMax - k_Epsilon;
    }

    // --- Feedback ---------------------------------------------------------------

    /// <summary>
    /// Something tried to go through the wrong way and was turned away: flash the chevrons and
    /// rattle the flap against its stop. Presentation only — the refusal itself has already
    /// happened in the caller's sweep.
    /// </summary>
    public void PlayRejected()
    {
        m_RejectTimer = m_RejectFlashTime;

        // Kicked the way the refused body was pushing — against the pass direction — and left
        // to the spring to bounce back: a flap hitting its stop, not swinging open. The flap
        // hangs from its hinge, so positive Z rotation swings its free end to the right.
        // Impulse scaled by the spring's natural frequency so the peak is ~m_RejectKick degrees.
        m_FlapVelocity += -DirectionSign * m_RejectKick * Mathf.Sqrt(m_FlapStiffness);

        if (m_RejectClip != null) AudioManager.Instance?.PlaySfx(m_RejectClip);
    }

    // The flap swings open when the player's centre enters the gate's cells. Polled rather
    // than trigger-driven because the gate deliberately has no collider (see class docs).
    private void DetectPassage()
    {
        // Any player character holds the flap open (co-op levels have more than one).
        bool inside = false;
        var players = PlayerController.All;
        for (int i = 0; i < players.Count && !inside; i++)
        {
            PlayerController player = players[i];
            inside = player != null && player.isActiveAndEnabled &&
                     WorldRect.Contains((Vector2)player.transform.position);
        }

        if (inside)
        {
            if (!m_PlayerInside)
            {
                // Swing in the pass direction: a body is only ever inside after coming
                // through the right way, or from above/below, where a swing either way reads.
                m_FlapVelocity = DirectionSign * m_SwingAngle * Mathf.Sqrt(m_FlapStiffness);
                if (m_PassClip != null) AudioManager.Instance?.PlaySfx(m_PassClip);
            }
            m_HoldOpenTimer = m_HoldOpenTime;
        }

        m_PlayerInside = inside;
    }

    private void UpdateFlap(float dt)
    {
        if (m_Hinge == null) return;

        // While held, the spring pulls toward the open angle instead of shut, so the flap
        // stays up over the body passing beneath it and drops behind it once it is through.
        float rest = 0f;
        if (m_HoldOpenTimer > 0f)
        {
            m_HoldOpenTimer -= dt;
            rest = DirectionSign * m_SwingAngle;
        }

        // Semi-implicit Euler on a damped spring: stable at frame rates the game runs at.
        float accel = -m_FlapStiffness * (m_FlapAngle - rest) - m_FlapDamping * m_FlapVelocity;
        m_FlapVelocity += accel * dt;
        m_FlapAngle += m_FlapVelocity * dt;
        m_FlapAngle = Mathf.Clamp(m_FlapAngle, -m_SwingAngle - 15f, m_SwingAngle + 15f);

        m_Hinge.localRotation = Quaternion.Euler(0f, 0f, m_FlapAngle);
    }

    private void UpdateArrows(float dt)
    {
        if (m_Arrows == null) return;

        float pulse = Mathf.Lerp(m_ArrowPulseMin, 1f,
            0.5f + 0.5f * Mathf.Sin(Time.time * m_ArrowPulseRate * Mathf.PI * 2f));
        Color c = m_ArrowColor;
        c.a *= pulse;

        if (m_RejectTimer > 0f)
        {
            m_RejectTimer -= dt;
            float k = Mathf.Clamp01(m_RejectTimer / Mathf.Max(m_RejectFlashTime, 0.01f));
            c = Color.Lerp(c, m_RejectColor, k);
        }

        m_Arrows.color = c;
    }

    private void ResetVisuals()
    {
        m_FlapAngle = 0f;
        m_FlapVelocity = 0f;
        m_HoldOpenTimer = 0f;
        m_RejectTimer = 0f;
        m_PlayerInside = false;
        if (m_Hinge != null) m_Hinge.localRotation = Quaternion.identity;
    }

    // --- Layout -----------------------------------------------------------------

    /// <summary>
    /// Lays the art out over <see cref="HeightInCells"/> cells and faces it in the pass
    /// direction. Called on Awake, on every inspector change, and by the prefab builder.
    /// </summary>
    public void ApplyLayout()
    {
        float height = m_HeightInCells * GridWorld.CellSize;
        float bottom = -GridWorld.HalfCell;
        float top = bottom + height;
        bool mirror = m_Direction == PassDirection.Left;

        if (m_Hinge != null)
            m_Hinge.localPosition = new Vector3(0f, top - 0.06f, 0f);

        if (m_Flap != null)
        {
            // Hung from the hinge: the flap's sprite pivots on its top edge, so its local
            // origin is the hinge itself and it hangs down the gate's full height.
            m_Flap.transform.localPosition = Vector3.zero;
            m_Flap.drawMode = SpriteDrawMode.Sliced;
            m_Flap.size = new Vector2(m_FlapWidth, height - 0.14f);
        }

        if (m_Arrows != null)
        {
            m_Arrows.transform.localPosition = new Vector3(0f, bottom + height * 0.5f, 0f);
            m_Arrows.drawMode = SpriteDrawMode.Tiled;
            m_Arrows.size = new Vector2(GridWorld.CellSize, height);
            m_Arrows.flipX = mirror;
        }

        // A hair toward the camera: the rails share the flap's sorting order and must cover
        // the flap's hinged end rather than tie with it.
        if (m_TopRail != null)
            m_TopRail.transform.localPosition = new Vector3(0f, top - 0.06f, -0.01f);

        if (m_BottomRail != null)
            m_BottomRail.transform.localPosition = new Vector3(0f, bottom + 0.06f, -0.01f);
    }
}
