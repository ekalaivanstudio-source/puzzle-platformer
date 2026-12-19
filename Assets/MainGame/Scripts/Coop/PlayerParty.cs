using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Co-op coordinator: two (or more) player characters sharing one level.
///
/// A LEVEL IS CO-OP SIMPLY BY HOLDING MORE THAN ONE <see cref="PlayerController"/>. Nothing
/// else has to be set up — this component is created on demand the first time anything asks
/// for <see cref="Coop"/> in such a level, and never in a level with a single character, which
/// therefore plays exactly as it always has. Drop a PlayerParty into the scene yourself only to
/// change its settings (exit rule, marker colours, ...).
///
/// HOW A CO-OP TURN WORKS
///   • Every character has its own command queue in <see cref="SequenceManager"/>. The switch
///     key (Left Shift / gamepad LB) or the on-screen switch button selects which character the
///     input is being typed for; <see cref="PlayerController.Instance"/>, the camera, the queue
///     UI and the marker above the head all follow the selection.
///   • Submit runs EVERY character's queue at the same time, beat for beat — that is what lets
///     one robot hold a pressure plate down while the other walks over the spikes it lowers.
///     A character whose queue ran out waits where it stands for the rest of the team.
///   • When every character has finished, the team is reset together (back through the entry
///     door, exactly like a single player's failed turn).
///   • A death anywhere resets the whole team.
///   • The level is won when the whole team is through the open exit door (or, with
///     <see cref="ExitRule.AnyCharacter"/>, when the first one is).
///
/// Order: characters are sorted by <see cref="PlayerController.PartySlot"/>, then by their
/// order in the hierarchy. The first one is Player 1 and is selected when the level starts.
/// </summary>
[DisallowMultipleComponent]
public class PlayerParty : MonoBehaviour
{
    public enum ExitRule
    {
        [Tooltip("The level is won when every character is through the exit door.")]
        AllCharacters,
        [Tooltip("The level is won the moment any one character goes through the exit door.")]
        AnyCharacter,
    }

    [Tooltip("When the level counts as won.")]
    [SerializeField] private ExitRule m_ExitRule = ExitRule.AllCharacters;

    [Tooltip("Colour of each character's selection marker, by party order (P1, P2, ...).")]
    [SerializeField] private Color[] m_SlotColors =
    {
        new Color(1.00f, 0.85f, 0.25f),  // P1 — Byte's own yellow
        new Color(0.45f, 1.00f, 0.50f),  // P2 — green (tint Player 2's sprite to match)
        new Color(0.30f, 0.90f, 1.00f),
        new Color(1.00f, 0.40f, 0.80f),
    };

    [Tooltip("Seconds between one character and the next spinning in on an arrival.")]
    [SerializeField, Min(0f)] private float m_ArrivalStagger = 0.35f;

    [Tooltip("Show a bobbing arrow over the selected character while sequences are entered.")]
    [SerializeField] private bool m_ShowMarker = true;

    /// <summary>Raised when the selected character changes. Carries the new selection.</summary>
    public static event System.Action<PlayerController> ActiveCharacterChanged;

    // ─── Discovery ───────────────────────────────────────────────────────────────

    private static PlayerParty s_Instance;
    private static Scene s_CheckedScene;
    private static bool s_HasCheckedScene;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        s_Instance = null;
        s_HasCheckedScene = false;
        ActiveCharacterChanged = null;
        ReadyChanged = null;
    }

    /// <summary>
    /// The party of the active scene when it is a co-op level (more than one player
    /// character), otherwise null. Cheap: the scene is searched once per scene load.
    /// </summary>
    public static PlayerParty Coop
    {
        get
        {
            Scene scene = SceneManager.GetActiveScene();

            if (s_Instance != null && s_Instance.m_Initialised && s_Instance.gameObject.scene == scene)
                return s_Instance.m_Members.Count > 1 ? s_Instance : null;

            if (s_HasCheckedScene && s_CheckedScene == scene) return null;   // known single-character
            s_CheckedScene = scene;
            s_HasCheckedScene = true;

            List<PlayerController> players = SceneObjects.FindAllInActiveScene<PlayerController>();
            if (players.Count < 2) return null;

            PlayerParty party = SceneObjects.FindInActiveScene<PlayerParty>();
            if (party == null)
            {
                var go = new GameObject("PlayerParty (auto)");
                SceneManager.MoveGameObjectToScene(go, scene);
                party = go.AddComponent<PlayerParty>();
            }
            party.Initialise(players);
            return party.m_Members.Count > 1 ? party : null;
        }
    }

    /// <summary>True in a level with more than one player character.</summary>
    public static bool IsCoop => Coop != null;

    /// <summary>Called by every character's Awake; re-applies the selection once it is usable.</summary>
    internal static void NotifyMemberAwake(PlayerController player)
    {
        if (s_Instance != null && s_Instance.m_Initialised && s_Instance.m_Members.Contains(player))
            s_Instance.ApplySelection(raiseEvent: false);
    }

    // ─── State ───────────────────────────────────────────────────────────────────

    private readonly List<PlayerController> m_Members = new List<PlayerController>();
    private int m_ActiveIndex;

    // Per turn: who has run out of commands, and who is inside the exit door.
    private readonly HashSet<PlayerController> m_Finished = new HashSet<PlayerController>();
    private readonly HashSet<PlayerController> m_Exited = new HashSet<PlayerController>();

    private Coroutine m_TurnEndRoutine;
    private bool m_TurnEndCommitted;      // past the point a death can still cancel the reset
    private bool m_TeamResetInProgress;   // a death owns the level until EndTeamReset
    private bool m_TeamWinInProgress;     // the outro is playing; nothing else may start

    private LevelEntryDoor m_EntryDoor;
    private bool m_EntryDoorResolved;

    private Transform m_Marker;
    private SpriteRenderer m_MarkerRenderer;

    /// <summary>The characters, in party order. Player 1 first.</summary>
    public IReadOnlyList<PlayerController> Members => m_Members;

    /// <summary>The selected character's index in <see cref="Members"/>.</summary>
    public int ActiveIndex => m_ActiveIndex;

    /// <summary>The selected character.</summary>
    public PlayerController ActiveMember =>
        m_ActiveIndex >= 0 && m_ActiveIndex < m_Members.Count ? m_Members[m_ActiveIndex] : null;

    /// <summary>Seconds between arrivals of consecutive characters.</summary>
    public float ArrivalStagger => m_ArrivalStagger;

    /// <summary>True once Player 1 has faded the level up and built it (levels without an entry door).</summary>
    public bool IntroBuilt { get; private set; }

    /// <summary>Party order of a character, or 0 for one that is not a member.</summary>
    public int IndexOf(PlayerController player) => Mathf.Max(0, m_Members.IndexOf(player));

    /// <summary>True for Player 1, who runs the level's shared intro.</summary>
    public bool IsLeader(PlayerController player) => IndexOf(player) == 0;

    /// <summary>Marker / UI colour of a party slot.</summary>
    public Color ColorOf(int index) =>
        m_SlotColors != null && m_SlotColors.Length > 0
            ? m_SlotColors[Mathf.Clamp(index, 0, m_SlotColors.Length - 1)]
            : Color.white;

    /// <summary>Called by Player 1 once the level's fade-up and build have finished.</summary>
    public void MarkIntroBuilt() => IntroBuilt = true;

    // ─── Lifecycle ───────────────────────────────────────────────────────────────

    private void Awake()
    {
        if (s_Instance != null && s_Instance != this && s_Instance.gameObject.scene == gameObject.scene)
        {
            Destroy(this);
            return;
        }
        s_Instance = this;
    }

    private void OnDestroy()
    {
        if (s_Instance == this) s_Instance = null;
    }

    private bool m_Initialised;

    private void Initialise(List<PlayerController> players)
    {
        s_Instance = this;
        m_Initialised = true;

        m_Members.Clear();
        m_Members.AddRange(players);
        // Stable sort: authored slot first, then hierarchy order as found.
        var order = new Dictionary<PlayerController, int>();
        for (int i = 0; i < players.Count; i++) order[players[i]] = i;
        m_Members.Sort((a, b) =>
        {
            int bySlot = a.PartySlot.CompareTo(b.PartySlot);
            return bySlot != 0 ? bySlot : order[a].CompareTo(order[b]);
        });

        m_ActiveIndex = 0;
        if (m_Members.Count > 1)
        {
            BuildMarker();
            ApplySelection(raiseEvent: true);
        }
    }

    private void LateUpdate()
    {
        if (m_Members.Count < 2) return;

        // One footstep loop for the whole team.
        bool walking = false;
        foreach (PlayerController m in m_Members)
            if (m != null && m.isActiveAndEnabled && m.IsFootstepping) { walking = true; break; }
        AudioManager.Instance?.SetWalking(walking);

        UpdateMarker();
    }

    // ─── Selection ───────────────────────────────────────────────────────────────

    /// <summary>
    /// True while the selection may change: the team is standing still and waiting for input.
    /// </summary>
    public bool CanSwitch
    {
        get
        {
            if (m_Members.Count < 2) return false;
            // Two people: each owns one robot, so there is nothing to switch to.
            if (CoopSession.EachPlayerOwnsARobot) return false;
            if (MainGame.UI.Unified.PauseMenuScreen.IsPaused || RestartConfirmationUI.IsOpen) return false;
            if (DeviceInputProvider.Instance != null && !DeviceInputProvider.Instance.IsEnabled) return false;
            foreach (PlayerController m in m_Members)
                if (m != null && m.IsExecuting) return false;
            return true;
        }
    }

    /// <summary>Selects the next character (wrapping). Returns false when switching is not allowed now.</summary>
    public bool SwitchToNext()
    {
        if (!CanSwitch) return false;
        return Select((m_ActiveIndex + 1) % m_Members.Count);
    }

    /// <summary>Selects a character by party order. Returns false when switching is not allowed now.</summary>
    public bool Select(int index)
    {
        if (!CanSwitch || index < 0 || index >= m_Members.Count || index == m_ActiveIndex) return false;

        m_ActiveIndex = index;
        ApplySelection(raiseEvent: true);
        AudioManager.Instance?.PlayButton();
        return true;
    }

    /// <summary>
    /// Points the shared input (keyboard HUD row, <see cref="PlayerController.Instance"/>) at
    /// the robot a player controls. Unlike <see cref="Select"/> it ignores the switching rules:
    /// online, the robot a machine types for is fixed by the session, not chosen with the
    /// switch key. Silent, and only while the team is standing still.
    /// </summary>
    public void SelectForPlayer(int index)
    {
        if (index < 0 || index >= m_Members.Count) return;
        foreach (PlayerController m in m_Members)
            if (m != null && m.IsExecuting) return;
        m_ActiveIndex = index;
        ApplySelection(raiseEvent: true);
    }

    /// <summary>Static entry point for the switch key and the on-screen button.</summary>
    public static bool TrySwitchCharacter()
    {
        PlayerParty party = Coop;
        return party != null && party.SwitchToNext();
    }

    private void ApplySelection(bool raiseEvent)
    {
        PlayerController active = ActiveMember;
        PlayerController.SetActiveCharacter(active);

        SequenceManager seq = SequenceManager.Instance;
        if (seq != null)
        {
            seq.EnsureSlots(m_Members.Count);
            seq.SetActiveSlot(m_ActiveIndex);
        }

        if (raiseEvent) ActiveCharacterChanged?.Invoke(active);
    }

    /// <summary>
    /// Where the camera should look: the selected character while sequences are entered, the
    /// middle of the team while a run plays out so both characters stay on screen.
    /// </summary>
    public Vector3 CameraFocus
    {
        get
        {
            bool running = false;
            foreach (PlayerController m in m_Members)
                if (m != null && m.IsExecuting) { running = true; break; }

            PlayerController active = ActiveMember;
            // Solo follows the robot being typed for; two players always frame both robots.
            if (!running && active != null && !CoopSession.EachPlayerOwnsARobot) return active.transform.position;

            Vector3 sum = Vector3.zero;
            int count = 0;
            foreach (PlayerController m in m_Members)
            {
                if (m == null || !m.gameObject.activeInHierarchy || m_Exited.Contains(m)) continue;
                sum += m.transform.position;
                count++;
            }
            return count > 0 ? sum / count : (active != null ? active.transform.position : transform.position);
        }
    }

    // ─── Ready / confirm (two-player modes) ───────────────────────────────────────
    //
    // GDD "Simultaneous Sequence Execution": each player enters their robot's sequence and
    // confirms it with Enter / A. The run starts the moment the last player confirms — so
    // whoever finishes last is the one whose press executes. Editing a confirmed sequence takes
    // the confirmation back. Solo mode never uses this: Enter runs everything at once.

    private readonly List<bool> m_Ready = new List<bool>();

    /// <summary>Raised when any player's ready flag changes.</summary>
    public static event System.Action ReadyChanged;

    /// <summary>True when the player controlling <paramref name="slot"/> has confirmed.</summary>
    public bool IsReady(int slot) => slot >= 0 && slot < m_Ready.Count && m_Ready[slot];

    /// <summary>True once every robot's player has confirmed.</summary>
    public bool AllReady
    {
        get
        {
            for (int i = 0; i < m_Members.Count; i++)
                if (!IsReady(i)) return false;
            return m_Members.Count > 0;
        }
    }

    /// <summary>Sets one player's confirmation. Returns true when it changed.</summary>
    public bool SetReady(int slot, bool ready)
    {
        if (slot < 0 || slot >= m_Members.Count) return false;
        while (m_Ready.Count < m_Members.Count) m_Ready.Add(false);
        if (m_Ready[slot] == ready) return false;
        m_Ready[slot] = ready;
        ReadyChanged?.Invoke();
        return true;
    }

    /// <summary>Takes every confirmation back (a run started, or the turn ended).</summary>
    public void ClearReady()
    {
        bool any = false;
        for (int i = 0; i < m_Ready.Count; i++) { any |= m_Ready[i]; m_Ready[i] = false; }
        if (any) ReadyChanged?.Invoke();
    }

    private void OnEnable() => GameManager.OnTurnReset += ClearReady;
    private void OnDisable() => GameManager.OnTurnReset -= ClearReady;

    // ─── Turn flow ───────────────────────────────────────────────────────────────

    /// <summary>True while a run, a team reset or the win outro owns the level.</summary>
    public bool IsBusy
    {
        get
        {
            if (m_TeamResetInProgress || m_TeamWinInProgress || m_TurnEndRoutine != null) return true;
            foreach (PlayerController m in m_Members)
                if (m != null && (m.IsExecuting || m.IsDead)) return true;
            return false;
        }
    }

    /// <summary>Starts every character's queue at once. Called by <see cref="GameManager.OnPlayClicked"/>.</summary>
    public void StartTeamRun()
    {
        if (m_TeamResetInProgress || m_TeamWinInProgress) return;

        SequenceManager.Instance?.EnsureSlots(m_Members.Count);
        ClearTurnState();
        ClearReady();

        foreach (PlayerController m in m_Members)
            if (m != null && m.isActiveAndEnabled) m.OnGamePlayStart();
    }

    // ─── Lockstep beats ──────────────────────────────────────────────────────────

    // The beat each character has most recently started (or is waiting to start).
    private readonly Dictionary<PlayerController, int> m_Beats = new Dictionary<PlayerController, int>();

    /// <summary>A character has reached the start of beat <paramref name="beat"/>.</summary>
    public void ReportBeat(PlayerController player, int beat) => m_Beats[player] = beat;

    /// <summary>
    /// True when <paramref name="player"/> may start beat <paramref name="beat"/>: every other
    /// character still running its queue has reached that beat too. Characters that are not
    /// executing — finished, dead, through the door, carried by a ride — never hold anyone up,
    /// so the barrier cannot deadlock.
    /// </summary>
    public bool IsBeatOpen(PlayerController player, int beat)
    {
        foreach (PlayerController m in m_Members)
        {
            if (m == null || m == player || !m.IsExecuting) continue;
            if (!m_Beats.TryGetValue(m, out int reached) || reached < beat) return false;
        }
        return true;
    }

    /// <summary>A character's queue has run out. The turn ends once every character's has.</summary>
    public void NotifyRunFinished(PlayerController player)
    {
        m_Finished.Add(player);
        TryEndTurn();
    }

    /// <summary>A character is fully inside the open exit door.</summary>
    public void NotifyExited(PlayerController player, Collider2D door)
    {
        if (m_TeamResetInProgress || m_TeamWinInProgress || m_TurnEndCommitted) return;

        m_Exited.Add(player);
        m_Finished.Add(player);

        bool won = m_ExitRule == ExitRule.AnyCharacter || m_Exited.Count >= LiveMemberCount();
        if (won)
        {
            m_TeamWinInProgress = true;
            if (m_TurnEndRoutine != null) { StopCoroutine(m_TurnEndRoutine); m_TurnEndRoutine = null; }

            // Anyone still out in the level just stops; the outro owns the screen now.
            foreach (PlayerController m in m_Members)
                if (m != null && m != player && !m_Exited.Contains(m)) m.FreezeForTeamReset();

            player.StartCoroutine(player.TeamWinRoutine(door));
            return;
        }

        TryEndTurn();
    }

    /// <summary>
    /// A character aborted the run at a checkpoint. Everyone else stops where they stand, and
    /// the turn is over without anybody being sent back to spawn.
    /// </summary>
    public void HaltOthersInPlace(PlayerController source)
    {
        foreach (PlayerController m in m_Members)
            if (m != null && m != source) m.HaltInPlace();

        if (m_TurnEndRoutine != null && !m_TurnEndCommitted)
        {
            StopCoroutine(m_TurnEndRoutine);
            m_TurnEndRoutine = null;
        }
        ClearTurnState();
    }

    private void TryEndTurn()
    {
        if (m_TurnEndRoutine != null || m_TeamResetInProgress || m_TeamWinInProgress) return;

        foreach (PlayerController m in m_Members)
        {
            if (m == null || !m.gameObject.activeInHierarchy) continue;
            if (!m_Finished.Contains(m)) return;   // someone is still running
        }

        m_TurnEndRoutine = StartCoroutine(TeamTurnEndRoutine());
    }

    // The co-op version of PlayerController.WaitForEndStuff: the same beats, for every
    // character together.
    private IEnumerator TeamTurnEndRoutine()
    {
        Time.timeScale = 1f;
        Time.fixedDeltaTime = 0.02f;

        yield return new WaitForSecondsRealtime(0.5f);

        // From here the reset can no longer be called off by a death or a checkpoint.
        m_TurnEndCommitted = true;

        LevelEntryDoor entryDoor = ResolveEntryDoor();

        var leaving = new List<Coroutine>();
        foreach (PlayerController m in m_Members)
        {
            if (m == null || !m.isActiveAndEnabled) continue;
            m.FreezeForTeamReset();
            leaving.Add(m.StartCoroutine(m.LeaveForTeamResetRoutine(entryDoor)));
        }
        foreach (Coroutine c in leaving) yield return c;

        if (EvilDoctorAnimationController.Instance != null)
            yield return EvilDoctorAnimationController.Instance.RegisterFailureRoutine();

        // Platforms and riding bricks go home and every queue is cleared before the doorway
        // hands the team back. PlayEnded gives input back, so it is taken away again for the
        // delivery and returned by the last character to arrive.
        GameManager.Instance?.PlayEnded();

        if (entryDoor != null)
        {
            DeviceInputProvider.Instance?.SetEnabled(false);
            yield return entryDoor.DeliverPlayerRoutine();
            DeviceInputProvider.Instance?.SetEnabled(true);
        }

        m_TurnEndRoutine = null;
        m_TurnEndCommitted = false;
        ClearTurnState();
    }

    // ─── Team death ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Called by a dying character. Returns true when it is the one that runs the team reset;
    /// false when another death, the turn-end reset or the win already owns the level.
    /// </summary>
    public bool ClaimTeamReset(PlayerController dying)
    {
        if (m_TeamResetInProgress || m_TurnEndCommitted || m_TeamWinInProgress) return false;

        m_TeamResetInProgress = true;

        if (m_TurnEndRoutine != null)
        {
            StopCoroutine(m_TurnEndRoutine);
            m_TurnEndRoutine = null;
        }

        foreach (PlayerController m in m_Members)
            if (m != null && m != dying && !m.IsDead) m.FreezeForTeamReset();

        return true;
    }

    /// <summary>Puts every character back on its start cell, behind the death's fade.</summary>
    public void RestoreAllAtSpawn()
    {
        foreach (PlayerController m in m_Members)
            if (m != null && m.isActiveAndEnabled) m.RestoreAtSpawn();
    }

    /// <summary>Shrinks every character away for the entry door to deliver the team.</summary>
    public void HideAllForArrival()
    {
        foreach (PlayerController m in m_Members)
            if (m != null && m.isActiveAndEnabled) m.HideForTeamArrival();
    }

    /// <summary>The death's reset has finished and the level is playable again.</summary>
    public void EndTeamReset()
    {
        m_TeamResetInProgress = false;
        ClearTurnState();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────

    private void ClearTurnState()
    {
        m_Finished.Clear();
        m_Exited.Clear();
        m_Beats.Clear();
    }

    private int LiveMemberCount()
    {
        int n = 0;
        foreach (PlayerController m in m_Members)
            if (m != null && m.gameObject.activeInHierarchy) n++;
        return n;
    }

    private LevelEntryDoor ResolveEntryDoor()
    {
        if (!m_EntryDoorResolved)
        {
            m_EntryDoorResolved = true;
            m_EntryDoor = SceneObjects.FindInActiveScene<LevelEntryDoor>();
        }
        return m_EntryDoor;
    }

    // ─── Selection marker ────────────────────────────────────────────────────────

    // A small downward arrow over the selected character's head, tinted with its slot colour.
    // Built from code so a co-op level needs no extra asset.
    private void BuildMarker()
    {
        if (!m_ShowMarker || m_Marker != null) return;

        const int size = 32;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
            name = "CoopMarker",
        };
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            // Row y = 0 is the bottom: the tip of the arrow.
            float half = (y + 1) * 0.5f;
            for (int x = 0; x < size; x++)
            {
                float dx = Mathf.Abs(x + 0.5f - size * 0.5f);
                bool inside = dx <= half;
                bool edge = inside && dx > half - 2.5f || y >= size - 3 && inside;
                pixels[y * size + x] = !inside ? new Color32(0, 0, 0, 0)
                    : edge ? new Color32(20, 20, 30, 255) : new Color32(255, 255, 255, 255);
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply();

        var go = new GameObject("Co-op Selection Marker");
        SceneManager.MoveGameObjectToScene(go, gameObject.scene);
        go.transform.SetParent(transform, false);
        m_Marker = go.transform;
        m_MarkerRenderer = go.AddComponent<SpriteRenderer>();
        m_MarkerRenderer.sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0f), size * 2.2f);
        m_MarkerRenderer.sortingOrder = 500;
    }

    private void UpdateMarker()
    {
        if (m_Marker == null) return;

        PlayerController active = ActiveMember;
        // Two-player modes label both robots with name tags instead (CoopQueueHUD).
        bool show = !CoopSession.EachPlayerOwnsARobot &&
                    active != null && active.isActiveAndEnabled && !active.IsDead &&
                    !active.IsPortalAnimating && !active.IsExecuting && !m_TeamWinInProgress &&
                    (DeviceInputProvider.Instance == null || DeviceInputProvider.Instance.IsEnabled);

        m_MarkerRenderer.enabled = show;
        if (!show) return;

        Bounds b = active.ColliderBounds;
        float bob = Mathf.Sin(Time.unscaledTime * 5f) * 0.08f;
        m_Marker.position = new Vector3(b.center.x, b.max.y + 0.25f + bob, 0f);
        m_MarkerRenderer.color = ColorOf(m_ActiveIndex);
    }
}
