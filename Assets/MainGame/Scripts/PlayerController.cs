using ModernLevelSelection;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Drives the player character during a timeline execution turn using a
/// deterministic, fixed-distance command system. Each command (Left, Right,
/// Jump, JumpRight, JumpLeft) travels an exact number of units every execution,
/// independent of frame rate or physics timing. The execution loop is
/// coroutine-based — each command completes fully before the next begins.
///
/// Combined commands: a Jump followed immediately by Right or Left in the
/// sequence is interpreted as a directional jump (JumpRight / JumpLeft).
/// </summary>
[RequireComponent(typeof(Rigidbody2D))]
public class PlayerController : MonoBehaviour
{
    /// <summary>
    /// The player character input is currently aimed at. In a single-character level this is
    /// simply the player. In a co-op level (more than one PlayerController in the scene — see
    /// <see cref="PlayerParty"/>) it is the SELECTED character, and it changes when the switch
    /// key is pressed. Code that has to consider every character — hazards, gates, cannons —
    /// should iterate <see cref="All"/> instead.
    /// </summary>
    public static PlayerController Instance { get; private set; }

    private static readonly List<PlayerController> s_All = new List<PlayerController>();

    /// <summary>Every player character that has woken up in the loaded scene.</summary>
    public static IReadOnlyList<PlayerController> All => s_All;

    // Domain reload may be disabled in the editor; statics must not leak between play sessions.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        s_All.Clear();
        Instance = null;
    }

    /// <summary>Called by <see cref="PlayerParty"/> when the selected character changes.</summary>
    internal static void SetActiveCharacter(PlayerController player)
    {
        if (player != null && player.m_Rigidbody != null) Instance = player;
    }

    [Header("Co-op")]
    [Tooltip("Order of this character in a co-op level: 0 is Player 1 (selected when the level " +
             "starts), 1 is Player 2. Ignored in a level with a single character.")]
    [SerializeField] private int m_PartySlot;

    /// <summary>Authored co-op order. See <see cref="PlayerParty"/>.</summary>
    public int PartySlot => m_PartySlot;

    // Which SequenceManager queue this character executes. Always 0 outside co-op.
    private int m_SequenceSlot;

    /// <summary>World-space bounds of the player's collider. Hazards (e.g. lasers)
    /// use this for hit tests so they measure against the whole body, not the
    /// foot pivot at <see cref="Transform.position"/>.</summary>
    public Bounds ColliderBounds =>
        m_Collider != null ? m_Collider.bounds : new Bounds(transform.position, Vector3.one);

    [Header("Command Settings")]
    [Tooltip("Horizontal distance (units) the player travels per Left or Right command.")]
    [SerializeField] private float m_MoveDistancePerCommand = 2f;

    [Tooltip("Duration (seconds) to complete one Left or Right command.")]
    [SerializeField] private float m_MoveDuration = 0.4f;

    [Tooltip("Peak height (units) of a Jump command. Vertical velocity is derived from this and gravity.")]
    [SerializeField] private float m_JumpHeight = 3f;

    [Tooltip("Horizontal distance (units) traveled during a JumpRight or JumpLeft command.")]
    [SerializeField] private float m_JumpForwardDistance = 2f;

    [Tooltip("Duration (seconds) to complete a Jump command.")]
    [SerializeField] private float m_JumpDuration = 0.6f;

    [Tooltip("Pause (seconds) between commands so the player can see each action clearly.")]
    [SerializeField] private float m_BeatGapTime = 0.05f;

    [Tooltip("Seconds the push animation stays on screen. The brick starts sliding on the " +
             "same frame the shove starts, so this no longer delays the push — it only sets " +
             "how long the clip is held before Byte returns to idle. Set it to the push " +
             "clip's own length (five frames at 10 fps = 0.5s) for exactly one complete " +
             "shove. The command still lasts as long as the brick's slide and fall take, " +
             "so a value under that costs nothing; 0 skips the shove entirely.")]
    [SerializeField] private float m_PushWindUpTime = 0.5f;

    [Header("Ground Check")]
    [Tooltip("All layers that count as walkable ground / solid walls (Ground, Laser, etc.).")]
    [SerializeField] private LayerMask[] m_GroundLayers;

    // Cached union of m_GroundLayers, computed once in Awake. The previous
    // property recomputed this every ground/wall check by looping the array.
    private int m_WalkableMask;
    private LayerMask WalkableMask => m_WalkableMask;

    [Header("Falling")]
    [Tooltip("Downward acceleration (units/sec²) while falling. A pure script value — the " +
             "body is kinematic and ignores Physics2D.gravity entirely.")]
    [SerializeField] private float m_FallGravity = 40f;

    [Tooltip("Terminal fall speed (units/sec).")]
    [SerializeField] private float m_MaxFallSpeed = 25f;

    [Tooltip("Abandon a fall after this many seconds — the player is over the void.")]
    [SerializeField] private float m_FallTimeout = 6f;

    [Tooltip("How far (units) the player has to drop below the height a descent began at " +
             "before the ground-pound dive clip replaces the jump clip. A jump that lands " +
             "back on its own level never descends past its launch height at all, so this " +
             "keeps the dive for drops the arc could not finish — over a pit, off a ledge, " +
             "or onto a platform well below.")]
    [SerializeField] private float m_GroundPoundDropDistance = 0.5f;

    [Tooltip("Peak height (units) of the small hop the player makes when a step walks off a " +
             "ledge into empty space. Set to 0 to step off flat.")]
    [SerializeField] private float m_LedgeHopHeight = 1.2f;

    [Tooltip("Scales the gravity the ledge hop arcs under, relative to Fall Gravity. 1 keeps " +
             "the hop and the fall on one continuous curve. Below 1 makes the hop floatier " +
             "and slower; above 1 snappier. Duration is derived — it is not a separate knob.")]
    [SerializeField] private float m_LedgeHopGravityScale = 1f;

    // Thickness of the probe used to detect ground directly under the player. Matches
    // the equivalent constant in PushBrick so the brick and the player agree on what
    // "supported" means.
    private const float k_GroundProbeThickness = 0.05f;

    // Footprint probes are shrunk by this factor so a surface the player is merely
    // resting flush against never reads as an obstacle blocking the next cell.
    private const float k_ProbeShrink = 0.9f;

    [Header("Portal Spawn / Exit")]
    [Tooltip("Seconds the spawn spin-in and the doorway spin-out each take.")]
    [SerializeField] private float m_PortalDuration = 1f;

    [Tooltip("Full turns the player spins through during a portal animation.")]
    [SerializeField] private float m_PortalSpins = 3f;

    [Tooltip("Effect burst spawned at the door's interaction point once the player has " +
             "spun out of the level there. Optional. A particle prefab — it is destroyed " +
             "automatically once its systems have finished, so it needs no self-cleanup.")]
    [SerializeField] private GameObject m_DoorEnterEffect;

    [Tooltip("Uniform scale applied to the door effect when it spawns. The stock FX packs are " +
             "authored for a far larger world than this one — Flash_magic_ellow_blue throws " +
             "particles 13 units wide, against a 1-unit grid cell — so a burst meant for a " +
             "doorway has to be shrunk here rather than used at 1. 0.2 puts it at about two " +
             "and a half cells, a little wider than the player.")]
    [SerializeField] private float m_DoorEnterEffectScale = 0.2f;

    [Tooltip("Seconds the player waits, invisible, on the entry door's arrival point before " +
             "spinning in, so they read as coming out of the doorway rather than being " +
             "there as the level opens.")]
    [SerializeField] private float m_SpawnDoorLead = 0.15f;

    [Header("Interaction")]
    [Tooltip("Radius of the overlap circle used to detect interactable objects.")]
    [SerializeField] private float m_InteractRadius = 0.5f;
    [SerializeField] private LayerMask m_InteractLayer;

    [Header("References")]

    [Tooltip("Explosion spawned at the player's position when a hazard kills them. Assign " +
             "ByteDeathExplosion — the CFXR3 Fire Explosion B variant scaled down for this " +
             "one-unit grid, with the pack's own camera shake turned off so it doesn't fight " +
             "the CameraController shake below.")]
    [SerializeField] private GameObject m_DeathExplosion;

    [Tooltip("Debris spawned alongside the explosion. Assign ByteDeathDebris — the particle " +
             "systems that throw Byte's five body pieces out under gravity and bounce them " +
             "off the ground. Optional; the explosion plays on its own without it.")]
    [SerializeField] private GameObject m_DeathDebris;

    [SerializeField] private float m_DeathShakeMagnitude = 0.2f;
    [SerializeField] private float m_DeathShakeDuration = 0.4f;

    [Tooltip("Drives the player's sprite-sheet animations (idle / run / jump / push). Auto-fetched if left empty.")]
    [SerializeField] private PlayerAnimator m_Animator;

    [Tooltip("Byte's own sprite. Switched off for the length of a death so the explosion and " +
             "the flying pieces read as the body coming apart, and back on at respawn. " +
             "Auto-fetched if left empty.")]
    [SerializeField] private SpriteRenderer m_SpriteRenderer;

    [Header("Walk VFX")]
    [Tooltip("Dust effect prefab puffed out at the player's feet on every cell of a walk, " +
             "at the cell being LEFT rather than the one being entered, so the puff trails " +
             "behind the body instead of appearing under it. Optional. Should carry a " +
             "OneShotEffect. Mirrored to face the way the player is walking.")]
    [SerializeField] private GameObject m_WalkDust;

    [Header("Jump VFX")]
    [Tooltip("Dust effect prefab spawned at the player's feet when a jump takes off. Optional. Should carry a OneShotEffect.")]
    [SerializeField] private GameObject m_JumpStartDust;

    [Tooltip("Dust effect prefab spawned at the player's feet when a jump lands. Optional. Should carry a OneShotEffect.")]
    [SerializeField] private GameObject m_JumpEndDust;

    [Header("Cannon Flight")]
    [Tooltip("Full turns the body tumbles through over a cannon flight. The spin is what " +
             "sells the shot as a launch rather than a glide: a body that keeps its feet " +
             "under it the whole way across reads as being carried. Always a whole number " +
             "of turns over the flight, so the player is upright again on landing however " +
             "long the shot was. 0 disables the tumble.")]
    [SerializeField] private float m_CannonSpinTurns = 2f;

    [Tooltip("Streak drawn behind the body for the length of a cannon flight, and only " +
             "then — it is switched on as the shot leaves the barrel and stops emitting on " +
             "landing, so it never smears behind an ordinary walk. Built and wired by " +
             "Tools ? Cannon ? Build Everything; leave empty for no trail.")]
    [SerializeField] private TrailRenderer m_CannonTrail;

    [Header("Feel")]

    // These carry no PunchDistance on purpose. The body is a kinematic Rigidbody2D driven
    // by MovePosition, so a shove written onto its transform is overwritten by the next
    // physics sync — the squash channel is the one that reads on the player. The camera
    // shake and the world impulse are what carry the weight of an impact out into the level.

    [Tooltip("Played the moment a jump takes off. Stretches the body upward — the squash " +
             "axis is horizontal, so it goes tall and thin — and ticks the pad.")]
    [SerializeField] private FeelPreset m_JumpFeel = new FeelPreset
    {
        Haptic = HapticPattern.LightImpact,
        SquashAmount = 0.09f,
        PunchDuration = 0.18f,
        PunchFrequency = 1.2f,
    };

    [Tooltip("Played when a jump or a fall puts the feet back down. The one that does the " +
             "most work in the whole game: the body flattens, the ground props jolt, and a " +
             "two-frame hold sells the weight.")]
    [SerializeField] private FeelPreset m_LandFeel = new FeelPreset
    {
        CameraShake = new CameraShakeSettings(0.1f, 0.2f),
        Haptic = HapticPattern.MediumImpact,
        FreezeDuration = 0.035f,
        FreezeTimeScale = 0.05f,
        SquashAmount = 0.14f,
        PunchDuration = 0.22f,
        PunchFrequency = 1.6f,
        ImpulseStrength = 0.7f,
        ImpulseRadius = 2.2f,
    };

    [Tooltip("Played on the frame the player is blown apart. No squash — the body is " +
             "switched off on that same frame and the debris takes over — so this is all " +
             "hold, buzz, red screen and shockwave through the surrounding props. The " +
             "double blink is what makes it read as an alarm rather than as an impact; " +
             "drop Flash Count to 1 for a single wash, or the alpha to 0 to switch the " +
             "red off entirely.")]
    [SerializeField] private FeelPreset m_DeathFeel = new FeelPreset
    {
        Haptic = HapticPattern.Failure,
        FreezeDuration = 0.1f,
        FreezeTimeScale = 0.02f,
        ImpulseStrength = 1.8f,
        ImpulseRadius = 5f,
        // Not pure red and not opaque: the level has to stay readable through it, or the
        // flash reads as the game having cut to a colour rather than as a hit.
        FlashColor = new Color(1f, 0.12f, 0.1f, 0.5f),
        FlashHold = 0.04f,
        FlashFade = 0.16f,
        FlashCount = 2,
    };

    [Tooltip("Played on the touch that wins the level. A rising double pulse, no shake — " +
             "the exit animation owns the screen from here.")]
    [SerializeField] private FeelPreset m_WinFeel = new FeelPreset
    {
        Haptic = HapticPattern.Success,
        ImpulseStrength = 0.8f,
        ImpulseRadius = 3f,
    };

    private Rigidbody2D m_Rigidbody;
    private Collider2D m_Collider;
    private bool m_IsDead;   // true while the death animation/reset is playing

    private int m_MaxTimeIndex;        // snapshotted from source at turn start
    private int m_CurrentCommandIndex; // index of the command currently executing
    private bool m_IsGamePlaying;

    /// <summary>
    /// Fired as each queued command begins executing, with its index in the sequence.
    /// Drawn by <see cref="PlayerInputUIHelper"/> as the fill on the slot being run.
    /// </summary>
    public static event System.Action<int> OnCommandStarted;

    /// <summary>
    /// Fired when a command's own motion has finished, with its index in the sequence. Not
    /// fired for a command cut short by an abort — the turn-end clear covers that.
    /// </summary>
    public static event System.Action<int> OnCommandFinished;
    private Coroutine m_ExecutionCoroutine;  // stored so it can be stopped on abort
    private Coroutine m_EndTurnCoroutine;    // stored so checkpoint can cancel a pending reset

    // Whether hazards (laser, spikes) can currently affect the player. The rule is
    // simply "is the player a live body standing in the level" — it is NOT tied to the
    // turn system, so if a beam touches the player it kills them whether a turn is
    // running, the lever has parked them on a moving platform, or they were dragged
    // there in the editor. Starts true and is suspended only while the player is not a
    // normal body: mid-death, mid-win, or riding a scripted waypoint route with their
    // collider switched off (where the hit tests would read disabled-collider bounds).
    private bool m_IsHazardable = true;

    private Vector3 m_StartPosition;
    private Vector3 m_OriginalScale;   // spawn facing — restored on respawn so a left-facing death doesn't persist

    // --- Motion state -----------------------------------------------------------
    // The body is kinematic, so linearVelocity is always zero and can no longer tell
    // the animator or the footstep loop what the player is doing. These flags carry
    // that information instead, set by whichever routine currently owns the body.

    private bool m_IsWalking;    // mid-step of a horizontal command
    private bool m_IsAirborne;   // mid-jump arc, or falling
    private bool m_IsPushing;    // holding position while a PushBrick's routine slides it

    // True once a descent has carried the player m_GroundPoundDropDistance below the height
    // it started at — the jump arc ran out with no platform under it, a step walked off a
    // ledge, or the ground left from under a standing player. Latched for the rest of that
    // descent and cleared on landing, so the dive pose is held all the way down rather than
    // flickering against the jump clip.
    private bool m_IsGroundPounding;

    // How far the current passive (FixedUpdate) drop has fallen. Accumulated rather than
    // measured against the transform because MovePosition is deferred to the physics step —
    // reading position back in the same FixedUpdate returns the value from before the move.
    private float m_PassiveFallDistance;

    /// <summary>
    /// True while the player's feet are off the ground — mid-jump arc, or falling. Read by
    /// effects that want to land with the player rather than go off in mid-air.
    /// </summary>
    public bool IsAirborne => m_IsAirborne;

    /// <summary>True while the player is in the long straight drop that plays the
    /// ground-pound dive — a jump whose arc ended with nothing underneath it, or any
    /// other fall that has run past <c>m_GroundPoundDropDistance</c>.</summary>
    public bool IsGroundPounding => m_IsGroundPounding;

    /// <summary>
    /// True while a command sequence is being executed. Read by level objects that are only
    /// allowed to act on a player who is part-way through an attempt — a
    /// <see cref="CannonLauncher"/> must not swallow a player who is merely standing on its
    /// cell between turns.
    /// </summary>
    public bool IsExecuting => m_IsGamePlaying;

    /// <summary>Index of the command running now, or -1 between runs. Drawn by the co-op queue HUD.</summary>
    public int CurrentCommandIndex => m_IsGamePlaying ? m_CurrentCommandIndex : -1;

    /// <summary>
    /// True while a run is in progress AND a level interactable may cut it short with
    /// <see cref="ResetAtCheckpoint"/> — the queued commands own the body and nothing else
    /// does. False mid-death, on the way out through the door, through a portal, in a cannon
    /// flight or while an external ride owns the player: those flows finish on their own, and
    /// aborting under them would leave them half-done (the same list
    /// <see cref="BeginExternalRide"/> refuses).
    /// </summary>
    public bool CanInterruptRun =>
        m_IsGamePlaying && !m_IsDead && !m_IsWinning && !m_IsPortalAnimating
        && !m_IsRidingCannon && !m_IsRidden;

    // True from the moment a cannon catches the player to the moment the flight puts them
    // back down. A second cannon cannot already reach a rider — the collider is off for the
    // length of the ride, so nothing overlaps it — but the flag says so outright rather than
    // resting on that, and it keeps a cannon from re-entering its own routine.
    private bool m_IsRidingCannon;

    /// <summary>True from a cannon catching the player until the flight lands them.</summary>
    public bool IsRidingCannon => m_IsRidingCannon;

    // True while a command/transport routine is driving the body. Blocks the passive
    // settle in FixedUpdate so the two never issue MovePosition in the same step.
    private bool m_IsScriptedMotion;

    // True while something outside the player owns the body and is writing its position
    // every physics step — a Lift carrying it between floors. Distinct from
    // m_IsScriptedMotion, which any of the player's own routines also set: this one says
    // the body is not the player's to move, so a second owner can be turned away.
    private bool m_IsRidden;

    // Whether a turn was actually in flight when the current ride began. A ride that
    // interrupted a run owes it the rest of its commands; a ride that picked the player up
    // while input was being re-entered — parked on a platform by a checkpoint lever — owes
    // it nothing, and starting an execution loop there would run a sequence the player is
    // still typing.
    private bool m_RideInterruptedTurn;

    // Set the moment the player touches the open door and never cleared — the level is on
    // its way out. Guards against a second win starting while the portal is still drawing
    // the player into the doorway; the door's collider spans the whole opening, so the
    // travel through it would otherwise re-trigger the win every frame.
    private bool m_IsWinning;

    // Wall-clock cap on the travel into the doorway, so a mis-placed interaction point can
    // never leave the player stepping towards a door that ends the level.
    private const float k_DoorApproachTimeout = 3f;

    // True while the spawn / exit portal animation owns the transform and the sprite.
    // Everything that reads the collider has to stand down for it: the body is spinning
    // and scaling through zero, so ground probes and hazard tests would be measuring a
    // shape the player doesn't really have.
    private bool m_IsPortalAnimating;

    // Set the moment an arrival begins, by whichever of the two openings is running it. Start
    // reads it to know the entry door has already brought this player in — the normal order
    // for a player left disabled in the scene, whose Start only runs once the door enables it.
    private bool m_IsEnteringFromDoor;

    // The level's entry door, and whether it has been looked for yet — a death brings the
    // player back in through it, and a level without one is a valid answer worth caching too.
    private LevelEntryDoor m_EntryDoor;
    private bool m_EntryDoorResolved;

    // Carried across FixedUpdate calls by the passive settle.
    private float m_PassiveFallSpeed;

    // Downward speed the ledge hop was travelling at when its arc ended, handed to the
    // fall that follows so the drop continues the curve instead of restarting from rest.
    private float m_HopExitFallSpeed;

    // Reusable buffers + filters for physics queries. Reusing these avoids the
    // per-call array allocation of the Physics2D.*All() overloads, which was
    // generating continuous GC garbage every frame (CheckSpikeOverlap runs in Update).
    private readonly List<Collider2D> m_OverlapResults = new List<Collider2D>();
    private ContactFilter2D m_NoFilter;       // all layers, includes triggers (matches *All defaults)
    private ContactFilter2D m_InteractFilter; // m_InteractLayer only
    private ContactFilter2D m_GroundFilter;   // WalkableMask, solid colliders only — the belt probe

    // Cells a conveyor carry has already crossed this beat. Reused so a carry allocates
    // nothing; see RideConveyors for why it exists.
    private readonly HashSet<Vector2Int> m_ConveyorVisited = new HashSet<Vector2Int>();

    // Backstop on how far one beat's conveyor carry can go. The visited-cell rule already
    // ends every carry; this only guards against a level that somehow defeats it.
    private const int k_MaxConveyorCells = 128;

    // --- Unity Lifecycle --------------------------------------------------------

    private void Awake()
    {
        // Not a singleton any more: a co-op level holds one PlayerController per character.
        // The first to wake becomes Instance until PlayerParty selects Player 1 explicitly.
        if (!s_All.Contains(this)) s_All.Add(this);

        m_Rigidbody = GetComponent<Rigidbody2D>();
        m_Collider = GetComponent<Collider2D>();
        if (m_Animator == null) m_Animator = GetComponent<PlayerAnimator>();
        if (m_SpriteRenderer == null) m_SpriteRenderer = GetComponent<SpriteRenderer>();
        // Snapped, so a spawn the designer nudged off-grid in the scene doesn't seed a
        // fractional offset into every command of every turn.
        m_StartPosition = GridWorld.SnapToCell(transform.position);
        // A zero authored scale is treated as 1: the arrival animation writes fractions of
        // this scale, so capturing a zero would multiply every frame of the spin — and every
        // frame of normal play after it — down to nothing, leaving an invisible player with
        // no way back. Zero is a plausible thing to find here, since hiding the player at the
        // start of a level is exactly what the entry door's opening does for real.
        m_OriginalScale = transform.localScale;
        if (m_OriginalScale.x == 0f || m_OriginalScale.y == 0f)
            m_OriginalScale = Vector3.one;

        // Force the body kinematic. Movement is entirely scripted: every command steps a
        // whole number of cells and every fall ends on a cell top, so the player can only
        // ever come to rest on the grid. As a dynamic body the solver owned the transform
        // between snaps — contact depenetration, friction and gravity each nudged it to a
        // fractional position that nothing corrected until the command ended.
        m_Rigidbody.bodyType = RigidbodyType2D.Kinematic;
        m_Rigidbody.linearVelocity = Vector2.zero;
        m_Rigidbody.angularVelocity = 0f;

        // REQUIRED. Kinematic bodies ignore static and other kinematic colliders by
        // default, which silences OnTrigger/OnCollision callbacks against them. The door,
        // collectables, key slots and touch triggers are all static — without this the
        // level can't even be won.
        m_Rigidbody.useFullKinematicContacts = true;

        // Cache the walkable layer union once — m_GroundLayers never changes at runtime.
        int combined = 0;
        if (m_GroundLayers != null)
            foreach (LayerMask lm in m_GroundLayers) combined |= lm.value;
        m_WalkableMask = combined;

        m_NoFilter = ContactFilter2D.noFilter;
        m_InteractFilter = new ContactFilter2D { useTriggers = true };
        m_InteractFilter.SetLayerMask(m_InteractLayer);

        m_GroundFilter = new ContactFilter2D { useTriggers = false };
        m_GroundFilter.SetLayerMask(m_WalkableMask);

        if (Instance == null) Instance = this;

        // A character left disabled in the scene (entry-door levels) wakes only when the door
        // delivers it, so the party re-applies its selection once it is a usable body.
        PlayerParty.NotifyMemberAwake(this);
    }

    private void OnDestroy()
    {
        s_All.Remove(this);
        if (Instance == this) Instance = s_All.Count > 0 ? s_All[0] : null;
    }

    // The level's opening belongs to the entry door when the level has one: it fades the
    // screen up, opens itself, and only then enables this player and calls
    // EnterFromDoorRoutine. Nothing to do here in that case beyond standing down — and not
    // even that once the door has already started the arrival, which is the normal order for
    // a player left disabled in the scene, since Start runs a beat after being enabled.
    //
    // A level with no entry door still runs its own intro from here.
    private void Start()
    {
        if (m_IsEnteringFromDoor) return;

        if (SceneObjects.FindInActiveScene<LevelEntryDoor>() != null)
        {
            HideForArrival();
            return;
        }

        StartCoroutine(SpawnPortalRoutine());
    }

    private void OnValidate()
    {
        if (m_MoveDistancePerCommand <= 0f) m_MoveDistancePerCommand = 2f;
        if (m_MoveDuration <= 0f) m_MoveDuration = 0.4f;
        if (m_JumpHeight <= 0f) m_JumpHeight = 3f;
        if (m_JumpForwardDistance <= 0f) m_JumpForwardDistance = 2f;
        if (m_JumpDuration <= 0f) m_JumpDuration = 0.6f;
        if (m_BeatGapTime < 0f) m_BeatGapTime = 0f;
        if (m_FallGravity <= 0f) m_FallGravity = 40f;
        if (m_MaxFallSpeed <= 0f) m_MaxFallSpeed = 25f;
        if (m_FallTimeout <= 0f) m_FallTimeout = 6f;
        if (m_LedgeHopHeight < 0f) m_LedgeHopHeight = 0f;
        if (m_LedgeHopGravityScale <= 0f) m_LedgeHopGravityScale = 1f;
        if (m_InteractRadius <= 0f) m_InteractRadius = 0.5f;
        if (m_PortalDuration <= 0f) m_PortalDuration = 1f;
        if (m_PortalSpins <= 0f) m_PortalSpins = 3f;
        if (m_PushWindUpTime < 0f) m_PushWindUpTime = 0f;
        if (m_DoorEnterEffectScale <= 0f) m_DoorEnterEffectScale = 0.2f;
        if (m_SpawnDoorLead < 0f) m_SpawnDoorLead = 0f;
    }

    // Animation-only update — movement is driven by coroutines, not Update
    private void Update()
    {
        // Mid-death the body is hidden and the debris stands in for it; there is no
        // sprite on screen for the animation state machine to drive.
        if (m_IsDead) return;

        // Same for the portal spin: it holds the player on the idle clip, and every check
        // below reads a collider that is mid-spin and mid-scale.
        if (m_IsPortalAnimating) return;

        // Animation runs even between turns so the player idles while standing.
        UpdateAnimationState();

        // Sweep for spikes whenever the player is a live body, not just mid-turn — a
        // moving spike, or a platform carrying the player onto one, counts the same
        // whether or not a command sequence happens to be running.
        if (m_IsHazardable) CheckSpikeOverlap();

        // Re-tested rather than folded into the line above: a spike death clears
        // m_IsHazardable, and this must not start a second death on the same frame.
        if (m_IsHazardable) CheckLiveFloor();

        // Co-op: the footstep loop is one sound shared by every character, so the party mixes
        // all of them (see PlayerParty.LateUpdate) instead of each one switching it on and off.
        if (PlayerParty.Coop != null) return;

        // m_IsWinning keeps the footstep loop running for the walk into the doorway —
        // that walk happens after the turn was aborted, so m_IsGamePlaying is already
        // false by then and this guard would otherwise mute it.
        if (!m_IsGamePlaying && !m_IsWinning)
        {
            AudioManager.Instance?.SetWalking(false);
            return;
        }
        UpdateWalkAudio();
    }

    // Keeps the player resting on a surface when no command is running. A kinematic
    // body has no gravity of its own, so without this the player would hover in place
    // when the ground leaves from under them — a moving platform sliding away, or a
    // brick pushed out from beneath their feet between turns.
    //
    // Deliberately inert while a routine owns the body (m_IsScriptedMotion): two
    // MovePosition calls in one physics step would fight each other.
    private void FixedUpdate()
    {
        if (m_IsDead || m_IsScriptedMotion || m_IsPortalAnimating) { m_PassiveFallSpeed = 0f; return; }

        if (CheckIsGrounded())
        {
            m_PassiveFallSpeed = 0f;
            m_PassiveFallDistance = 0f;
            m_IsAirborne = false;
            m_IsGroundPounding = false;
            return;
        }

        // First ungrounded step of this drop — start its distance tally from zero.
        if (!m_IsAirborne) m_PassiveFallDistance = 0f;

        m_PassiveFallSpeed = Mathf.Min(
            m_PassiveFallSpeed + m_FallGravity * Time.fixedDeltaTime, m_MaxFallSpeed);

        float step = m_PassiveFallSpeed * Time.fixedDeltaTime;
        float drop = GroundDistanceBelow(step);

        if (drop > 0f)
        {
            m_IsAirborne = true;
            m_Rigidbody.MovePosition(m_Rigidbody.position + Vector2.down * drop);

            m_PassiveFallDistance += drop;
            if (m_PassiveFallDistance > m_GroundPoundDropDistance) m_IsGroundPounding = true;
        }

        // A surface stopped the fall short of the full step ? landed. Settle on the cell.
        if (drop < step)
        {
            m_PassiveFallSpeed = 0f;
            m_PassiveFallDistance = 0f;
            m_IsAirborne = false;
            m_IsGroundPounding = false;
            SnapToGrid();
        }
    }

    // Chooses the animation clip each frame. Reads the motion flags rather than
    // linearVelocity, which is permanently zero on a kinematic body driven by
    // MovePosition — velocity checks here used to leave the player idling mid-walk.
    private void UpdateAnimationState()
    {
        // An ally robot drawn with its own art (RobotAbility skin) switches the animator off.
        if (m_Animator == null || !m_Animator.enabled) return;

        // Ground pound outranks the jump clip: it is only ever set while airborne, and it
        // means this descent is no longer the back half of an arc that lands where it left.
        if (m_IsGroundPounding)
            m_Animator.Play(PlayerAnimState.GroundPound);
        else if (m_IsAirborne || !CheckIsGrounded())
            m_Animator.Play(PlayerAnimState.Jump);
        // Ahead of the walk clip because a push happens INSTEAD of the step that ran into
        // the brick — the player holds position while the brick's routine slides it, so
        // m_IsWalking is already false and the walk clip would fall through to idle.
        else if (m_IsPushing)
            m_Animator.Play(PlayerAnimState.Push);
        else if (m_IsWalking)
            m_Animator.Play(PlayerAnimState.Run);
        else
            m_Animator.Play(PlayerAnimState.Idle);
    }

    // Drives the looping footstep sound: on only while stepping along the ground, so
    // it stays silent through the airborne portion of a jump or a fall.
    private void UpdateWalkAudio()
    {
        AudioManager.Instance?.SetWalking(m_IsWalking && !m_IsAirborne);
    }

    // --- Public API -------------------------------------------------------------

    /// <summary>
    /// Starts the execution turn. Called by <see cref="GameManager.OnPlayClicked"/>.
    /// Launches the coroutine-based command loop.
    /// </summary>
    public void OnGamePlayStart()
    {
        if (SequenceManager.Instance == null || !SequenceManager.Instance.CanExecute)
        {
            Debug.LogError("[PlayerController] Cannot start ? no sequence source or sequence is empty.", this);
            return;
        }

        // Each character runs its own queue. A character with nothing queued in a co-op run
        // gets a zero-length loop: it stands where it is and reports finished at once.
        PlayerParty party = PlayerParty.Coop;
        m_SequenceSlot = party != null ? party.IndexOf(this) : 0;
        m_MaxTimeIndex = party != null
            ? SequenceManager.Instance.GetSequenceLength(m_SequenceSlot)
            : SequenceManager.Instance.SequenceLength;
        m_IsGamePlaying = true;
        m_IsHazardable = true;

        // Cleared here rather than only at the end of a flight, so a ride cut short by a
        // level reset cannot leave the flag latched and every cannon in the level dead for
        // the rest of the session.
        m_IsRidingCannon = false;

        m_ExecutionCoroutine = StartCoroutine(ExecutionLoop());
    }

    /// <summary>
    /// Immediately stops execution, teleports the player to <paramref name="checkpointPosition"/>,
    /// updates the start position so future turn-ends reset here, then re-enables input.
    /// Called by <see cref="InputResetter"/> when the player interacts with a checkpoint.
    /// </summary>
    public void ResetAtCheckpoint(Vector3 checkpointPosition)
    {
        AbortExecution();
        // The turn is over, but the player is NOT out of the level — they keep standing
        // exactly where they are. PlatformLever uses this to park them ON a moving
        // platform and then starts it patrolling, so the world goes on moving them
        // around while input is being re-entered. Hazards must stay ARMED here, or that
        // platform carries them straight through a laser untouched.
        m_IsHazardable = true;
        Time.timeScale = 1f;
        Time.fixedDeltaTime = 0.02f;
        // Do NOT update m_StartPosition ? death and turn-end still reset to the
        // original spawn. The checkpoint only repositions the player for this turn.
        // Snapped, because the checkpoint is an authored scene transform and nothing
        // guarantees the designer placed it exactly on a cell. Dropping the player onto a
        // fractional X here would put every later command half a cell out of step.
        m_Rigidbody.position = GridWorld.SnapToCell((Vector2)checkpointPosition);
        m_PassiveFallSpeed = 0f;

        // Co-op: the run belongs to the whole team, and StopExecution below clears every
        // character's queue — so the others stop where they stand too, rather than playing
        // out empty beats and then dragging everyone back to spawn.
        PlayerParty.Coop?.HaltOthersInPlace(this);

        GameManager.Instance?.StopExecution();
    }

    /// <summary>
    /// Aborts the current execution turn and smoothly moves the player through
    /// <paramref name="waypoints"/> in order. Input is locked until the movement
    /// finishes, at which point the normal end-of-turn flow resumes.
    /// </summary>
    public void StartWaypointTransport(Transform[] waypoints, float speed)
    {
        AbortExecution();
        StartCoroutine(WaypointTransportRoutine(waypoints, speed));
    }

    private IEnumerator WaypointTransportRoutine(Transform[] waypoints, float speed)
    {
        m_IsScriptedMotion = true;
        // Hazards go quiet for the scripted ride: the collider is off, so their hit
        // tests would be reading a disabled collider's bounds.
        m_IsHazardable = false;
        if (m_Collider != null) m_Collider.enabled = false;

        foreach (Transform target in waypoints)
        {
            if (target == null) continue;

            float xDir = target.position.x - transform.position.x;
            if (!Mathf.Approximately(xDir, 0f))
                transform.localScale = new Vector3(xDir > 0f ? 1f : -1f, 1f, 1f);


            while (Vector2.Distance(m_Rigidbody.position, target.position) > 0.01f)
            {
                Vector2 next = Vector2.MoveTowards(m_Rigidbody.position, target.position, speed * Time.fixedDeltaTime);
                m_Rigidbody.MovePosition(next);
                yield return new WaitForFixedUpdate();
            }

            m_Rigidbody.MovePosition(target.position);
        }

        if (m_Collider != null) m_Collider.enabled = true;
        // Back in the world under its own collider — a normal hittable body again,
        // whether the turn resumes below or ends.
        m_IsHazardable = true;
        m_IsScriptedMotion = false;

        ResumeSequenceOrEndTurn();
    }

    // Hands the turn back after something else has owned the body for a while — a waypoint
    // transport, a lift ride. The commands the player queued behind the one that was
    // interrupted still belong to this turn, so they run on from wherever the ride left the
    // body; a ride that consumed the last command ends the turn instead.
    //
    // A ride that put the player down on a conveyor still owes that belt its end-of-beat carry,
    // even when it consumed the last command — the loop runs that carry first and, with no
    // commands left, ends the turn itself.
    private void ResumeSequenceOrEndTurn()
    {
        int resumeIndex = m_CurrentCommandIndex + 1;
        if (resumeIndex < m_MaxTimeIndex || ConveyorUnderFeet() != null)
        {
            m_IsGamePlaying = true;
            m_ExecutionCoroutine = StartCoroutine(ExecutionLoop(resumeIndex, rideConveyorsFirst: true));
        }
        else
        {
            EndTurn();
        }
    }

    /// <summary>
    /// Moves the player through <paramref name="waypoints"/> with input locked, then ends
    /// the turn — resetting the player to start just like a wrong-input run.
    /// Called by InvisibleLockPoint when the player enters a trap zone.
    /// </summary>
    public void StartWaypointTransportThenEndTurn(Transform[] waypoints, float speed)
    {
        AbortExecution();
        StartCoroutine(WaypointTransportThenEndTurnRoutine(waypoints, speed));
    }

    private IEnumerator WaypointTransportThenEndTurnRoutine(Transform[] waypoints, float speed)
    {
        m_IsScriptedMotion = true;
        // Off for the scripted ride only: the collider is disabled below, so hazard hit
        // tests would be reading a disabled collider's bounds. Re-armed on arrival.
        m_IsHazardable = false;
        if (m_Collider != null) m_Collider.enabled = false;

        foreach (Transform target in waypoints)
        {
            if (target == null) continue;

            float xDir = target.position.x - transform.position.x;
            if (!Mathf.Approximately(xDir, 0f))
                transform.localScale = new Vector3(xDir > 0f ? 1f : -1f, 1f, 1f);

            while (Vector2.Distance(m_Rigidbody.position, target.position) > 0.01f)
            {
                Vector2 next = Vector2.MoveTowards(m_Rigidbody.position, target.position, speed * Time.fixedDeltaTime);
                m_Rigidbody.MovePosition(next);
                yield return new WaitForFixedUpdate();
            }

            m_Rigidbody.MovePosition(target.position);
        }

        if (m_Collider != null) m_Collider.enabled = true;
        // Collider back on, so the player is a normal hittable body again.
        m_IsHazardable = true;
        m_IsScriptedMotion = false;

        // End the turn — player resets to start position, just like wrong inputs.
        EndTurn();
    }

    // --- External Ride -----------------------------------------------------------
    //
    // The waypoint transports above walk the player along a path the player itself owns.
    // A ride is the other arrangement: the body is handed over, and something in the world
    // — a <see cref="Lift"/> — writes its position every physics step for as long as it
    // holds it. The player has no idea where it is being taken, which is what lets the lift
    // carry it along a path the lift is itself still travelling.

    /// <summary>
    /// True while an external system owns the body. Anything that wants to take the player
    /// has to check this first — two owners writing MovePosition in the same step fight,
    /// and the loser's path is the one that shows.
    /// </summary>
    public bool IsRidden => m_IsRidden;

    /// <summary>
    /// Hands the body to an external system: the command in flight is abandoned, the
    /// collider comes off and hazards go quiet for the duration, exactly as a waypoint
    /// transport does. Returns false — and takes nothing — when the player is in no state
    /// to be carried: mid-death, on its way out through the door, spinning through a portal,
    /// or already being ridden by someone else. The caller MUST respect a false and not
    /// start moving the player anyway.
    /// </summary>
    public bool BeginExternalRide()
    {
        // m_IsRidingCannon is in the list because a cannon flight is the other thing in this
        // class that owns the body outright. A lift catching a player mid-arc would be two
        // owners writing MovePosition in the same step, and the shot would land somewhere
        // neither of them authored.
        if (m_IsRidden || m_IsRidingCannon || m_IsDead || m_IsWinning || m_IsPortalAnimating)
            return false;

        // Read before AbortExecution clears it — it decides whether the release below owes
        // this turn the rest of its commands.
        m_RideInterruptedTurn = m_IsGamePlaying;

        AbortExecution();

        m_IsRidden = true;
        m_IsScriptedMotion = true;
        // Quiet for the ride: the collider is off below, so a hazard's hit test would be
        // measuring a disabled collider's bounds.
        m_IsHazardable = false;
        if (m_Collider != null) m_Collider.enabled = false;
        m_IsWalking = false;
        m_IsPushing = false;
        return true;
    }

    /// <summary>
    /// Places the ridden body at <paramref name="position"/>. Call once per FixedUpdate from
    /// the system holding the ride — MovePosition is a physics-step instruction, and calling
    /// it from Update either loses moves or doubles them up depending on the frame rate.
    /// Silently does nothing when nobody holds the ride, so a routine that outlives its
    /// release can't drag the player around.
    /// </summary>
    public void RideTo(Vector2 position)
    {
        if (!m_IsRidden) return;
        m_Rigidbody.MovePosition(position);
    }

    /// <summary>
    /// Turns the sprite to face <paramref name="worldX"/>. Used by rides to point the player
    /// at wherever it is about to be pulled, so it doesn't travel backwards. A target the
    /// player is already level with leaves the current facing alone rather than snapping it
    /// to the right.
    /// </summary>
    public void FaceTowards(float worldX)
    {
        float delta = worldX - transform.position.x;
        if (Mathf.Abs(delta) < 0.01f) return;
        transform.localScale = new Vector3(delta > 0f ? 1f : -1f, 1f, 1f);
    }

    /// <summary>
    /// Gives the body back. The player is snapped onto the nearest cell centre — a ride ends
    /// wherever its authored exit point happens to sit, and a player left on a fractional
    /// position straddles two grid rows, which every later support and blocking query then
    /// reads wrongly (see <see cref="GridWorld"/>).
    ///
    /// <paramref name="resumeSequence"/> is the normal case: the turn picks up at the
    /// command after the one the ride interrupted, or ends if that was the last. Pass false
    /// when the release is itself part of a reset — the reset is already deciding what
    /// happens to the turn, and a resumed execution loop would run commands over the top of it.
    /// </summary>
    public void EndExternalRide(bool resumeSequence = true)
    {
        if (!m_IsRidden) return;

        m_IsRidden = false;
        m_IsScriptedMotion = false;
        if (m_Collider != null) m_Collider.enabled = true;

        // Not re-armed mid-death: DeathRoutine turns hazards off for the length of the
        // explosion and back on itself when the body is back at spawn. Re-arming here would
        // let the hazard that is still sitting where the player died kill it a second time.
        if (!m_IsDead) m_IsHazardable = true;

        m_Rigidbody.position = GridWorld.SnapToCell(m_Rigidbody.position);
        // The ride carried the body; whatever it was falling at before is long stale, and
        // left set it would be applied as a jolt on the first frame back under gravity.
        m_PassiveFallSpeed = 0f;
        m_PassiveFallDistance = 0f;

        if (resumeSequence && m_RideInterruptedTurn) ResumeSequenceOrEndTurn();
        m_RideInterruptedTurn = false;
    }

    // --- Cannon -----------------------------------------------------------------

    /// <summary>
    /// Hands the player to <paramref name="cannon"/>: the turn is interrupted, the body is
    /// drawn into the barrel, fired along the cannon's authored arc, and put down on its
    /// landing cell — after which the REMAINING commands of the sequence carry on running
    /// from there.
    ///
    /// That resume is the whole reason a cannon is worth having. A shot is not an ending;
    /// it is a way to spend one beat crossing a gap no Jump command could, and the rest of
    /// the sequence the player typed still has to work when it comes down. The flight
    /// therefore costs exactly the beat it interrupted, exactly as
    /// <see cref="StartWaypointTransport"/> does, so a solution can be planned around it.
    ///
    /// Called by <see cref="CannonLauncher"/> the frame its catch radius finds the player.
    /// </summary>
    public void StartCannonLaunch(CannonLauncher cannon)
    {
        // m_IsRidden is in the list for the same reason BeginExternalRide refuses a player
        // who is mid-flight: a lift and a cannon both own the body outright, and two owners
        // writing MovePosition in the same step would land the shot somewhere neither of
        // them authored.
        if (cannon == null || m_IsDead || m_IsWinning || m_IsRidingCannon || m_IsRidden) return;

        // Claimed BEFORE the abort, so nothing that runs on the way down can start a second
        // flight. Each cannon latches itself for the turn, but two cannons whose catch radii
        // overlap have no knowledge of each other and would otherwise both fire on the same
        // frame, the second one stopping the first one's routine mid-air.
        m_IsRidingCannon = true;

        AbortExecution();
        StartCoroutine(CannonLaunchRoutine(cannon));
    }

    // The ride: load, wind up, fire, fly, land, resume.
    //
    // The body is off the physics grid for all of it — collider disabled, hazards quiet,
    // m_IsScriptedMotion holding off the passive settle — for the same reason the waypoint
    // routes are: the arc is EVALUATED, and a solver depenetrating the body mid-flight would
    // land it somewhere other than the cell the designer authored.
    private IEnumerator CannonLaunchRoutine(CannonLauncher cannon)
    {
        m_IsScriptedMotion = true;
        m_IsHazardable = false;
        if (m_Collider != null) m_Collider.enabled = false;

        // A step that was part-way through when the cannon caught the player is over; the
        // brick it may have been shoving is not this routine's business either.
        m_IsWalking = false;
        m_IsPushing = false;
        m_IsGroundPounding = false;

        // Held for the whole ride, load included. It is what the animator reads to keep the
        // jump pose on, and it has to be set explicitly rather than left to the ground probe
        // because a DISABLED collider reports empty bounds — CheckIsGrounded would then be
        // asking about the world origin instead of about the player.
        m_IsAirborne = true;
        AudioManager.Instance?.SetWalking(false);

        // -- Load ----------------------------------------------------------------
        // Read once, up front: the barrel re-aims itself every frame, and sampling the
        // muzzle again after the wind-up would fire from a slightly different place than
        // the one the body was drawn to.
        Vector2 muzzle = cannon.MuzzlePoint;
        yield return LoadIntoCannonRoutine(muzzle, cannon.LoadDuration);

        // Out of sight while the cannon winds up — the player is INSIDE it. Nothing else
        // hides the sprite at this point in a turn, so it is simply switched back on below
        // rather than being saved and restored.
        if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = false;
        cannon.OnPlayerLoaded();

        if (cannon.WindUpDuration > 0f)
            yield return new WaitForSeconds(cannon.WindUpDuration);

        // -- Fire ----------------------------------------------------------------
        // The shot goes off: the barrel plays its recoil animation and the fire feel kicks.
        // The player is still inside it and still hidden — the body does not leave on the
        // frame the cannon goes off, it leaves part way through the blast.
        cannon.OnPlayerFired();

        // Held on the REAL clock, because the barrel animation this is timed against runs
        // unscaled and the fire feel above has just put a hit stop on the scaled one. Waiting
        // this out on scaled time would keep the player in the barrel for most of a second
        // and let the whole shot animation finish without them.
        if (cannon.LaunchDelay > 0f)
            yield return new WaitForSecondsRealtime(cannon.LaunchDelay);

        // -- Launch --------------------------------------------------------------
        if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = true;

        // Facing is taken from the shot, not from the way the player walked in: fired left
        // to right they come out facing right, right to left facing left. A player who
        // walked left into a cannon that throws them right turns round inside it.
        float facing = cannon.LaunchFacingSign;
        transform.localScale = new Vector3(facing, 1f, 1f);

        // The streak starts empty at the muzzle. Without the clear it would draw a line
        // from wherever the player last flew — the trail keeps its points across a turn
        // reset, and the reset teleports the body back to spawn.
        //
        // Started here rather than at the shot, so the delay above does not leave the trail
        // pooling on the muzzle while the body has not moved yet.
        if (m_CannonTrail != null)
        {
            m_CannonTrail.enabled = true;   // enabled before clearing, so the buffer it drops is a live one
            m_CannonTrail.Clear();
            m_CannonTrail.emitting = true;
        }

        // The cannon's muzzle puff goes off here rather than inside OnPlayerFired, so it is
        // tied to the frame the body actually leaves on instead of to a clock of its own.
        cannon.OnPlayerLaunched();
        m_JumpFeel.Play(muzzle, transform, Vector2.up);
        SpawnParticleEffect(m_JumpStartDust, muzzle, 1f);

        // -- Flight --------------------------------------------------------------
        // Driven by ACCUMULATED TIME, re-reading fixedDeltaTime every step, rather than by a
        // step count worked out up front.
        //
        // That is not a stylistic choice. The fire feel above opens with a hit stop, and
        // FeelService implements one by scaling BOTH Time.timeScale and Time.fixedDeltaTime
        // down to a hundredth for its duration. A step count divided out of fixedDeltaTime on
        // this exact frame therefore came back a hundred times too large — a 0.4s shot
        // measured ~1900 steps — and once the hit stop ended and the step returned to its
        // normal length, those steps played out over the best part of a minute. That was the
        // whole of "the cannon shoots very slowly": the flight was never timed in seconds at
        // all. Accumulating real steps cannot drift that way, whatever anything else does to
        // the clock — and a hit stop now does what it is meant to, briefly slowing the arc.
        float duration = Mathf.Max(0.0001f, cannon.FlightDuration);
        float elapsed = 0f;

        while (elapsed < duration)
        {
            // Clamped, so the final step lands on u = 1 exactly — the authored cell — instead
            // of overshooting past it.
            elapsed = Mathf.Min(duration, elapsed + Time.fixedDeltaTime);
            float u = elapsed / duration;

            // Sampled by normalised time rather than integrated, so where the player is only
            // ever depends on how far through the flight they are.
            m_Rigidbody.MovePosition(cannon.ArcPointAt(u));

            // Tumbling the way the shot is going: fired right the body rolls clockwise
            // (negative Z), fired left it rolls the other way, so the spin always reads as
            // the direction of travel rather than against it. Driven off u rather than a
            // per-frame increment, so the turns are spent evenly across the arc and the
            // last step lands exactly on a whole number of them.
            if (!Mathf.Approximately(m_CannonSpinTurns, 0f))
                transform.rotation = Quaternion.Euler(0f, 0f, -facing * m_CannonSpinTurns * 360f * u);

            yield return new WaitForFixedUpdate();
        }

        // -- Land ----------------------------------------------------------------
        // Upright again. The loop's last step already lands on a whole number of turns, but
        // an arc cut short by anything at all would leave the body lying on its side for
        // the rest of the level, so the pose is put back rather than assumed.
        transform.rotation = Quaternion.identity;

        // Stops emitting rather than being cleared outright: the points already laid down
        // fade over the trail's own time, so the streak catches up with the landing instead
        // of vanishing on the frame the feet touch down.
        if (m_CannonTrail != null) m_CannonTrail.emitting = false;

        m_IsAirborne = false;
        if (m_Collider != null) m_Collider.enabled = true;
        m_IsHazardable = true;
        m_PassiveFallSpeed = 0f;
        m_PassiveFallDistance = 0f;

        SnapToGrid();
        SpawnGridEffect(m_JumpEndDust);
        m_LandFeel.Play(transform.position, transform, Vector2.down);

        // The landing cell is authored, but nothing forces a designer to put it on a floor.
        // Dropping to the first surface below covers a handle left hanging over a gap, and
        // costs nothing when the cell does have ground under it — FallToGround returns
        // immediately for a player who is already standing on something.
        yield return FallToGround();

        m_IsScriptedMotion = false;
        m_IsRidingCannon = false;
        cannon.OnPlayerLanded(GridWorld.SnapToCell(m_Rigidbody.position));

        // -- Resume --------------------------------------------------------------
        // The interrupted command is spent on the flight, so the turn picks up at the one
        // after it — through the same helper the waypoint routes and the lift release use,
        // so every way of taking the player away from their turn hands it back on identical
        // terms and a level can mix them in one sequence.
        ResumeSequenceOrEndTurn();
    }

    // Draws the player from wherever they were caught onto the muzzle.
    //
    // Eased in (t*t) rather than linear so the pull visibly accelerates: the player is being
    // sucked into the barrel, not walking up to it. Ends exactly on the muzzle, because the
    // arc that follows starts there and a body left short of it would fly a shorter shot.
    private IEnumerator LoadIntoCannonRoutine(Vector2 muzzle, float duration)
    {
        Vector2 from = m_Rigidbody.position;

        // Turn to look at the cannon on the way in. Overwritten by the launch facing once
        // it fires, which is the direction that actually matters.
        float dx = muzzle.x - from.x;
        if (!Mathf.Approximately(dx, 0f))
            transform.localScale = new Vector3(Mathf.Sign(dx), 1f, 1f);

        if (duration <= 0f || Vector2.Distance(from, muzzle) < 0.01f)
        {
            m_Rigidbody.position = muzzle;
            yield break;
        }

        float elapsed = 0f;
        while (elapsed < duration)
        {
            elapsed += Time.fixedDeltaTime;
            float t = Mathf.Clamp01(elapsed / duration);
            m_Rigidbody.MovePosition(Vector2.Lerp(from, muzzle, t * t));
            yield return new WaitForFixedUpdate();
        }

        m_Rigidbody.position = muzzle;
    }

    // --- Execution Loop ---------------------------------------------------------

    // Iterates through each beat slot, executing one command per beat.
    // `rideConveyorsFirst` is for a loop picking a turn back up after something else owned the
    // body (see ResumeSequenceOrEndTurn): the beat that ride spent ended wherever it put the
    // player down, and a belt there gets its end-of-beat carry before the next command, exactly
    // as it would after any other beat.
    private IEnumerator ExecutionLoop(int startIndex = 0, bool rideConveyorsFirst = false)
    {
        if (rideConveyorsFirst)
            yield return RideConveyors();

        int i = startIndex;
        while (i < m_MaxTimeIndex && m_IsGamePlaying)
        {
            // Co-op lockstep: every character starts beat i together. Commands do not all take
            // exactly the same time (a wait beat is shorter than a walk with its landing), and
            // a puzzle where one robot holds a plate while the other crosses depends on beat 3
            // of one queue happening alongside beat 3 of the other.
            PlayerParty party = PlayerParty.Coop;
            if (party != null)
            {
                party.ReportBeat(this, i);
                while (m_IsGamePlaying && !party.IsBeatOpen(this, i))
                    yield return null;
                if (!m_IsGamePlaying) break;
            }

            m_CurrentCommandIndex = i;
            ActionTypeEnum? action = PlayerParty.Coop != null
                ? SequenceManager.Instance.GetActionAt(m_SequenceSlot, i)
                : SequenceManager.Instance.GetActionAt(i);

            // The slot-progress UI draws the selected character's queue, so only that
            // character reports its beats to it. Always true outside co-op.
            bool reportsToUi = Instance == this;

            if (action != null)
            {
                if (reportsToUi) OnCommandStarted?.Invoke(i);

                switch (action.Value)
                {
                    case ActionTypeEnum.Left: yield return MoveLeftCommand(); break;
                    case ActionTypeEnum.Right: yield return MoveRightCommand(); break;
                    case ActionTypeEnum.Jump: yield return JumpCommand(); break;
                    case ActionTypeEnum.JumpRight: yield return JumpRightCommand(); break;
                    case ActionTypeEnum.JumpLeft: yield return JumpLeftCommand(); break;
                    case ActionTypeEnum.Interact: yield return InteractCommand(); break;
                }

                if (reportsToUi) OnCommandFinished?.Invoke(i);
            }

            // A belt under the player takes its turn now that the command has finished, and
            // carries them off it before the next one starts. Ahead of the battery wait below
            // so a socket the belt drops the player onto is waited for like any other.
            yield return RideConveyors();

            // A move that ended on a battery socket has set something off: the charge is
            // travelling the pipe to the door, and the door is swinging open at the end of it.
            // The beat waits for that. The player stands and watches where the socket they
            // just filled leads, and the moves they queued after it are then walked towards a
            // doorway that is already open rather than one that is still shut.
            while (KeySlot.IsAnsweringBattery && m_IsGamePlaying)
                yield return null;

            if (m_BeatGapTime > 0f && m_IsGamePlaying)
                yield return new WaitForSeconds(m_BeatGapTime);

            i++;
        }

        if (m_IsGamePlaying)
            EndTurn();

        // Cleared only on a loop that ran to completion. A loop killed by StopCoroutine
        // never gets here, and its caller overwrites the handle anyway. WinRoutine watches
        // this to know the command in flight has finished.
        m_ExecutionCoroutine = null;
    }

    // --- Public Command Methods --------------------------------------------------

    /// <summary>Moves exactly <see cref="m_MoveDistancePerCommand"/> units to the left.</summary>
    public IEnumerator MoveLeftCommand() => MoveHorizontal(-m_MoveDistancePerCommand);

    /// <summary>Moves exactly <see cref="m_MoveDistancePerCommand"/> units to the right.</summary>
    public IEnumerator MoveRightCommand() => MoveHorizontal(m_MoveDistancePerCommand);

    /// <summary>Jumps vertically in place to exactly <see cref="m_JumpHeight"/> units peak height.</summary>
    public IEnumerator JumpCommand() => PerformJump(0f);

    /// <summary>Jumps right, reaching <see cref="m_JumpHeight"/> height and <see cref="m_JumpForwardDistance"/> horizontal distance.</summary>
    public IEnumerator JumpRightCommand() => PerformJump(m_JumpForwardDistance);

    /// <summary>Jumps left, reaching <see cref="m_JumpHeight"/> height and <see cref="m_JumpForwardDistance"/> horizontal distance.</summary>
    public IEnumerator JumpLeftCommand() => PerformJump(-m_JumpForwardDistance);


    // --- Movement Logic ----------------------------------------------------------

    /// <summary>
    /// Duration of ONE cell of a Left/Right command — the walk's actual unit of motion.
    ///
    /// A command is not run as a single continuous slide; <see cref="MoveHorizontal"/>
    /// breaks it into one-cell steps and hands each to <see cref="MoveOverTime"/>. So the
    /// pace the player is SEEN to walk at is a cell per this duration, and anything else
    /// that wants to move "at walking speed" has to step on the same clock rather than
    /// divide the command's distance by its duration — those two are not the same number,
    /// because each step also costs the fixed-step overshoot and the settle frame
    /// MoveOverTime ends on.
    /// </summary>
    private float CommandStepDuration =>
        m_MoveDuration / Mathf.Max(1, Mathf.RoundToInt(m_MoveDistancePerCommand / GridWorld.CellSize));

    // Walks the player a whole number of cells in the direction of `distance`.
    //
    // The command is decomposed into 1-cell steps rather than run as one continuous
    // velocity: every step begins and ends exactly on a cell centre, so no partial cell
    // is ever left on the clock. That removes the whole class of special cases the
    // velocity version needed - the flush wall stop, the ledge walk, and the two
    // near-identical "finish this unit then fall" branches - and replaces them with a
    // check between steps.
    private IEnumerator MoveHorizontal(float distance)
    {
        if (!m_IsGamePlaying) yield break;

        float sign = Mathf.Sign(distance);
        int cells = Mathf.Max(1, Mathf.RoundToInt(Mathf.Abs(distance) / GridWorld.CellSize));
        float stepDuration = CommandStepDuration;

        transform.localScale = new Vector3(sign, 1f, 1f);

        bool wasScripted = m_IsScriptedMotion;
        m_IsScriptedMotion = true;

        for (int i = 0; i < cells; i++)
        {
            if (!m_IsGamePlaying) break;

            // A pushable brick in the destination cell takes priority over the blocked
            // check, so the push fires instead of the player silently stopping short.
            PushBrick brick = CheckPushBrick(sign);
            if (brick != null)
            {
                m_IsWalking = false;
                m_IsPushing = true;

                // The impact lands with the shove, not with the slide: burst and shake
                // here, ahead of the wind-up below, so the feedback arrives on contact
                // rather than a wind-up later when the brick is already on its way.
                brick.PlayPushHit(sign);

                // Shove and slide run TOGETHER: the brick's routine is kicked off here
                // rather than after the shove clip, so Byte's arms are moving on the same
                // frames the brick is. Started, not awaited, so the clip below plays over
                // the slide instead of after it.
                //
                // The brick's own routine drives it, and may drop it several cells. The
                // player simply holds position for the whole of it - nothing moves this
                // body, so there is no drift to undo afterwards. The dynamic version had
                // to freeze the X axis here to stop depenetration sliding the player
                // backwards while the brick fell.
                Coroutine pushRoutine = m_IsGamePlaying
                    ? StartCoroutine(brick.Push(sign))
                    : null;

                // Hold the shove clip on screen for its own length while the brick slides
                // beneath it.
                //
                // Realtime rather than WaitForSeconds because PlayerAnimator steps its
                // frames on unscaled time: under the slow-motion the hazards use, a scaled
                // wait would stretch while the clip it is waiting on kept running at full
                // speed, and the shove would outlast the slide by several clip lengths.
                //
                // Deliberately outside the blocked check below, so shoving a brick that
                // cannot move still plays the shove — that IS the feedback that it is stuck.
                if (m_PushWindUpTime > 0f)
                    yield return new WaitForSecondsRealtime(m_PushWindUpTime);

                // One shove and done — dropped as soon as the clip has run its length so
                // Byte stands idle for whatever remains of the slide. Held for the whole
                // slide instead, the clip's final frame just sat there for however long the
                // brick took, which read as the animation having hung rather than finished.
                m_IsPushing = false;

                // Whichever of the two is still running, wait it out before the command
                // ends — the brick may keep sliding and falling past the end of the clip.
                if (pushRoutine != null)
                    yield return pushRoutine;

                break;
            }

            // A one-way gate facing the other way - stop exactly as at a wall, and let the gate
            // show it turned the player away (IsCellBlocked below would stop them silently).
            OneWayGate refusingGate = GateRefusingStep(sign);
            if (refusingGate != null)
            {
                refusingGate.PlayRejected();
                break;
            }

            // Something solid fills the destination cell - stop, still on the grid.
            // Co-op: with a team-mate close by, team-mates are left to ArbitrateStep below.
            bool arbitrate = NeedsStepArbitration();
            if (IsCellBlocked(sign, includeTeammates: !arbitrate)) break;

            Vector2 stepOffset = new Vector2(sign * GridWorld.CellSize, 0f);
            Vector2 stepTarget = m_Rigidbody.position + stepOffset;

            if (arbitrate)
            {
                yield return ArbitrateStep(CellOf(m_Rigidbody.position), CellOf(stepTarget));
                if (!m_StepAllowed || !m_IsGamePlaying)
                {
                    m_StepState = StepState.None;
                    if (m_IsGamePlaying) PlayTeammateBump(sign);
                    break;
                }
            }

            // Nothing under the destination cell - this step walks off a ledge. Play it as
            // a small hop across that same one-cell distance rather than a flat slide into
            // thin air, then let the fall below carry the player the rest of the way down.
            bool stepsOffLedge = m_LedgeHopHeight > 0f && !IsGroundedAfterOffset(stepOffset);

            // One puff per cell, kicked up BEFORE the step moves the body — the rigidbody is
            // still exactly on the cell it is leaving, so the dust is left standing there as
            // the player walks out of it. Spawning after the step would plant it under the
            // feet at the destination instead, which reads as the dust following the player
            // rather than being left behind them.
            //
            // Deliberately below the push and blocked checks: both break out of the loop
            // before reaching here, so a step that never happens — walking into a wall, or
            // shoving a brick instead of stepping — kicks up nothing. Only a step that
            // actually travels a cell puffs. The ledge hop does puff: the foot still pushes
            // off this cell's ground on the way out over the edge.
            SpawnGridEffect(m_WalkDust, sign);

            m_IsWalking = true;
            if (stepsOffLedge)
                yield return HopOverTime(stepTarget, m_LedgeHopHeight);
            else
                yield return MoveOverTime(stepTarget, stepDuration);
            m_IsWalking = false;
            m_StepState = StepState.None;   // arrived: the cell is simply occupied now

            // Stepped off a ledge - drop to the surface below before the next step. The hop
            // hands over the speed it was already descending at, so the drop continues the
            // arc instead of restarting it from a standstill.
            if (!CheckIsGrounded())
                yield return FallToGround(m_HopExitFallSpeed);
            m_HopExitFallSpeed = 0f;
        }

        m_IsWalking = false;
        m_IsPushing = false;
        m_StepState = StepState.None;
        m_IsScriptedMotion = wasScripted;
        SnapToGrid();
    }

    // Drives the body from where it is to `target` over `duration` seconds.
    // MovePosition rather than a direct position write, so the body sweeps to its
    // destination and still generates the trigger callbacks the door, collectables and
    // key slots depend on.
    private IEnumerator MoveOverTime(Vector2 target, float duration)
    {
        Vector2 start = m_Rigidbody.position;
        float elapsed = 0f;

        while (elapsed < duration)
        {
            elapsed += Time.fixedDeltaTime;
            m_Rigidbody.MovePosition(Vector2.Lerp(start, target, Mathf.Clamp01(elapsed / duration)));
            yield return new WaitForFixedUpdate();
        }

        m_Rigidbody.MovePosition(target);
        yield return new WaitForFixedUpdate();
    }

    // Same one-cell step as MoveOverTime, but arced through a hop that peaks at `height`
    // mid-step and comes back down to the target's height. Used for the step that walks off
    // a ledge, so the player pushes off the edge instead of sliding flat off it and only
    // then remembering to fall.
    //
    // The arc is a REAL ballistic curve under the fall's own gravity, not a decorative
    // parabola fitted to a chosen duration. That is what makes the hand-off to FallToGround
    // seamless: launching at v0 = sqrt(2gh) means the body is descending at exactly v0 again
    // when it returns to the step's height, and the fall picks up from that speed under the
    // same g. A fitted-duration arc had its own implied gravity, so it arrived moving at one
    // speed while the fall restarted from zero - the body visibly stalled at the ledge edge
    // and then re-accelerated. The duration is therefore DERIVED (2*v0/g), not a knob.
    //
    // Ends exactly on `target` - the hop is presentation on top of the same cell-to-cell
    // step, so it cannot leave the body somewhere the flat version wouldn't have. The drop
    // itself is still FallToGround's job, resumed at m_HopExitFallSpeed.
    private IEnumerator HopOverTime(Vector2 target, float height)
    {
        Vector2 start = m_Rigidbody.position;

        // The REAL seconds between physics steps, not the game-time step. Those are the same
        // number in normal play and differ only during a hit stop, which scales both
        // Time.timeScale and Time.fixedDeltaTime down together (see FeelService.HitStop) —
        // fixedUnscaledDeltaTime is what stays put through it.
        //
        // This matters because the loop below spends a fixed COUNT of physics frames rather
        // than watching a clock. Sampling the scaled step meant a hop that began during a hit
        // stop measured 0.001 instead of 0.02 and queued twenty times as many frames; the hit
        // stop then expired a tenth of a second later and the remaining ~490 frames each ran
        // at full length. A half-second hop off a ledge took ten seconds. Every other motion
        // here (PerformJump, FallToGround, MoveOverTime) accumulates elapsed time from
        // Time.fixedDeltaTime and re-reads it every step, so each one self-corrects when the
        // clock changes underneath it; this one, converting to a frame count up front, could
        // not. Quantising against the unscaled step makes the count the same either way.
        float dt = Time.fixedUnscaledDeltaTime;

        // Quantised to a WHOLE number of physics steps, then g and v0 are re-derived to hit
        // `height` in exactly that many. Letting the natural duration run and clamping the
        // final iteration to it left one truncated step at the end - a single frame that
        // advanced half as far in both axes, landing exactly as the body cleared the edge,
        // which read as a stutter at the ledge. Whole steps make every frame of the arc the
        // same length and still land precisely on `target`.
        float steps = Mathf.Max(1f, Mathf.Round(
            2f * Mathf.Sqrt(2f * m_FallGravity * m_LedgeHopGravityScale * height) /
            (m_FallGravity * m_LedgeHopGravityScale) / dt));

        float duration = steps * dt;
        float g = 8f * height / (duration * duration);
        float v0 = 4f * height / duration;

        m_IsAirborne = true;   // feet have left the ground - play the jump clip, mute footsteps
        m_HopExitFallSpeed = 0f;

        float elapsed = 0f;
        for (int i = 1; i <= (int)steps; i++)
        {
            elapsed = i * dt;

            // Ballistic in Y, linear across the cell in X.
            Vector2 next = Vector2.Lerp(start, target, elapsed / duration);
            next.y = start.y + v0 * elapsed - 0.5f * g * elapsed * elapsed;

            // Nothing stops a kinematic body at a ceiling, so a low roof over the ledge has
            // to be respected here rather than left to a solver: give up the hop's lift and
            // cross flat instead. If even that is blocked, stop and let the caller settle.
            if (IsBodyBlockedBetween(m_Rigidbody.position, next))
            {
                next.y = Mathf.Lerp(start.y, target.y, elapsed / duration);
                if (IsBodyBlockedBetween(m_Rigidbody.position, next)) break;
            }

            m_Rigidbody.MovePosition(next);
            yield return new WaitForFixedUpdate();
        }

        // Descent speed reached by the point the arc actually ended. Negative while still
        // rising - a ceiling cut the hop short - which the fall reads as "start from rest".
        m_HopExitFallSpeed = Mathf.Max(0f, g * elapsed - v0);

        m_IsAirborne = false;
        yield return new WaitForFixedUpdate();
    }

    // Drops the player to the first surface below, accelerating the way gravity would.
    // Always ends with the feet resting on a surface, so a fall cannot leave the body at
    // a fractional height the way a solver-driven landing could.
    // `initialFallSpeed` lets a caller that was ALREADY descending hand over its speed, so
    // the drop continues that motion rather than restarting from rest. The ledge hop uses
    // it; everything else falls from a standstill, which is what the default means.
    private IEnumerator FallToGround(float initialFallSpeed = 0f)
    {
        if (CheckIsGrounded()) yield break;

        bool wasScripted = m_IsScriptedMotion;
        m_IsScriptedMotion = true;
        m_IsAirborne = true;

        float fallSpeed = Mathf.Clamp(initialFallSpeed, 0f, m_MaxFallSpeed);
        float elapsed = 0f;

        // Distance this drop has covered. Deliberately not paired with a reset of the dive
        // flag: a jump arc that already went into the dive hands it over still latched, and
        // this only ever adds to it.
        float fallen = 0f;

        while (!CheckIsGrounded() && elapsed < m_FallTimeout)
        {
            fallSpeed = Mathf.Min(fallSpeed + m_FallGravity * Time.fixedDeltaTime, m_MaxFallSpeed);

            float step = fallSpeed * Time.fixedDeltaTime;

            // Look for the surface INSIDE this step, so a fast fall lands on it instead
            // of tunnelling through when the step is longer than the remaining gap.
            float drop = GroundDistanceBelow(step);

            if (drop > 0f)
            {
                m_Rigidbody.MovePosition(m_Rigidbody.position + Vector2.down * drop);

                fallen += drop;
                if (fallen > m_GroundPoundDropDistance) m_IsGroundPounding = true;

                yield return new WaitForFixedUpdate();
            }

            elapsed += Time.fixedDeltaTime;

            if (drop < step) break;   // a surface stopped the fall short - landed
        }

        m_IsAirborne = false;
        m_IsGroundPounding = false;   // feet are down — the dive is over
        m_IsScriptedMotion = wasScripted;
        SnapToGrid();
    }

    // --- Conveyor Belts ----------------------------------------------------------

    // Carries the player along whatever ConveyorBelt they are standing on, one cell at a time,
    // until they are off the belt. Run at the end of every beat (see ExecutionLoop), so it
    // never cuts into a command's own motion and costs no command of its own.
    //
    // Each cell is the same step a walk takes — same blocked-cell check, same hop off a ledge,
    // same fall afterwards — only paced by the belt instead of the walk and without turning the
    // player to face along it: they are being carried, not walking. A brick in the way stops
    // the carry rather than being shoved; belts move the player, not the world.
    //
    // The belt is looked up again after every cell, so a run that drops the player onto a
    // second belt carries on along that one, whichever way it runs.
    //
    // Termination: a carry never visits a cell twice in one beat. Two belts facing each other
    // would otherwise bounce the player between them forever; with the check the player just
    // comes to rest on the second belt, pinned against the first. Carries also only ever go
    // sideways or down, so this alone bounds the loop — k_MaxConveyorCells is a backstop.
    private IEnumerator RideConveyors()
    {
        ConveyorBelt belt = ConveyorUnderFeet();
        if (belt == null || !m_IsGamePlaying) yield break;

        bool wasScripted = m_IsScriptedMotion;
        m_IsScriptedMotion = true;

        m_ConveyorVisited.Clear();
        m_ConveyorVisited.Add(CellOf(m_Rigidbody.position));

        for (int carried = 0; belt != null && carried < k_MaxConveyorCells && m_IsGamePlaying; carried++)
        {
            float sign = belt.DirectionSign;
            Vector2 stepOffset = new Vector2(sign * GridWorld.CellSize, 0f);
            Vector2 stepTarget = m_Rigidbody.position + stepOffset;

            if (CheckPushBrick(sign) != null || IsCellBlocked(sign)) break;
            if (!m_ConveyorVisited.Add(CellOf(stepTarget))) break;

            // Carried off the end over a drop: the same small hop a walk takes off a ledge,
            // so the player is flung off the belt rather than sliding into thin air.
            bool stepsOffLedge = m_LedgeHopHeight > 0f && !IsGroundedAfterOffset(stepOffset);
            if (stepsOffLedge)
                yield return HopOverTime(stepTarget, m_LedgeHopHeight);
            else
                yield return MoveOverTime(stepTarget, belt.CellDuration);

            if (!CheckIsGrounded())
            {
                yield return FallToGround(m_HopExitFallSpeed);
                m_ConveyorVisited.Add(CellOf(m_Rigidbody.position));
            }
            m_HopExitFallSpeed = 0f;

            SnapToGrid();
            belt = ConveyorUnderFeet();
        }

        m_IsScriptedMotion = wasScripted;
        SnapToGrid();
    }

    // The belt the player is standing on, or null. Asked with exactly CheckIsGrounded's
    // footprint probe and layers, so "on a belt" can never disagree with "on the ground".
    private ConveyorBelt ConveyorUnderFeet()
    {
        if (m_Collider == null || !m_Collider.enabled) return null;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, k_GroundProbeThickness);
        Vector2 centre = new Vector2(b.center.x, b.min.y - k_GroundProbeThickness * 0.5f);

        int count = Physics2D.OverlapBox(centre, size, 0f, m_GroundFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            ConveyorBelt belt = m_OverlapResults[i].GetComponentInParent<ConveyorBelt>();
            if (belt != null && belt.isActiveAndEnabled) return belt;
        }
        return null;
    }

    private static Vector2Int CellOf(Vector2 position) =>
        Vector2Int.RoundToInt(GridWorld.SnapToCell(position));

    // --- Electrified Floors ------------------------------------------------------

    // Kills the player while they stand on a live ElectrifiedFloor. Same depth and layers as
    // CheckIsGrounded's footprint probe, so it only ever fires on a body that is on the
    // ground — a jump over a live floor is safe. Unlike that probe it is a single point
    // under the player's CENTRE rather than the full footprint: the floor cell that counts
    // is the one the player is more than half-way onto, the same rule a spike's cell uses.
    private void CheckLiveFloor()
    {
        if (m_Collider == null || !m_Collider.enabled) return;

        Bounds b = m_Collider.bounds;
        Vector2 underCentre = new Vector2(b.center.x, b.min.y - k_GroundProbeThickness * 0.5f);

        int count = Physics2D.OverlapPoint(underCentre, m_GroundFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            ElectrifiedFloor floor = m_OverlapResults[i].GetComponentInParent<ElectrifiedFloor>();
            if (floor == null || !floor.isActiveAndEnabled || !floor.IsOn) continue;

            AbortExecution();
            StartCoroutine(DeathRoutine());
            return;
        }
    }

    // --- Jump Logic --------------------------------------------------------------

    // Performs a jump with deterministic height and optional horizontal distance.
    //
    // The arc is EVALUATED, not simulated. The previous version already solved the whole
    // parabola up front - effective gravity, launch velocity, and the exact air time to
    // the landing surface - and then handed those numbers to the physics engine and hoped
    // it reproduced the same curve, temporarily rewriting gravityScale for the duration.
    // Sampling the closed form directly gives that curve exactly, with no solver in the
    // loop to deflect it into a fractional landing.
    private IEnumerator PerformJump(float horizontalDistance)
    {
        if (!m_IsGamePlaying) yield break;

        AudioManager.Instance?.PlayJump();

        // Kick up dust at the take-off spot (player's grid position).
        SpawnGridEffect(m_JumpStartDust);

        // Vector2.right, so the squash axis is horizontal and the body goes tall and thin
        // rather than flat — a take-off stretches, it does not compress.
        m_JumpFeel.Play(transform.position, transform, Vector2.right);

        // Co-op: taking off from NOVA's head launches the jump much higher (GDD "NOVA – Leap
        // Assistance: acts as a support platform or launching point"). The air time grows with
        // the square root of the height, so the bigger arc still reads as the same gravity.
        float jumpHeight = m_JumpHeight;
        float jumpDuration = m_JumpDuration;
        RobotAbility launchPad = LaunchPadUnderFeet();
        if (launchPad != null && launchPad.LaunchBonusHeight > 0f)
        {
            jumpHeight += launchPad.LaunchBonusHeight;
            jumpDuration *= Mathf.Sqrt(jumpHeight / m_JumpHeight);
            launchPad.NotifyInEffect();
        }

        // Effective gravity that peaks at jumpHeight in exactly half of jumpDuration:
        //   g = 2h / tHalf^2        v0y = g * tHalf
        float tHalf = jumpDuration * 0.5f;
        float gEff = 2f * jumpHeight / (tHalf * tHalf);
        float v0y = gEff * tHalf;

        Vector2 start = m_Rigidbody.position;
        float targetX = start.x + horizontalDistance;

        // The surface waiting under the destination column sets the air time, so the arc
        // lands on an elevated or lowered platform at the right moment rather than
        // overshooting it.
        float landingY = start.y;
        float rayTop = start.y + jumpHeight + 1f;
        RaycastHit2D surface = Physics2D.Raycast(
            new Vector2(targetX, rayTop),
            Vector2.down,
            jumpHeight + 20f,
            WalkableMask);

        // An empty destination column — a jump out over a pit or off the end of a platform.
        // The arc below runs ON past its landing time in that case instead of stopping dead
        // at the height it launched from, so the drop is the same curve carrying on rather
        // than a straight fall starting where the jump gave up.
        bool hasLandingSurface = surface.collider != null;
        float surfaceY = hasLandingSurface ? surface.point.y : float.NegativeInfinity;

        // Co-op: a team-mate standing in the destination column is a platform to land on.
        float? mateTop = TeammateTopInColumn(targetX, rayTop);
        if (mateTop.HasValue && mateTop.Value > surfaceY)
        {
            hasLandingSurface = true;
            surfaceY = mateTop.Value;
        }

        if (hasLandingSurface)
            landingY = surfaceY + FootOffset();

        float dY = landingY - start.y;

        // Descending-arc solution of  dY = v0y*t - 0.5*g*t^2.
        // A negative discriminant means the jump cannot reach that height at all; fall
        // back to the flat-ground duration.
        float disc = v0y * v0y - 2f * gEff * dY;
        float tLand = disc >= 0f ? (v0y + Mathf.Sqrt(disc)) / gEff : jumpDuration;
        float vx = tLand > 0f ? horizontalDistance / tLand : 0f;

        // Face direction for lateral jumps
        if (!Mathf.Approximately(horizontalDistance, 0f))
            transform.localScale = new Vector3(horizontalDistance > 0f ? 1f : -1f, 1f, 1f);

        bool wasScripted = m_IsScriptedMotion;
        m_IsScriptedMotion = true;
        m_IsAirborne = true;

        float t = 0f;

        // Latched the moment a wall stops the arc's forward run, and never cleared: the rest
        // of THIS jump is vertical only.
        //
        // Re-testing the block each step instead let the arc resume its forward run as soon
        // as the body rose clear of whatever stopped it, so a JumpRight into a wall three
        // cells tall climbed the face and then carried on right off the top of it — the arc
        // does not have the horizontal reach to get over that wall, and letting the pinned
        // distance be spent later is what made it look like it did. A wall means the jump
        // goes straight up and comes back down on the cell it launched from.
        //
        // Low obstacles are unaffected: the arc leaves the ground far faster than it travels
        // sideways (v0y is several times vx), so a one-cell step is already cleared in Y
        // before the body reaches its face and never latches this at all.
        bool horizontalBlocked = false;

        // Past tLand only when the destination column was empty, and then only while the
        // curve is still accelerating within the game's own fall speed. Once it reaches
        // m_MaxFallSpeed the arc has nothing left to add — every fall in the game is capped
        // there — so FallToGround below takes over at exactly that speed and the handover is
        // invisible. Bounding it this way also keeps the body from sailing off across the
        // level on the way down.
        while (t < tLand ||
               (!hasLandingSurface && gEff * t - v0y < m_MaxFallSpeed))
        {
            float previousT = t;
            t = hasLandingSurface
                ? Mathf.Min(t + Time.fixedDeltaTime, tLand)
                : t + Time.fixedDeltaTime;

            // Y is still the closed form evaluated at t, so the deterministic landing
            // height is untouched. X advances INCREMENTALLY from where the body actually
            // is, instead of being re-evaluated as start.x + vx*t. Re-evaluating let the
            // parabola's x run on while a wall pinned the body, so the first sample whose
            // probe read clear teleported the body across the entire accumulated gap —
            // through the wall's face and into its interior.
            Vector2 current = m_Rigidbody.position;
            float arcY = start.y + v0y * t - 0.5f * gEff * t * t;
            float stepX = horizontalBlocked ? 0f : vx * (t - previousT);
            Vector2 next = new Vector2(current.x + stepX, arcY);

            // Nothing stops a kinematic body at a wall, so the arc has to respect walls
            // itself: drop the horizontal component and slide straight up or down the
            // face, and if even that is blocked (a ceiling, or an inside corner) abandon
            // the arc and let the fall below settle the player.
            if (IsBodyBlockedBetween(current, next))
            {
                Vector2 slide = new Vector2(current.x, arcY);
                if (IsBodyBlockedBetween(current, slide)) break;

                // The vertical-only move is clear, so what blocked the diagonal was the
                // horizontal component. Give up the forward run for the WHOLE remaining arc
                // (see horizontalBlocked) and ride the curve up and back down this face.
                // If a one-way gate was the face, it shows it turned the jump away.
                if (!horizontalBlocked)
                {
                    OneWayGate gate = GateRefusingSweep(current, new Vector2(current.x + stepX, arcY));
                    if (gate != null) gate.PlayRejected();
                }

                next = slide;
                horizontalBlocked = true;
            }

            m_Rigidbody.MovePosition(next);
            yield return new WaitForFixedUpdate();

            // The arc has fallen past the height it launched from and is still going: the
            // jump reached the end of its movement without a platform under it, so what is
            // left is a straight drop rather than the back half of a jump. Read off the
            // evaluated arcY, not the body, because MovePosition has not been applied yet.
            //
            // A jump that lands back on its own level stops at tLand exactly on start.y and
            // never trips this; one out over a pit, or onto a platform well below, does.
            if (!m_IsGroundPounding && start.y - arcY > m_GroundPoundDropDistance)
                m_IsGroundPounding = true;

            // Landed on something the destination-column ray never saw - a brick pushed
            // into the path, or a platform that moved under the arc. Tested only past the
            // apex so it cannot trip on the ground the jump launched from.
            if (t > tHalf && CheckIsGrounded()) break;
        }

        m_IsAirborne = false;
        m_IsScriptedMotion = wasScripted;

        // Settle if the arc finished above a surface, because a wall cut it short or the
        // destination column turned out to be empty.
        //
        // Handed the speed the arc was ALREADY descending at, the same way the ledge hop
        // hands over its own. Falling from rest here is what made the drop off a platform
        // read as a snap: the body arrived travelling at the jump's full landing speed and
        // then hung there while the fall accelerated it back up from zero. Negative while
        // still rising — a ceiling cut the arc short — which the fall reads as "from rest".
        yield return FallToGround(Mathf.Max(0f, gEff * t - v0y));

        // FallToGround clears the dive when it lands, but returns immediately when the arc
        // already finished on a surface — so the landing is signed off here too.
        m_IsGroundPounding = false;

        SnapToGrid();

        // Puff of dust at the landing spot (player's settled grid position).
        SpawnGridEffect(m_JumpEndDust);

        // Vector2.down: the impact came from below, so the body flattens and spreads.
        m_LandFeel.Play(transform.position, transform, Vector2.down);
    }

    // Distance from the body origin to the bottom of the collider - how far above a
    // surface the origin sits when the player is standing on it.
    private float FootOffset() =>
        m_Collider != null ? m_Rigidbody.position.y - m_Collider.bounds.min.y : GridWorld.HalfCell;

    // Instantiates a one-shot effect prefab at the centre of the cell the player occupies
    // (the same grid SnapToGrid settles them onto). No-op when the prefab is unassigned.
    // The prefab's OneShotEffect destroys itself when done.
    //
    // `facing` mirrors the instance on X, matching the convention the body itself uses
    // (MoveHorizontal writes the same +/-1 onto its localScale). It matters for any effect
    // whose art is drawn blowing one way — the walk dust drifts backwards across its frames,
    // so an unmirrored puff would trail the wrong side of a player walking left. The dust is
    // NOT parented to the player, deliberately: it is left standing in the cell it was kicked
    // up from while the body walks on, which is what makes it read as a trail rather than an
    // attachment. Effects with symmetric art pass nothing and are unaffected.
    private void SpawnGridEffect(GameObject prefab, float facing = 1f)
    {
        if (prefab == null) return;

        Vector2 gp = m_Rigidbody != null ? m_Rigidbody.position : (Vector2)transform.position;
        Vector2 cell = GridWorld.SnapToCell(gp);

        GameObject instance = Instantiate(
            prefab, new Vector3(cell.x, cell.y, transform.position.z), Quaternion.identity);

        if (facing < 0f)
        {
            Vector3 scale = instance.transform.localScale;
            instance.transform.localScale = new Vector3(-scale.x, scale.y, scale.z);
        }
    }

    // Instantiates a particle effect prefab at `position`, at the player's own depth so it
    // draws with them rather than at z 0, shrunk by `scale`. ParticleEffectSpawner owns the
    // cleanup, and the scale is REQUIRED rather than defaulted: every prefab these come from
    // is authored more than a dozen world units across, so an unscaled one swamps the level.
    private void SpawnParticleEffect(GameObject prefab, Vector2 position, float scale) =>
        ParticleEffectSpawner.Spawn(
            prefab, new Vector3(position.x, position.y, transform.position.z), scale);

    // --- Portal Spawn / Exit Animation -------------------------------------------

    /// <summary>
    /// The player's arrival, called by <see cref="LevelEntryDoor"/> once its door has opened:
    /// the body appears on `doorPoint`, spins in out of the doorway — from zero size, spinning
    /// fast, winding down into its normal upright pose — and moves to the level's start cell
    /// as it does, leaving the player standing there at full size.
    ///
    /// The door awaits this before closing itself behind them, and calls it in the same breath
    /// as enabling this object, so everything that hides the body runs before anything renders.
    /// </summary>
    public IEnumerator EnterFromDoorRoutine(Vector2 doorPoint)
    {
        // Deliberately NOT an iterator method: with no yield of its own, the hide below runs
        // the moment the door calls this, rather than being deferred until the door's
        // coroutine first steps the returned enumerator. That is what keeps a player enabled
        // at full size from rendering for a frame in the doorway before it is shrunk away.
        HideForArrival();
        return ArriveRoutine(doorPoint);
    }

    // The level intro for a level with NO entry door: fade up from black on an empty level and
    // spin the player in on their start cell. Levels with an entry door never run this — the
    // door owns their opening, fade included.
    private IEnumerator SpawnPortalRoutine()
    {
        // Shrunk away BEFORE the fade rather than when the spin starts. The fade reveals
        // the level, so a full-size player standing there would be visible through it and
        // then pop out of existence the moment the spin began.
        HideForArrival();

        // Co-op: the fade and the level build happen once, run by Player 1. Every other
        // character waits for them and then spins in a little after the one before it.
        PlayerParty party = PlayerParty.Coop;
        if (party != null && !party.IsLeader(this))
        {
            while (!party.IntroBuilt) yield return null;
            float stagger = party.ArrivalStagger * party.IndexOf(this);
            if (stagger > 0f) yield return new WaitForSecondsRealtime(stagger);
            yield return ArriveRoutine(m_StartPosition);
            yield break;
        }

        if (UIManager.Instance != null)
            yield return UIManager.Instance.FadeRoutine(1f, 0f);

        // The level assembles itself before the player spins in, exactly as it does for a
        // level WITH an entry door — that door owns the build in its own opening, and this is
        // the same beat for a level that has none.
        if (LevelBuildDirector.Instance != null)
            yield return LevelBuildDirector.Instance.BuildRoutine();

        party?.MarkIntroBuilt();

        yield return ArriveRoutine(m_StartPosition);
    }

    // Shared by both openings: the body materialises at `from`, spins in, and moves to the
    // level's start cell.
    //
    // The destination is m_StartPosition, not wherever the body currently sits — that is the
    // snapped cell every reset and death returns the player to, so the arrival leaves them
    // exactly where the rest of the game agrees the level starts, even if the scene transform
    // was nudged off-grid.
    //
    // Input is held off for all of it, so a queued command can't start writing the facing
    // scale the animation is driving, and so the level doesn't begin under a player who is
    // still on their way out of the doorway.
    private IEnumerator ArriveRoutine(Vector2 from)
    {
        // Awake caches the body; a null one means Awake never finished on this object — it
        // was destroyed as a duplicate by the singleton guard, or the Rigidbody2D the
        // component requires is missing. Either way the arrival cannot move anything, and
        // driving it would throw one UnassignedReferenceException per level load. Said out
        // loud rather than swallowed: it means the level is misconfigured.
        if (m_Rigidbody == null)
        {
            Debug.LogError(
                $"[PlayerController] '{name}' has no Rigidbody2D to move — its Awake did not " +
                "complete, so the level's arrival is being skipped.", this);
            yield break;
        }

        HideForArrival();

        // Into the doorway before the spin, so the player materialises in the door rather
        // than on the cell they are about to move to. Safe to write directly: the body is at
        // zero scale and m_IsPortalAnimating has the passive settle stood down.
        m_Rigidbody.position = from;

        if (m_SpawnDoorLead > 0f)
            yield return new WaitForSecondsRealtime(m_SpawnDoorLead);

        // Spin and travel TOGETHER — the mirror of the win's spin-and-travel out of the exit
        // door. The player unwinds and grows on the way across, instead of completing the
        // whole spin in the doorway and only then moving to the start cell as a separate step.
        //
        // The spin owns the scale, the rotation and the motion flags — including
        // m_IsPortalAnimating, which it clears on its way out, handing the body back to
        // normal play. The move underneath it only moves the body.
        //
        // Unlike the win's pair, these two ARE fitted to a shared duration: an arrival ends
        // at full size, so a move that outran its spin would arrive half-grown and finish
        // spinning on the spot. Both are awaited even so — the spin runs on unscaled time
        // and the move on the physics clock, so whichever is left simply finishes.
        Coroutine spin = StartCoroutine(PortalRoutine(0f, 1f, spinIn: true));
        yield return MoveFromEntryDoorRoutine(m_StartPosition, m_PortalDuration);
        yield return spin;

        // Co-op: the last character to finish arriving hands input back, not the first.
        if (!AnyOtherCharacterArriving())
            DeviceInputProvider.Instance?.SetEnabled(true);
    }

    // True while another character is still hidden for, or spinning through, its own arrival.
    // Always false in a single-character level.
    private bool AnyOtherCharacterArriving()
    {
        for (int i = 0; i < s_All.Count; i++)
        {
            PlayerController other = s_All[i];
            if (other != this && other != null && other.isActiveAndEnabled &&
                other.m_IsPortalAnimating && !other.m_IsWinning)
                return true;
        }
        return false;
    }

    // Takes the player off the screen and out of play for the wait before their arrival.
    // Runs synchronously — the door calls into the arrival on the same frame it enables this
    // object, and the body must be shrunk away before that frame renders.
    //
    // m_IsPortalAnimating covers the wait as well as the spin: it is what stands the passive
    // settle in FixedUpdate and the hazard sweep in Update down, and neither has any business
    // running on a player who is currently nothing but a spawn point.
    private void HideForArrival()
    {
        m_IsEnteringFromDoor = true;
        DeviceInputProvider.Instance?.SetEnabled(false);
        m_IsPortalAnimating = true;
        ApplyPortalPose(FacingSign(), 0f, 0f);
    }

    // Carries the player out of the entry doorway onto the level's start position over
    // `duration`, accelerating the whole way so the arrival has some weight to it rather than
    // gliding in at a constant crawl.
    //
    // Position ONLY — the spin running alongside owns the scale, the rotation and the sprite,
    // exactly as the win's travel leaves those to the exit portal. Nor does this manage the
    // motion flags: m_IsPortalAnimating is set for the whole of it, which is what holds the
    // passive settle in FixedUpdate off the body, and the spin has hazards off for its own run.
    //
    // Fitted to `duration` rather than walked at the command pace the win's travel uses. The
    // two doorways are not the same problem: the exit is caught from wherever the player
    // happened to touch the door, so its travel has to keep the pace it was already moving
    // at, while the entry always starts from the same doorway and has to be finished — at
    // full size, upright — by the time the spin is. The easing is quadratic, the shape a fall
    // traces under constant gravity.
    //
    // Deliberately NOT FallToGround, for a door placed above the start cell: that one asks the
    // collider what is underneath and stops at the first surface it finds, which on a doorway
    // tucked under an overhang would strand the player on the roof instead of on their start
    // cell. The target here is known, so the move is driven straight to it and cannot end
    // anywhere else.
    private IEnumerator MoveFromEntryDoorRoutine(Vector2 target, float duration)
    {
        Vector2 from = m_Rigidbody.position;

        if (duration <= 0f || Vector2.Distance(from, target) < 0.01f)
        {
            m_Rigidbody.position = target;
            yield break;
        }

        float elapsed = 0f;

        while (elapsed < duration)
        {
            elapsed += Time.fixedDeltaTime;
            float t = Mathf.Clamp01(elapsed / duration);

            m_Rigidbody.MovePosition(Vector2.Lerp(from, target, t * t));
            yield return new WaitForFixedUpdate();
        }

        m_Rigidbody.position = target;
        m_PassiveFallSpeed = 0f;

        // Puff of dust at the arrival spot, the same one a jump lands with — the player has
        // just put their feet down on the start cell.
        SpawnGridEffect(m_JumpEndDust);
        m_LandFeel.Play(transform.position, transform, Vector2.down);
    }

    /// <summary>
    /// Spins the player out of the level — the mirror of the spawn arrival. Called by
    /// <see cref="WinRoutine"/> once the player is standing on the door's interaction
    /// point. Ends with the player at zero size; nothing restores it, because the scene
    /// is on its way out behind this.
    /// </summary>
    public IEnumerator PlayExitPortalRoutine() => PortalRoutine(1f, 0f, spinIn: false);

    // The shared spin. `spinIn` decides which end of the animation the fast part sits at:
    // an arrival decelerates into the still pose, a departure accelerates out of it, so in
    // both cases the player is whirling while they are small and settled while they are
    // full size. The total turn is a whole number of revolutions, so the pose the
    // animation lands on is upright either way.
    private IEnumerator PortalRoutine(float fromScale, float toScale, bool spinIn)
    {
        m_IsPortalAnimating = true;

        // Restored rather than forced back on: the spawn arrives with hazards armed and
        // wants them armed again, while the win has already disarmed them for good and a
        // blind re-arm here would put the player back in reach of a beam on their way out.
        bool wasHazardable = m_IsHazardable;
        bool wasScripted = m_IsScriptedMotion;
        m_IsHazardable = false;
        m_IsScriptedMotion = true;

        m_IsWalking = false;
        m_IsAirborne = false;
        AudioManager.Instance?.SetWalking(false);
        m_Animator?.Play(PlayerAnimState.Idle);

        // Every portal spin carries its sound, so the arrival, the win's departure and the
        // recall to spawn all get it from the one place that plays the spin.
        if (spinIn) AudioManager.Instance?.PlayPortalExit();
        else        AudioManager.Instance?.PlayPortalEnter();

        // Captured once instead of re-read each frame: the scale the animation writes has
        // no usable sign at the zero end, so the facing has to come from before it started.
        float facing = FacingSign();
        float totalSpin = m_PortalSpins * 360f;
        float elapsed = 0f;

        // Unscaled, so a level that ended while some slow-motion effect was still winding
        // down doesn't play the exit spin in slow motion too.
        while (elapsed < m_PortalDuration)
        {
            elapsed += Time.unscaledDeltaTime;
            float t = Mathf.Clamp01(elapsed / m_PortalDuration);

            float spinT = spinIn ? 1f - (1f - t) * (1f - t) : t * t;
            float angle = -totalSpin * (spinIn ? 1f - spinT : spinT);

            ApplyPortalPose(facing, Mathf.Lerp(fromScale, toScale, Mathf.SmoothStep(0f, 1f, t)), angle);
            yield return null;
        }

        ApplyPortalPose(facing, toScale, 0f);

        m_IsScriptedMotion = wasScripted;
        m_IsHazardable = wasHazardable;
        m_IsPortalAnimating = false;
    }

    // Writes one frame of the portal pose. `scale` is a 0..1 fraction of the spawn scale,
    // and the facing is applied on top of it, so the animation only ever changes how big
    // the player is — never which way they look.
    private void ApplyPortalPose(float facing, float scale, float angleDegrees)
    {
        transform.localScale = new Vector3(
            facing * Mathf.Abs(m_OriginalScale.x) * scale,
            m_OriginalScale.y * scale,
            m_OriginalScale.z);

        transform.rotation = Quaternion.Euler(0f, 0f, angleDegrees);
    }

    // Which way the player is currently facing, as the ±1 the movement code writes into
    // localScale.x. Falls back to the spawn facing when the current scale is mid-portal
    // and its sign says nothing.
    private float FacingSign()
    {
        if (!Mathf.Approximately(transform.localScale.x, 0f))
            return Mathf.Sign(transform.localScale.x);

        return m_OriginalScale.x < 0f ? -1f : 1f;
    }

    // --- Interact Command --------------------------------------------------------

    // Triggers interaction and holds for m_MoveDuration so it occupies the same
    // time slot as a movement command, keeping beat rhythm consistent.
    private IEnumerator InteractCommand()
    {
        if (!m_IsGamePlaying) yield break;

        TryInteract();
        yield return new WaitForSeconds(m_MoveDuration);
    }

    private void TryInteract()
    {
        int count = Physics2D.OverlapCircle(transform.position, m_InteractRadius, m_InteractFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            if (m_OverlapResults[i].TryGetComponent(out IInteractable interactable))
            {
                interactable.Interact();
                break;
            }
        }
    }
    // --- Ground Check & Animation ------------------------------------------------

    // Continuous spike check — covers moving spikes that slide into the player via
    // transform.position, which don’t reliably fire OnTriggerEnter2D without a Rigidbody2D.

    private void OnTriggerStay2D(Collider2D other)
    {
        if (!m_IsHazardable) return;

        if (IsLethalSpike(other))
        {
            AbortExecution();
            StartCoroutine(DeathRoutine());
        }
    }

    private void CheckSpikeOverlap()
    {
        if (m_Collider == null) return;

        // Broad phase only. The overlap just gathers candidates cheaply; IsLethalSpike
        // decides, and it decides on grid cells rather than on this box.
        Bounds b = m_Collider.bounds;

        int count = Physics2D.OverlapBox(
            b.center, b.size * k_ProbeShrink, 0f, m_NoFilter, m_OverlapResults);

        for (int i = 0; i < count; i++)
        {
            Collider2D hit = m_OverlapResults[i];
            if (hit.gameObject == gameObject) continue;
            if (!IsLethalSpike(hit)) continue;

            AbortExecution();
            StartCoroutine(DeathRoutine());
            return;
        }
    }

    /// <summary>
    /// True when <paramref name="other"/> is a spike the player has actually moved INTO —
    /// meaning the two occupy the same grid cell.
    ///
    /// The test is deliberately not "do the colliders touch". A spike owns one cell, so
    /// entering that cell is what kills; clipping a corner of its art collider while
    /// passing through a neighbouring cell is a near miss and must not. Overlap-based
    /// tests cannot tell those apart — they read a grazing jump exactly the same as
    /// standing on the spike, which killed players who never reached it.
    ///
    /// A cell holds the player once their centre is inside it, so a body more than
    /// half-way into the spike's cell dies and anything shallower survives.
    /// </summary>
    private bool IsLethalSpike(Collider2D other)
    {
        if (other == null) return false;
        if (!other.CompareTag("Spike")) return false;
        if (other.TryGetComponent(out EnemyMovement _)) return false; // enemy, not a spike
        if (other.TryGetComponent(out ToggleSpike toggle) && !toggle.IsOn) return false; // switched off

        Vector2 playerCell = GridWorld.SnapToCell(m_Rigidbody.position);
        Vector2 spikeCell = GridWorld.SnapToCell((Vector2)other.transform.position);

        bool inSpikeCell = Mathf.Approximately(playerCell.x, spikeCell.x)
            && Mathf.Approximately(playerCell.y, spikeCell.y);

        // Co-op: a spike-proof robot (PIXEL) stands in the spike's cell unharmed — its ability
        // switches on right here, where the obstacle is (GDD: location-based activation).
        if (inSpikeCell && Ability != null && Ability.IgnoresSpikes)
        {
            Ability.NotifyInEffect();
            return false;
        }
        return inSpikeCell;
    }

    // The co-op ability on this character, or null for a plain robot like Byte.
    private RobotAbility m_Ability;
    private bool m_AbilityResolved;
    private RobotAbility Ability
    {
        get
        {
            if (!m_AbilityResolved || (m_Ability == null && Time.frameCount % 60 == 0))
            {
                m_AbilityResolved = true;
                m_Ability = GetComponent<RobotAbility>();
            }
            return m_Ability;
        }
    }

    // True when a walkable surface sits directly under the player's footprint. A thin
    // probe just below the collider's bottom edge, narrowed slightly so a wall the player
    // is pressed flush against is never mistaken for a floor. Deliberately the same shape
    // as PushBrick's support probe, so a brick and the player can never disagree about
    // whether the same cell is supported.
    //
    // This replaces the pair of foot rays plus the CheckLedgeSupport fallback. That
    // fallback existed only to paper over dynamic-body behaviour: the solver kept holding
    // the player up while the two colliders were still within their contact offsets, so
    // the rays reported thin air for a body physics considered supported, and the move
    // code would order a fall the body could not perform. A kinematic body is held up by
    // nothing, so the honest question is simply "is there a surface under my footprint".
    private bool CheckIsGrounded()
    {
        if (m_Collider == null) return false;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, k_GroundProbeThickness);
        Vector2 centre = new Vector2(b.center.x, b.min.y - k_GroundProbeThickness * 0.5f);

        // Co-op: a team-mate's head is ground too.
        return Physics2D.OverlapBox(centre, size, 0f, WalkableMask) != null
            || TeammateOverlaps(centre, size);
    }

    // CheckIsGrounded asked one step early: would a surface sit under the player's
    // footprint if the body were displaced by `offset`? Same probe shape and same
    // WalkableMask, just moved - so "the next cell has nothing under it" is decided by
    // exactly the rule that will judge the player once they get there.
    private bool IsGroundedAfterOffset(Vector2 offset)
    {
        if (m_Collider == null) return false;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, k_GroundProbeThickness);
        Vector2 centre = new Vector2(
            b.center.x + offset.x, b.min.y + offset.y - k_GroundProbeThickness * 0.5f);

        return Physics2D.OverlapBox(centre, size, 0f, WalkableMask) != null
            || TeammateOverlaps(centre, size);
    }

    // How far the player can drop before landing, capped at maxDistance. Returns
    // maxDistance when nothing is in reach.
    //
    // The probe is a THIN box swept down from the FOOT PLANE - the same shape
    // CheckIsGrounded uses - not the whole body swept down from its centre. A full-height
    // box starts out overlapping anything the body is already touching, and Physics2D
    // reports a cast that begins inside a collider at distance 0. The ceiling was the case
    // that mattered: IsBodyBlockedBetween shrinks its sweep by k_ProbeShrink, so a jump
    // that ends against a roof leaves the head up to 5% of the body's height inside it,
    // and from there this returned 0 for every fall. FallToGround and the passive settle
    // both read that as "landed", so the player hung under the platform and the next Left/
    // Right command walked that hovering body along the underside of it.
    //
    // Starting at the feet means only geometry the player could actually fall onto can
    // answer. Distances are unchanged for a genuine surface below: a downward box cast
    // measures how far the box's leading face travels, and that face is the feet either way.
    private float GroundDistanceBelow(float maxDistance)
    {
        if (m_Collider == null) return maxDistance;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, k_GroundProbeThickness);
        Vector2 origin = new Vector2(b.center.x, b.min.y + k_GroundProbeThickness * 0.5f);

        RaycastHit2D hit = Physics2D.BoxCast(
            origin, size, 0f, Vector2.down, maxDistance, WalkableMask);

        float distance = hit.collider != null ? Mathf.Min(hit.distance, maxDistance) : maxDistance;

        // Co-op: a team-mate below is a surface to land on, exactly like a platform.
        return Mathf.Min(distance, TeammateTopDistanceBelow(b.center.x, size.x, b.min.y, maxDistance));
    }

    // True when the cell one step away in `sign` is filled by something solid.
    //
    // Stepping cell to cell means an obstacle has to be seen BEFORE the step, while it is
    // still a full cell away - so the question is about the destination cell, not about
    // the thin sliver just outside the player's side face the way it was when velocity
    // drove the body into walls before anything noticed.
    //
    // SWEPT, not a static overlap of that cell. The levels build their collision as a
    // CompositeCollider2D with Outlines geometry, which is hollow: it carries edges along
    // the surface of the level and nothing at all in the interior. A box parked inside the
    // destination cell touches none of those edges - it stops 0.05 short of the boundary
    // the wall's outline runs along - so every wall read as empty air and the player
    // walked straight through it. A cast crosses that face, which is where the geometry
    // actually is, and keeps working unchanged if the composite is ever rebuilt as solid
    // polygons instead.
    //
    // A OneWayGate that refuses this direction counts as solid here too — so the walk, the
    // conveyor carry and anything else that asks this question all respect gates.
    private bool IsCellBlocked(float sign, bool includeTeammates = true)
    {
        if (m_Collider == null || Mathf.Approximately(sign, 0f)) return false;

        if (GateRefusingStep(sign) != null) return true;

        // Co-op: a team-mate standing in (or stepping into) the cell fills it. MoveHorizontal
        // leaves this out and asks ArbitrateStep instead, which also lets a robot follow one
        // that is walking away in the same beat.
        if (includeTeammates && IsCellHeldByTeammate(CellOf(m_Rigidbody.position + new Vector2(Mathf.Sign(sign) * GridWorld.CellSize, 0f))))
            return true;

        Bounds b = m_Collider.bounds;

        // Vertically shrunk so the floor the player is standing on - which runs on into
        // the destination cell - is never read as a wall. Horizontally thin because it is
        // the sweep, not the box, that has to reach across the cell boundary.
        Vector2 size = new Vector2(GridWorld.CellSize * 0.1f, b.size.y * 0.8f);

        // Reaches to just inside the FAR edge of the destination cell. Stopping short of
        // that edge matters on outline geometry: it doubles as the near face of the cell
        // beyond, so a sweep that touched it would halt the player a full cell early in
        // front of every wall.
        float distance = GridWorld.CellSize * 1.5f - size.x * 0.5f - 0.05f;

        return Physics2D.BoxCast(
            b.center, size, 0f, new Vector2(Mathf.Sign(sign), 0f),
            distance, WalkableMask).collider != null;
    }

    // The OneWayGate that refuses a one-cell step in `sign`, or null. The same box and reach
    // as IsCellBlocked's wall sweep (see there for why each number is what it is), so a gate
    // stops the player on exactly the cell a wall in the same place would.
    private OneWayGate GateRefusingStep(float sign)
    {
        if (m_Collider == null || Mathf.Approximately(sign, 0f)) return null;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(GridWorld.CellSize * 0.1f, b.size.y * 0.8f);
        float distance = GridWorld.CellSize * 1.5f - size.x * 0.5f - 0.05f;

        return OneWayGate.FirstBlocking(
            b.center, size, new Vector2(Mathf.Sign(sign), 0f), distance, out _);
    }

    // The OneWayGate that refuses sweeping the body from `from` to `to`, or null. The same
    // box as IsBodyBlockedBetween's wall sweep. A zero-length move refuses nothing: gates
    // judge motion, not presence, so a body standing inside a gate is never "blocked" by it.
    private OneWayGate GateRefusingSweep(Vector2 from, Vector2 to)
    {
        if (m_Collider == null) return null;

        Vector2 delta = to - from;
        float distance = delta.magnitude;
        if (distance < Mathf.Epsilon) return null;

        Bounds b = m_Collider.bounds;
        Vector2 colliderOffset = (Vector2)b.center - m_Rigidbody.position;

        return OneWayGate.FirstBlocking(
            from + colliderOffset, b.size * k_ProbeShrink, delta / distance, distance, out _);
    }

    // True when sweeping the body from `from` to `to` would cross something solid. Used by
    // the jump arc, which has no solver to stop it at a wall.
    //
    // SWEPT, for exactly the reason IsCellBlocked is. The levels build their collision as a
    // CompositeCollider2D with Outlines geometry, which is hollow: it carries edges along
    // the surface of the level and nothing at all in the interior. A box tested statically
    // at `to` touches none of those edges once it sits fully inside a wall, so it reported
    // clear air from inside solid rock — and because the probe is shrunk by k_ProbeShrink,
    // there was a 0.05-wide band just past every wall face where that happened. The body
    // crossed the face in one step and kept going, ending up a full cell deep in the wall.
    // A cast crosses the face, which is where the geometry actually is.
    //
    // A OneWayGate the move goes against counts as solid too, so a jump arc meets a refusing
    // gate exactly as it meets a wall: it loses its forward run and rides up and down the face.
    private bool IsBodyBlockedBetween(Vector2 from, Vector2 to)
    {
        if (m_Collider == null) return false;

        if (GateRefusingSweep(from, to) != null) return true;

        Bounds b = m_Collider.bounds;
        Vector2 colliderOffset = (Vector2)b.center - m_Rigidbody.position;
        Vector2 size = b.size * k_ProbeShrink;
        Vector2 delta = to - from;
        float distance = delta.magnitude;

        // Co-op: team-mates are solid. Only a move that pushes further INTO a team-mate is
        // refused, so two bodies that ended up touching can always move apart.
        if (TeammateBlocksMove(from + colliderOffset, to + colliderOffset, size)) return true;

        // Nothing to sweep (a purely vertical step at the apex, say) — ask about the
        // destination itself, which is all a zero-length cast could report anyway.
        if (distance < Mathf.Epsilon)
            return Physics2D.OverlapBox(to + colliderOffset, size, 0f, WalkableMask) != null;

        return Physics2D.BoxCast(
            from + colliderOffset, size, 0f, delta / distance, distance, WalkableMask).collider != null;
    }

    // Returns the PushBrick occupying the cell one step away in `signedDirection`, or
    // null. Queries every layer so the brick does not have to sit on the Ground layer.
    private PushBrick CheckPushBrick(float signedDirection)
    {
        if (m_Collider == null || Mathf.Approximately(signedDirection, 0f)) return null;

        Bounds b = m_Collider.bounds;
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, b.size.y * 0.8f);
        Vector2 centre = new Vector2(
            b.center.x + Mathf.Sign(signedDirection) * GridWorld.CellSize, b.center.y);

        int count = Physics2D.OverlapBox(centre, size, 0f, m_NoFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            Collider2D hit = m_OverlapResults[i];
            if (hit == m_Collider || hit.isTrigger) continue;

            PushBrick brick = hit.GetComponentInParent<PushBrick>();
            if (brick == null) continue;

            // Ignore a brick the player is standing ON: its top sits at or below the
            // player's feet, so it is a floor, not a wall to push. Without this the brick
            // gets shoved out from under the player the moment they land on top of it.
            if (hit.bounds.max.y <= m_Collider.bounds.min.y + 0.1f) continue;

            return brick;
        }
        return null;
    }

#if UNITY_EDITOR
    // Draws the ground probe (green) and the two destination-cell probes (cyan) so the
    // collider size and the cell alignment can be checked in the Scene view.
    private void OnDrawGizmosSelected()
    {
        Collider2D col = m_Collider != null ? m_Collider : GetComponent<Collider2D>();
        if (col == null) return;

        Bounds b = col.bounds;

        Gizmos.color = Color.green;
        Gizmos.DrawWireCube(
            new Vector3(b.center.x, b.min.y - k_GroundProbeThickness * 0.5f, 0f),
            new Vector3(b.size.x * k_ProbeShrink, k_GroundProbeThickness, 0f));

        // The blocked-cell sweeps: drawn as the region each cast covers, so the reach can
        // be checked against the cell boundaries it has to land between.
        Gizmos.color = Color.cyan;
        float span = GridWorld.CellSize * 1.5f - 0.05f + GridWorld.CellSize * 0.05f;
        for (int sign = -1; sign <= 1; sign += 2)
        {
            Gizmos.DrawWireCube(
                new Vector3(b.center.x + sign * span * 0.5f, b.center.y, 0f),
                new Vector3(span, b.size.y * 0.8f, 0f));
        }
    }
#endif

    // Settles the player onto the grid after every move/jump, eliminating the
    // floating-point drift that accumulates over a command.
    //
    // BOTH axes snap to a whole unit, because cell centres are at integer world
    // coordinates (see GridWorld). Y used to snap to the 0.5 grid to "sit flush on
    // platforms placed on the half grid" - but a half-integer Y is exactly a body
    // straddling two rows, which is the drift this method exists to remove. It made the
    // snap preserve the fractional positions the physics solver produced instead of
    // correcting them. Any platform that genuinely needs a half-unit surface must be
    // moved onto the cell grid instead.
    private void SnapToGrid()
    {
        m_Rigidbody.position = GridWorld.SnapToCell(m_Rigidbody.position);
    }

    // --- Co-op: team-mates are solid bodies ---------------------------------------
    //
    // GDD "Character Collision System": the robots cannot pass through each other or share a
    // cell, a robot can stand (and land) on a team-mate's head, and a jump can carry one over
    // the other. Every probe above asks the helpers here in addition to the level geometry.
    // Team-mates are tested as plain boxes (their collider bounds) rather than through the
    // physics layers, so a character never detects its own collider and single-character
    // levels — where there are no team-mates — are untouched.

    private static readonly List<PlayerController> s_NoTeam = new List<PlayerController>();

    private static IReadOnlyList<PlayerController> Team()
    {
        PlayerParty party = PlayerParty.Coop;
        return party != null ? party.Members : s_NoTeam;
    }

    // A team-mate whose body is in the level and solid right now: not dead, not through the
    // exit, not hidden for an arrival, not inside a cannon or a lift.
    private bool IsSolidTeammate(PlayerController m) =>
        m != null && m != this && m.isActiveAndEnabled && !m.m_IsDead && !m.m_IsWinning &&
        !m.m_IsPortalAnimating && !m.m_IsRidingCannon && !m.m_IsRidden &&
        m.m_Collider != null && m.m_Collider.enabled;

    private const float k_TeamTouchSlack = 0.02f;

    private static bool BoxesOverlap(Vector2 centre, Vector2 size, Bounds other, float slack = k_TeamTouchSlack)
    {
        Vector2 half = size * 0.5f;
        return centre.x + half.x > other.min.x + slack && centre.x - half.x < other.max.x - slack
            && centre.y + half.y > other.min.y + slack && centre.y - half.y < other.max.y - slack;
    }

    private static float OverlapArea(Vector2 centre, Vector2 size, Bounds other)
    {
        Vector2 half = size * 0.5f;
        float w = Mathf.Min(centre.x + half.x, other.max.x) - Mathf.Max(centre.x - half.x, other.min.x);
        float h = Mathf.Min(centre.y + half.y, other.max.y) - Mathf.Max(centre.y - half.y, other.min.y);
        return w > 0f && h > 0f ? w * h : 0f;
    }

    // True when the box touches a solid team-mate's body.
    private bool TeammateOverlaps(Vector2 centre, Vector2 size)
    {
        var team = Team();
        for (int i = 0; i < team.Count; i++)
            if (IsSolidTeammate(team[i]) && BoxesOverlap(centre, size, team[i].m_Collider.bounds, 0f))
                return true;
        return false;
    }

    // Distance from the feet (at footY, a strip `width` wide around centreX) down to the top of
    // the nearest team-mate below, or maxDistance when none is in reach.
    private float TeammateTopDistanceBelow(float centreX, float width, float footY, float maxDistance)
    {
        float best = maxDistance;
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m)) continue;
            Bounds o = m.m_Collider.bounds;
            if (centreX + width * 0.5f <= o.min.x || centreX - width * 0.5f >= o.max.x) continue;
            float gap = footY - o.max.y;
            if (gap < -k_ProbeShrinkSlack) continue;            // beside or above us, not below
            best = Mathf.Min(best, Mathf.Max(0f, gap));
        }
        return best;
    }

    private const float k_ProbeShrinkSlack = 0.06f;

    // A sweep of the body box from `fromCentre` to `toCentre` that ends deeper inside a
    // team-mate than it started.
    private bool TeammateBlocksMove(Vector2 fromCentre, Vector2 toCentre, Vector2 size)
    {
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m)) continue;
            Bounds o = m.m_Collider.bounds;
            if (!BoxesOverlap(toCentre, size, o)) continue;
            if (OverlapArea(toCentre, size, o) > OverlapArea(fromCentre, size, o) + 1e-4f) return true;
        }
        return false;
    }

    // A team-mate occupies `cell` now, or has claimed it for the step it is taking.
    private bool IsCellHeldByTeammate(Vector2Int cell)
    {
        Vector2 centre = new Vector2(cell.x, cell.y) * GridWorld.CellSize;
        Vector2 size = new Vector2(GridWorld.CellSize * 0.8f, GridWorld.CellSize * 0.8f);
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m)) continue;
            if (m.m_StepState != StepState.None && m.m_StepTo == cell) return true;
            if (m.m_StepState == StepState.Moving && m.m_StepFrom == cell) continue;   // leaving it
            if (BoxesOverlap(centre, size, m.m_Collider.bounds)) return true;
        }
        return false;
    }

    private const float k_LaunchProbeDepth = 0.3f;

    // The NOVA (or other launch pad) this character is standing on, or null.
    private RobotAbility LaunchPadUnderFeet()
    {
        if (m_Collider == null) return null;
        Bounds b = m_Collider.bounds;
        // A generous band under the feet, unlike the thin ground probe: whether a landing
        // settled flush or a hair above the pad must not decide whether the launch fires.
        // The shrunk width still keeps a robot merely standing BESIDE the pad out of it.
        Vector2 size = new Vector2(b.size.x * k_ProbeShrink, k_LaunchProbeDepth);
        Vector2 centre = new Vector2(b.center.x, b.min.y);
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m) || !BoxesOverlap(centre, size, m.m_Collider.bounds, 0f)) continue;
            if (m.m_Collider.bounds.max.y > b.min.y + k_LaunchProbeDepth * 0.5f) continue; // not under us
            RobotAbility pad = m.Ability;
            if (pad != null && pad.IsLaunchPad) return pad;
        }
        return null;
    }

    // Height of the highest team-mate top in the column at `x`, below `fromY`, ignoring any
    // team-mate stacked on top of this character. Null when the column holds none.
    private float? TeammateTopInColumn(float x, float fromY)
    {
        float? best = null;
        Bounds me = m_Collider.bounds;
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m)) continue;
            Bounds o = m.m_Collider.bounds;
            if (x <= o.min.x || x >= o.max.x || o.max.y >= fromY) continue;
            bool ridingOnMe = o.min.y >= me.max.y - k_ProbeShrinkSlack &&
                              o.max.x > me.min.x && o.min.x < me.max.x;
            if (ridingOnMe) continue;
            if (!best.HasValue || o.max.y > best.Value) best = o.max.y;
        }
        return best;
    }

    // ─── Simultaneous steps ──────────────────────────────────────────────────────
    //
    // Both robots step in the same beats, often on the same physics frame. Deciding "is the
    // next cell free?" one robot at a time would let whichever happened to run first win, so
    // the outcome of the same queues could differ between runs. Instead, when a team-mate is
    // close, each step is posted first and judged a couple of physics frames later, once every
    // robot starting a step at the same moment has posted its own:
    //   • two robots stepping into the same cell     → both stop (they bump)
    //   • two robots stepping into each other (swap)  → both stop (no passing through)
    //   • a robot stepping into a cell being vacated  → waits for that robot's verdict, then
    //                                                   follows it if it really moves
    //   • a robot stepping into a standing team-mate  → stops, exactly as at a wall

    private enum StepState { None, Pending, Moving }

    private StepState m_StepState;
    private Vector2Int m_StepFrom;
    private Vector2Int m_StepTo;
    private bool m_StepTieBlocked;
    private bool m_StepAllowed;

    private const int k_StepArbitrationRadius = 3;

    private bool NeedsStepArbitration()
    {
        Vector2Int here = CellOf(m_Rigidbody.position);
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            // A team-mate that is not running its queue cannot step into anything; the plain
            // occupancy test in IsCellBlocked is enough for it. The distance test is between the
            // two bodies, so both robots always agree on whether to arbitrate.
            if (!IsSolidTeammate(m) || !m.m_IsGamePlaying) continue;
            Vector2Int there = CellOf(m.m_Rigidbody.position);
            if (Mathf.Abs(there.x - here.x) <= k_StepArbitrationRadius &&
                Mathf.Abs(there.y - here.y) <= k_StepArbitrationRadius)
                return true;
        }
        return false;
    }

    private IEnumerator ArbitrateStep(Vector2Int from, Vector2Int to)
    {
        m_StepFrom = from;
        m_StepTo = to;
        m_StepTieBlocked = false;
        m_StepState = StepState.Pending;

        // Long enough for a team-mate that started this beat a frame later to post too.
        yield return new WaitForFixedUpdate();
        yield return new WaitForFixedUpdate();

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int verdict = JudgeStep();
            if (verdict >= 0)
            {
                m_StepAllowed = verdict == 1;
                m_StepState = m_StepAllowed ? StepState.Moving : StepState.None;
                yield break;
            }
            yield return new WaitForFixedUpdate();
        }

        m_StepAllowed = false;
        m_StepState = StepState.None;
    }

    // 1 = step, 0 = blocked, -1 = waiting on a team-mate's own verdict.
    private int JudgeStep()
    {
        if (m_StepTieBlocked) return 0;

        Vector2 targetCentre = new Vector2(m_StepTo.x, m_StepTo.y) * GridWorld.CellSize;
        Vector2 cellSize = new Vector2(GridWorld.CellSize * 0.8f, GridWorld.CellSize * 0.8f);

        int verdict = 1;
        var team = Team();
        for (int i = 0; i < team.Count; i++)
        {
            PlayerController m = team[i];
            if (!IsSolidTeammate(m)) continue;

            switch (m.m_StepState)
            {
                case StepState.Moving:
                    if (m.m_StepTo == m_StepTo) return 0;
                    break;

                case StepState.Pending:
                    if (m.m_StepTo == m_StepTo || (m.m_StepTo == m_StepFrom && m.m_StepFrom == m_StepTo))
                    {
                        m.m_StepTieBlocked = true;   // symmetric: it stops too
                        return 0;
                    }
                    if (m.m_StepFrom == m_StepTo) verdict = -1;   // following it: wait for its verdict
                    break;

                default:
                    if (BoxesOverlap(targetCentre, cellSize, m.m_Collider.bounds)) return 0;
                    break;
            }
        }
        return verdict;
    }

    // A small "bump" where two robots met.
    private void PlayTeammateBump(float sign)
    {
        Vector2 at = m_Rigidbody.position + new Vector2(sign * GridWorld.HalfCell, 0f);
        CoopVfx.Burst(this, at, new Color(1f, 1f, 1f, 0.8f), 0.2f, 1.1f, 0.25f);
    }

    // --- Turn End / Abort --------------------------------------------------------

    private void EndTurn()
    {
        m_IsGamePlaying = false;
        m_IsWalking = false;

        // Co-op: this character's queue has run out, but the turn ends only when every
        // character's has. It waits where it stands; the party runs the reset for the team.
        PlayerParty party = PlayerParty.Coop;
        if (party != null)
        {
            party.NotifyRunFinished(this);
            return;
        }

        m_EndTurnCoroutine = StartCoroutine(WaitForEndStuff());
    }

    // Stops the execution coroutine immediately (called on spike/win triggers)
    private void AbortExecution()
    {
        m_IsGamePlaying = false;

        if (m_ExecutionCoroutine != null)
        {
            StopCoroutine(m_ExecutionCoroutine);
            m_ExecutionCoroutine = null;
        }

        if (m_EndTurnCoroutine != null)
        {
            StopCoroutine(m_EndTurnCoroutine);
            m_EndTurnCoroutine = null;
        }

        // StopCoroutine above can kill MoveHorizontal / PerformJump / a waypoint transport
        // part-way through, so the lines that would have cleared these never run. Left set,
        // m_IsScriptedMotion would permanently disable the passive settle in FixedUpdate
        // and the player would hover the next time the ground went away.
        m_IsScriptedMotion = false;
        m_IsWalking = false;
        m_IsPushing = false;
        m_IsAirborne = false;
        m_IsGroundPounding = false;
        m_PassiveFallSpeed = 0f;
        m_PassiveFallDistance = 0f;
        m_StepState = StepState.None;
        m_StepTieBlocked = false;

        // Same reasoning for the cannon flight's two presentation effects. A shot killed
        // part-way — a death, a checkpoint, a win triggered mid-air — never reaches the
        // lines that put the body upright and stop the streak, and a player left lying on
        // their side trailing a ribbon stays that way for the rest of the level.
        //
        // The portal spin is the one thing that legitimately owns the rotation, so it is
        // left alone: it sets the pose every frame and finishes upright by itself.
        if (!m_IsPortalAnimating) transform.rotation = Quaternion.identity;

        if (m_CannonTrail != null)
        {
            m_CannonTrail.emitting = false;
            m_CannonTrail.Clear();
        }

        // And the third: the body is HIDDEN from the moment it is loaded into a barrel
        // until the shot animation reaches its launch frame, so a shot killed anywhere in
        // that window leaves an invisible player standing around for the rest of the level.
        // The death routine has a re-enable of its own further down, but nothing covers a
        // checkpoint or a win landing inside the wind-up.
        if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = true;
    }

    // Short delay before resetting position and unlocking UI
    private IEnumerator WaitForEndStuff()
    {
        // Restore time scale in case any slow-motion was still active.
        // WaitForSecondsRealtime is unaffected by Time.timeScale so the reset always fires on time.
        Time.timeScale = 1f;
        Time.fixedDeltaTime = 0.02f;

        yield return new WaitForSecondsRealtime(0.5f);

        // Hazards are NOT disarmed here. The turn ending doesn't make the player any
        // less of a body standing in the level — it just resets them to spawn, where
        // they stay hittable like anywhere else.

        // The attempt is over and the body is about to be pulled back to spawn. Leave a
        // faded marker standing where it got to, so the next sequence is entered against a
        // picture of where this one ran out. Recorded here rather than the moment the
        // sequence ended, so the half second above has settled the body onto the ground
        // first and the ghost is not left hanging in mid-air.
        //
        // Skipped for a body that is STILL falling when the reset comes: the sequence ran
        // out over a drop and nothing has stopped it yet, so there is no spot to mark —
        // only a ghost hanging in mid-air, or one at the bottom of a pit where the player
        // will never see it.
        if (!m_IsAirborne)
            AttemptGhostService.Instance?.RecordStop(m_SpriteRenderer, m_StartPosition);

        // The doorway is what puts the player back at spawn, exactly as it does after a
        // death — a turn ending is an arrival like any other. Resolved before anything
        // moves, because a level with no entry door keeps the plain snap-back below.
        LevelEntryDoor entryDoor = ResolveEntryDoor();

        // From here the reset can no longer be called off. The handle a checkpoint cancels
        // a PENDING reset through is dropped before the player starts leaving the level: a
        // lever firing mid-departure would otherwise stop this coroutine with the body spun
        // down to nothing and nothing left running to bring it back.
        m_EndTurnCoroutine = null;

        // Out of the level where the sequence ran out, rather than being yanked off the
        // spot: the same spin — and the same burst — that takes the player into the exit
        // door on a win. The stop ghost has already been left standing there, so the body
        // spinning away reads as being recalled off its own marker.
        if (entryDoor != null)
        {
            SpawnParticleEffect(m_DoorEnterEffect, m_Rigidbody.position, m_DoorEnterEffectScale);
            yield return PlayExitPortalRoutine();
        }

        // Use rigidbody position reset (not transform) to keep physics state consistent
        m_Rigidbody.position = m_StartPosition;
        m_PassiveFallSpeed = 0f;
        m_PassiveFallDistance = 0f;
        m_IsPushing = false;
        m_IsGroundPounding = false;
        transform.localScale = m_OriginalScale;   // restore spawn facing

        // Shrunk away again in the same breath as that facing restore — no frame renders
        // between the two, so a body that has just spun out never flashes back on at
        // spawn — and left that way for the doctor's reaction and the doorway's rise.
        if (entryDoor != null) HideForArrival();

        // A turn that ended without winning is a failed attempt — count it toward the
        // combined tally; the doctor gloats on every Nth failure before input resets.
        if (EvilDoctorAnimationController.Instance != null)
            yield return EvilDoctorAnimationController.Instance.RegisterFailureRoutine();

        // The level puts itself back together while the player is still out of it: platforms
        // and riding bricks go home and the sequence is cleared BEFORE the doorway hands
        // them back, so they come out onto a level that is ready to be played again.
        GameManager.Instance?.PlayEnded();

        if (entryDoor != null)
            yield return ArriveThroughDoorRoutine(entryDoor);
    }

    // The entry doorway handing the player back into the level: the body is taken out of
    // play and shrunk away, the doorway rises out of the floor, opens, spins them out onto
    // their start cell and sinks away again — and only then is the level theirs to play.
    //
    // Shared by the two ways a level takes the player back: a death, and a turn that ran
    // out without winning. HideForArrival runs here as well as at each caller's own hiding
    // point because the end of a turn gives input back to the UI on its way in (PlayEnded),
    // and the doorway's rise and open is long enough to enter a whole new sequence during.
    private IEnumerator ArriveThroughDoorRoutine(LevelEntryDoor door)
    {
        HideForArrival();
        yield return door.DeliverPlayerRoutine();
        DeviceInputProvider.Instance?.SetEnabled(true);
    }

    // --- Co-op team hooks (driven by PlayerParty) ------------------------------------

    /// <summary>True from a hazard killing this character until the level puts it back.</summary>
    public bool IsDead => m_IsDead;

    /// <summary>True once this character has touched the open exit door.</summary>
    public bool IsWinning => m_IsWinning;

    /// <summary>True while hidden for, or spinning through, an arrival or an exit.</summary>
    public bool IsPortalAnimating => m_IsPortalAnimating;

    /// <summary>True while this character's feet are stepping along the ground.</summary>
    public bool IsFootstepping =>
        (m_IsGamePlaying || m_IsWinning) && m_IsWalking && !m_IsAirborne && !m_IsDead;

    /// <summary>
    /// Stops this character's run where it stands without ending the turn — used when a
    /// team-mate aborts the run at a checkpoint (lever, laser controller, switch).
    /// </summary>
    internal void HaltInPlace()
    {
        if (m_IsDead || m_IsWinning) return;
        AbortExecution();
    }

    /// <summary>
    /// Freezes this character for a team reset that another character's death has started:
    /// its run stops, and hazards leave it alone until the reset puts it back at spawn.
    /// </summary>
    internal void FreezeForTeamReset()
    {
        if (!m_IsWinning) AbortExecution();
        m_IsHazardable = false;
    }

    /// <summary>
    /// Puts this character back on its start cell as a normal, live body — whatever it was
    /// doing: standing, dead (body hidden), or already through the exit door. Used by both
    /// team resets (a death, or a turn that ended without the whole team getting out).
    /// </summary>
    internal void RestoreAtSpawn()
    {
        AbortExecution();

        m_Rigidbody.position = m_StartPosition;
        m_PassiveFallSpeed = 0f;
        m_PassiveFallDistance = 0f;
        m_IsPushing = false;
        m_IsGroundPounding = false;
        m_IsScriptedMotion = false;
        m_IsRidingCannon = false;
        m_IsRidden = false;
        m_RideInterruptedTurn = false;
        m_IsWinning = false;
        m_IsPortalAnimating = false;
        m_IsDead = false;
        m_IsHazardable = true;

        transform.localScale = m_OriginalScale;
        transform.rotation = Quaternion.identity;
        if (m_Collider != null) m_Collider.enabled = true;
        if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = true;
        m_Animator?.Play(PlayerAnimState.Idle);
    }

    /// <summary>Shrinks this character away to wait for the entry door to deliver it.</summary>
    internal void HideForTeamArrival() => HideForArrival();

    /// <summary>
    /// First half of a co-op turn reset for one character: leaves a stop marker where the
    /// run ran out, spins out of the level (when there is an entry door to come back through)
    /// and is put back on the start cell, hidden if the door is going to deliver it.
    /// </summary>
    internal IEnumerator LeaveForTeamResetRoutine(LevelEntryDoor entryDoor)
    {
        // Already out through the exit door (or blown apart): nothing left standing to mark.
        bool standingInLevel = !m_IsWinning && !m_IsDead;

        if (standingInLevel && !m_IsAirborne)
            AttemptGhostService.Instance?.RecordStop(m_SpriteRenderer, m_StartPosition);

        if (standingInLevel && entryDoor != null)
        {
            SpawnParticleEffect(m_DoorEnterEffect, m_Rigidbody.position, m_DoorEnterEffectScale);
            yield return PlayExitPortalRoutine();
        }

        RestoreAtSpawn();
        if (entryDoor != null) HideForArrival();
    }

    // --- Collision ---------------------------------------------------------------

    private void OnTriggerEnter2D(Collider2D other)
    {
        if (!m_IsHazardable || GameManager.Instance == null) return;

        if (IsLethalSpike(other))
        {
            AbortExecution();
            StartCoroutine(DeathRoutine());
        }
        else if (other.CompareTag("Door"))
        {
            // The door's collider spans the whole doorway, so this fires again on every
            // step the player takes into it. Only the first touch owns the win.
            if (!m_IsWinning && IsDoorOpen(other))
            {
                m_IsWinning = true;
                StartCoroutine(WinRoutine(other));
            }
        }
    }

    // Normally the door is open because the battery went into its socket, which is what
    // IsKeyCollected records. The early levels have no battery and no socket at all, so
    // their door is authored to open on its own — that door says so itself, and touching it
    // is the win.
    private bool IsDoorOpen(Collider2D door)
    {
        if (GameManager.Instance.IsKeyCollected) return true;

        LevelExitDoor exit = door.GetComponentInParent<LevelExitDoor>();
        return exit != null && exit.OpensWithoutKey;
    }

    private IEnumerator WinRoutine(Collider2D door)
    {
        // Co-op: one character through the door is not yet a win — PlayerParty decides when
        // the team has got out, and runs the level's outro then.
        PlayerParty party = PlayerParty.Coop;
        if (party != null)
        {
            yield return TeamMemberExitRoutine(door, party);
            yield break;
        }

        SaveLevelCompletion();

        // The level is won — don't let a hazard kill the player during the entry or
        // the fade out.
        m_IsHazardable = false;

        // The record of the failed attempts goes with the level: the ghosts are cleared on
        // the touch that wins it, so the door animation plays over a clean level rather
        // than over a crowd of everything that didn't work.
        AttemptGhostService.ClearAll();

        m_WinFeel.Play(transform.position);

        // The door interrupts whatever was running outright: the command in flight is
        // dropped where it stands, mid-arc if need be, and the portal takes over from that
        // exact spot. Also cancels a pending end-of-turn reset, which would otherwise yank
        // the player back to spawn in the middle of the win.
        AbortExecution();

        AudioManager.Instance?.SetWalking(false);
        AudioManager.Instance?.PlayWin();

        yield return EnterExitDoorRoutine(door);

        yield return LevelOutroRoutine(door);
    }

    // Co-op: this character walks into the open exit door and waits inside it for the rest of
    // the team. The party is told only once it is fully inside, so a turn reset can never
    // start while it is still part-way through the doorway.
    private IEnumerator TeamMemberExitRoutine(Collider2D door, PlayerParty party)
    {
        m_IsHazardable = false;
        m_WinFeel.Play(transform.position);
        AbortExecution();

        yield return EnterExitDoorRoutine(door);

        party.NotifyExited(this, door);
    }

    /// <summary>
    /// The end of a won level, once the whole team is through the door: records the
    /// completion and plays the outro. Run by <see cref="PlayerParty"/> on the last character in.
    /// </summary>
    internal IEnumerator TeamWinRoutine(Collider2D door)
    {
        SaveLevelCompletion();
        AttemptGhostService.ClearAll();
        AudioManager.Instance?.SetWalking(false);
        AudioManager.Instance?.PlayWin();
        yield return LevelOutroRoutine(door);
    }

    // Spin and travel into the exit doorway, the effect burst there, and the body parked on the
    // door's interaction point for the rest of the level.
    private IEnumerator EnterExitDoorRoutine(Collider2D door)
    {
        // Spin and travel TOGETHER, rather than walking in and then spinning on the spot.
        // The exit portal animation owns the spin and the shrink; the travel underneath it
        // only moves the body, at the pace the player walks — the two are no longer fitted
        // to a shared duration, so whichever finishes first simply waits for the other.
        // Both are awaited, so the outro below starts only once the player is standing on
        // the interaction point AND fully spun out.
        Coroutine spin = StartCoroutine(PlayExitPortalRoutine());
        yield return TravelToDoorInteractionPoint(door);
        yield return spin;

        // The player is now inside the door — on its interaction point and spun down to
        // nothing. The burst goes off there, punctuating the moment they vanish. Spawned
        // from the resolved point rather than the body's position, so a travel that hit its
        // timeout still puts the effect in the doorway where it belongs.
        SpawnParticleEffect(
            m_DoorEnterEffect, ResolveDoorInteractionPoint(door), m_DoorEnterEffectScale);

        // Parks the body for the rest of the outro. The portal hands the motion flags back
        // when it finishes — correct for the spawn spin, which returns the player to normal
        // play — but here the player has just been deposited on the door's interaction
        // point, and a doorway point is usually in mid-air. Handed back, the passive settle
        // in FixedUpdate immediately starts dropping them: invisible at zero scale, but the
        // camera follows the player and would sink with them through the doctor reaction and
        // the fade. Never restored, because the scene is on its way out behind this.
        m_IsScriptedMotion = true;
    }

    // Immediately persist level completion and next unlock on win.
    private static void SaveLevelCompletion()
    {
        int currentLevelIndex = (LevelContext.Instance != null && LevelContext.Instance.CurrentLevel > 0)
            ? LevelContext.Instance.CurrentLevel
            : UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;

        if (currentLevelIndex <= 0)
        {
            string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var match = System.Text.RegularExpressions.Regex.Match(sceneName, @"\d+");
            if (match.Success && int.TryParse(match.Value, out int parsed))
            {
                currentLevelIndex = parsed;
            }
            else
            {
                currentLevelIndex = 1;
            }
        }

        ModernLevelSelection.SaveManager.SetCompleted(currentLevelIndex);
        int nextLevelIndex = currentLevelIndex + 1;
        if (ModernLevelSelection.SaveManager.GetHighestUnlocked() < nextLevelIndex)
        {
            ModernLevelSelection.SaveManager.SetHighestUnlocked(nextLevelIndex);
        }

        if (ModernLevelSelection.LevelManager.Instance != null)
            ModernLevelSelection.LevelManager.Instance.CompleteLevel(currentLevelIndex, 0);
    }

    // The level's exit, once the player (or, in co-op, the whole team) is inside the door.
    private IEnumerator LevelOutroRoutine(Collider2D door)
    {
        // The door shuts behind them. Awaited rather than fired and forgotten, so the doctor's
        // reaction and the fade play over a closed doorway instead of starting while it is
        // still swinging shut. The door owns the animation and its doorway effect; all this
        // knows is that the player is in and the level is over.
        LevelExitDoor exit = door != null ? door.GetComponentInParent<LevelExitDoor>() : null;
        if (exit != null)
            yield return exit.CloseRoutine();

        // ...and the level takes itself apart behind them: the pipe run empties from the door
        // end back to the socket and both doorways sink into the floor. The mirror of the
        // build the level opened with, and awaited for the same reason the door close above
        // is — the fade should carry away a level that has finished leaving, not interrupt it.
        if (LevelBuildDirector.Instance != null)
            yield return LevelBuildDirector.Instance.TeardownRoutine();

        // Doctor reacts (sad) — wait for the full reaction before leaving the level.
        if (EvilDoctorAnimationController.Instance != null)
            yield return EvilDoctorAnimationController.Instance.PlayLevelCompletedRoutine();

        // Byte points out a memory shard left lying in the level, after the doctor so the two
        // never talk over each other. Completes in a single frame when there was none to miss.
        yield return ByteHintController.MissedShardRoutine();

        // Any memory-shard story the player has earned but not seen plays here — after the level
        // has finished taking itself apart, before the fade. Shards are picked up mid-level but
        // their cutscenes are queued to this point so a puzzle is never interrupted mid-solve.
        // Completes in a single frame when nothing is pending, so this costs a normal win nothing.
        yield return Collectables.MemoryStoryPresenter.PlayPendingRoutine();

        yield return new WaitForSecondsRealtime(0.2f);
        if (UIManager.Instance != null)
            yield return StartCoroutine(UIManager.Instance.FadeRoutine(0f, 1f));
        GameManager.Instance.LoadNextLevel();
    }

    // Carries the player from wherever the door caught them to the doorway's interaction
    // point. Position ONLY — the exit portal animation running alongside owns the spin, the
    // shrink and the sprite, so this must not touch the transform's scale or rotation.
    //
    // Deliberately does NOT settle the player on the ground first, and does not wait for the
    // command in flight to finish. The walk-in this replaced did both: a win taken mid-jump
    // had its arc cut off in the air and then dropped the player straight down the door's
    // face before the walk across could even start. Travelling from the exact spot the door
    // was touched is what makes it read as the door pulling them in.
    //
    // Travels at exactly the pace a Left/Right command walks, in the SAME one-cell steps
    // through the SAME MoveOverTime — so the last stretch into the doorway is
    // frame-for-frame the motion the player was already watching, not a separate glide.
    //
    // It is therefore NOT fitted to the spin's duration. Fitting it was what made the pace
    // arbitrary: the same one-second lerp covered whatever distance the door happened to be
    // away, so a win taken from two cells out crawled and one taken from across the doorway
    // shot across. The spin runs alongside on its own clock and simply carries on spinning
    // on the spot once the player arrives — which is the common case, since the door is
    // normally caught a cell or two from its interaction point.
    //
    // Nothing here manages m_IsScriptedMotion: m_IsPortalAnimating is already set for the
    // whole of this, which is what holds the passive settle in FixedUpdate off the body.
    // Position ONLY — the portal alongside owns the scale and the rotation.
    //
    // The step loop is capped by k_DoorApproachTimeout so a mis-placed interaction point
    // can't leave the player travelling forever at a door that ends the level.
    private IEnumerator TravelToDoorInteractionPoint(Collider2D door)
    {
        Vector2 target = ResolveDoorInteractionPoint(door);
        float startTime = Time.time;

        while (Vector2.Distance(m_Rigidbody.position, target) > 0.01f &&
               Time.time - startTime < k_DoorApproachTimeout)
        {
            Vector2 toTarget = target - m_Rigidbody.position;
            float remaining = toTarget.magnitude;

            // A whole cell per step, at the command's per-cell duration. The interaction
            // point is normally a whole number of cells away, so every step is a full one;
            // the short final step only exists for a point placed off-grid, and it takes
            // proportionally less time so even that fragment travels at the same speed.
            float stepDistance = Mathf.Min(remaining, GridWorld.CellSize);

            yield return MoveOverTime(
                m_Rigidbody.position + toTarget * (stepDistance / remaining),
                CommandStepDuration * (stepDistance / GridWorld.CellSize));
        }

        m_Rigidbody.position = target;
    }

    // A door carrying LevelExitDoor names its own interaction point. Anything else — a
    // level authored before that component existed — falls back to the middle of the
    // doorway at the height the player is already standing at, so the walk-in still
    // happens without every door needing to be re-wired.
    private Vector2 ResolveDoorInteractionPoint(Collider2D door)
    {
        if (door == null) return m_Rigidbody.position;

        LevelExitDoor exit = door.GetComponentInParent<LevelExitDoor>();
        if (exit != null) return exit.InteractionPosition;

        return new Vector2(door.bounds.center.x, m_Rigidbody.position.y);
    }

    private System.Collections.IEnumerator DeathRoutine()
    {
        // Runs before the first yield, so the hazard that triggered this death cannot
        // fire again on the following frame and start a second death routine.
        m_IsHazardable = false;

        // Co-op: one death resets the whole team. The first character to die claims the
        // reset and freezes everyone else on the spot; a second death in the same moment (or
        // one during a reset already under way) only plays its explosion — the claimed reset
        // brings that body back along with the rest.
        PlayerParty party = PlayerParty.Coop;
        bool ownsReset = party == null || party.ClaimTeamReset(this);

        AudioManager.Instance?.SetWalking(false);
        AudioManager.Instance?.PlayDeath();

        // Byte is blown apart rather than played through a death clip: the body vanishes
        // on the same frame the explosion lands, and the debris pieces are what the player
        // watches until the fade takes over.
        m_IsDead = true;
        if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = false;

        // Unparented, so both effects keep playing where the player died while the reset
        // below teleports the body back to spawn underneath them.
        ParticleEffectSpawner.Spawn(m_DeathExplosion, transform.position);
        GameObject debris = ParticleEffectSpawner.Spawn(m_DeathDebris, transform.position);

        CameraController.Instance?.Shake(m_DeathShakeMagnitude, m_DeathShakeDuration);

        // Fired on the same frame as the explosion, from where the body was standing: the
        // hold lands on the blast, and the shockwave rolls out through whatever props are
        // near enough to feel it.
        m_DeathFeel.Play(transform.position);

        yield return new WaitForSecondsRealtime(1f);

        // The wreckage stays on the floor for the rest of the level, greyed out, marking
        // where this attempt was killed. Read exactly here: a second is long enough for
        // every piece to have arced, bounced and come to rest, and short enough that they
        // are all still alive to be read off the systems — the debris lifetimes start at
        // 1.1s, and the spawner destroys the whole effect at the end of them.
        AttemptGhostService.Instance?.RecordBlast(debris, m_SpriteRenderer);

        // Co-op: a team-mate's death already owns the reset, and will put this body back.
        if (!ownsReset) yield break;

        // Count this death toward the combined failure tally — the doctor gloats on
        // every Nth failure. Awaited so the restart waits for the full reaction.
        if (EvilDoctorAnimationController.Instance != null)
            yield return EvilDoctorAnimationController.Instance.RegisterFailureRoutine();

        // Reset the level in place instead of reloading the scene, so the per-scene
        // failure tally survives: fade out ? reset ? fade back in.
        if (UIManager.Instance != null)
            yield return StartCoroutine(UIManager.Instance.FadeRoutine(0f, 1f));

        Time.timeScale = 1f;
        Time.fixedDeltaTime = 0.02f;

        GameManager.Instance?.SoftResetLevel();

        if (party != null)
        {
            // Co-op: every character goes back to its own start cell, live and visible —
            // the one that died, any frozen team-mates, and any already through the exit.
            party.RestoreAllAtSpawn();
        }
        else
        {
            m_Rigidbody.position = m_StartPosition;
            m_PassiveFallSpeed = 0f;
            m_PassiveFallDistance = 0f;
            m_IsPushing = false;
            m_IsGroundPounding = false;
            transform.localScale = m_OriginalScale;   // restore spawn facing

            // Death done — put the body back on screen and hand it to the normal
            // idle/run/jump animation. Both happen behind the black fade.
            m_IsDead = false;
            if (m_SpriteRenderer != null) m_SpriteRenderer.enabled = true;
            m_Animator?.Play(PlayerAnimState.Idle);

            // A normal body again, back at spawn — hazards apply once more. (If spawn itself
            // sits in a beam this kills again immediately, which is the honest answer: the
            // level would be unplayable and should be fixed there, not masked here.)
            m_IsHazardable = true;
        }

        // A respawn is an arrival, so the level's entry door does it: the doorway comes back
        // up out of the floor, opens, and hands the player out onto their start cell exactly
        // as it did when the level began. Shrunk away BEFORE the fade — the level has to come
        // up empty, or the body would be standing on the start cell in full view and then pop
        // out of existence the moment the doorway opened.
        LevelEntryDoor entryDoor = ResolveEntryDoor();
        if (entryDoor != null)
        {
            if (party != null) party.HideAllForArrival();
            else HideForArrival();
        }

        if (UIManager.Instance != null)
            yield return StartCoroutine(UIManager.Instance.FadeRoutine(1f, 0f));

        // Awaited: the level is not the player's again until they are out of the doorway and
        // standing at full size. A level with no entry door keeps the old behaviour — the body
        // is simply back on its start cell when the fade lifts. (In co-op the door delivers
        // the whole team.)
        if (entryDoor != null)
            yield return ArriveThroughDoorRoutine(entryDoor);
        else
            DeviceInputProvider.Instance?.SetEnabled(true);

        party?.EndTeamReset();
    }

    // The level's entry door, found once and kept. Scene-scoped and inactive-inclusive, like
    // every other lookup of a scene object here — see SceneObjects for why Unity's own search
    // cannot be used. Resolved lazily rather than in Start, because Start returns early in the
    // normal case where the door has already started the level's first arrival.
    private LevelEntryDoor ResolveEntryDoor()
    {
        if (!m_EntryDoorResolved)
        {
            m_EntryDoorResolved = true;
            m_EntryDoor = SceneObjects.FindInActiveScene<LevelEntryDoor>();
        }

        return m_EntryDoor;
    }

    /// <summary>Called by LaserShooter when the player touches any active laser segment.</summary>
    public void OnLaserHit()
    {
        if (!m_IsHazardable) return;

        // Co-op: a laser-proof robot (ECHO) walks through beams.
        if (Ability != null && Ability.IgnoresLasers)
        {
            Ability.NotifyInEffect();
            return;
        }

        AbortExecution();
        StartCoroutine(DeathRoutine());
    }
}

