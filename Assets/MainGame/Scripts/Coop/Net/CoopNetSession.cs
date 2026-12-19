using System.Collections.Generic;
using System.Net;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Online co-op (GDD "Connection structure 2" and "COOP Connect").
///
///   1. Player 1 creates a room            → <see cref="Host"/>; the room code is shown.
///   2. Player 2 enters the code           → <see cref="Join"/>.
///   3. Both are in the same session; each picks which robot to control (<see cref="RequestSwap"/>).
///   4. Each types their own robot's sequence and confirms with Enter / A.
///   5. When both have confirmed the host sends RUN with both queues, and both machines run them.
///
/// LOCKSTEP, NOT STATE SYNC. The game is deterministic and every turn ends with the whole
/// team back at spawn (or through the door), so the two machines never have to agree on
/// positions — only on inputs. What travels is each robot's queue, the ready flags, the start
/// of a run, restarts and the level being played. Each machine then simulates both robots
/// itself and reaches the same result; a desync can never outlive one turn.
///
/// Wire format: one line per message, fields separated by '|':
///     HELLO|protocol|buildIndex           both ways, on connect
///     SLOTS|hostSlot                      host → guest: who controls which robot
///     SWAP                                guest → host: "let me control the other robot"
///     QUEUE|slot|a,b,c                    a robot's whole queue, after every edit
///     READY|slot|0/1                      a player (un)confirmed
///     RUN|a,b,c|d,e,f                     host → guest: start, with both queues as run
///     LEVEL|buildIndex                    host → guest: the level the host is in
///     RESTART                             either side: reload the level on both
///     BYE                                 leaving
/// </summary>
public class CoopNetSession : MonoBehaviour
{
    public enum State { Idle, Hosting, Connecting, Connected, Failed }

    private const int k_Protocol = 1;
    private const float k_LevelFollowGrace = 6f;

    public static CoopNetSession Instance { get; private set; }

    /// <summary>Raised when <see cref="Current"/> or <see cref="Status"/> changes.</summary>
    public static event System.Action Changed;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        Instance = null;
        Changed = null;
    }

    private CoopNetLink m_Link;
    private bool m_HelloSent;
    private int m_PendingLevel = -1;
    private float m_PendingLevelSince;

    public State Current { get; private set; } = State.Idle;
    public string Status { get; private set; } = "";
    public string RoomCode { get; private set; } = "";
    public bool IsHost { get; private set; }

    /// <summary>The robot this machine controls (party order).</summary>
    public int LocalSlot { get; private set; }

    /// <summary>The robot the partner controls.</summary>
    public int RemoteSlot => LocalSlot == 0 ? 1 : 0;

    public bool IsConnected => Current == State.Connected && m_Link != null && m_Link.IsConnected;

    /// <summary>The session object, created on first use and kept across level loads.</summary>
    public static CoopNetSession Ensure()
    {
        if (Instance != null) return Instance;
        var go = new GameObject("Co-op Net Session");
        DontDestroyOnLoad(go);
        return go.AddComponent<CoopNetSession>();
    }

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        SceneManager.sceneLoaded += OnSceneLoaded;
        PlayerParty.ReadyChanged += OnReadyChangedLocally;
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        PlayerParty.ReadyChanged -= OnReadyChangedLocally;
        UnhookSequence();
        CloseLink();
        if (Instance == this) Instance = null;
    }

    private void OnApplicationQuit() => Leave();

    // ─── Public API ──────────────────────────────────────────────────────────────

    /// <summary>Creates a room and waits for a partner. <paramref name="port"/> 0 picks a free port.</summary>
    public void Host(int hostSlot = 0, int port = 0)
    {
        Leave();
        IsHost = true;
        LocalSlot = Mathf.Clamp(hostSlot, 0, 1);
        m_Link = new CoopNetLink();
        try
        {
            m_Link.Listen(port);
        }
        catch (System.Exception e)
        {
            Fail($"Could not open a room: {e.Message}");
            return;
        }
        m_Link.AcceptAsync();
        RoomCode = CoopRoomCode.Encode(CoopRoomCode.LocalAddress(), m_Link.ListenPort);
        SetState(State.Hosting, $"Room {RoomCode} — waiting for a partner…");
        CoopSession.SetMode(CoopPlayMode.Online);
    }

    /// <summary>Joins the room behind <paramref name="code"/>.</summary>
    public bool Join(string code)
    {
        Leave();
        if (!CoopRoomCode.TryDecode(code, out IPAddress address, out int port))
        {
            Fail("That is not a room code.");
            return false;
        }
        IsHost = false;
        RoomCode = code.ToUpperInvariant();
        m_Link = new CoopNetLink();
        m_Link.ConnectAsync(address, port);
        SetState(State.Connecting, $"Joining {RoomCode}…");
        CoopSession.SetMode(CoopPlayMode.Online);
        return true;
    }

    /// <summary>Leaves the session (the partner is told) and goes back to Solo.</summary>
    public void Leave()
    {
        if (m_Link != null && m_Link.IsConnected) m_Link.Send("BYE");
        CloseLink();
        if (Current != State.Idle)
        {
            SetState(State.Idle, "");
            if (CoopSession.Mode == CoopPlayMode.Online) CoopSession.SetMode(CoopPlayMode.Solo, markChosen: false);
        }
    }

    /// <summary>Asks to control the other robot (host: just swaps; guest: asks the host).</summary>
    public void RequestSwap()
    {
        if (!IsConnected || (PlayerParty.Coop != null && PlayerParty.Coop.IsBusy)) return;
        if (IsHost) AssignSlots(RemoteSlot);
        else m_Link.Send("SWAP");
    }

    /// <summary>Enter / A online: confirm (or take back) this player's sequence.</summary>
    public void ToggleLocalReady()
    {
        PlayerParty party = PlayerParty.Coop;
        if (!IsConnected || party == null || party.IsBusy) return;
        bool ready = !party.IsReady(LocalSlot);
        party.SetReady(LocalSlot, ready);   // OnReadyChangedLocally sends it
        AudioManager.Instance?.PlayButton();
        TryStartRun();
    }

    /// <summary>R online: both machines reload the level.</summary>
    public void RequestRestart()
    {
        if (!IsConnected) { GameManager.Instance?.RestartLevel(); return; }
        m_Link.Send("RESTART");
        GameManager.Instance?.RestartLevel();
    }

    // ─── Pump ────────────────────────────────────────────────────────────────────

    private void Update()
    {
        if (m_Link == null) return;

        if (m_Link.Error != null && Current != State.Failed && Current != State.Idle)
        {
            bool wasConnected = Current == State.Connected;
            Fail(wasConnected ? "Your partner left the session." : $"Could not connect: {m_Link.Error}");
            return;
        }

        if (!m_HelloSent && m_Link.IsConnected)
        {
            m_HelloSent = true;
            m_Link.Send($"HELLO|{k_Protocol}|{SceneManager.GetActiveScene().buildIndex}");
            SetState(State.Connected, IsHost ? "Partner joined!" : "Joined!");
            if (IsHost)
            {
                AssignSlots(LocalSlot);
                m_Link.Send($"LEVEL|{SceneManager.GetActiveScene().buildIndex}");
            }
            HookSequence();
            SendQueue(LocalSlot);
        }

        while (m_Link != null && m_Link.TryReceive(out string line))
            Handle(line);

        ApplyRemoteWhenIdle();

        // A guest that is still in another level after the host moved on follows it.
        if (!IsHost && m_PendingLevel >= 0 && Time.unscaledTime - m_PendingLevelSince > k_LevelFollowGrace)
        {
            int level = m_PendingLevel;
            m_PendingLevel = -1;
            if (SceneManager.GetActiveScene().buildIndex != level) SceneManager.LoadScene(level);
        }
    }

    private void Handle(string line)
    {
        string[] f = line.Split('|');
        switch (f[0])
        {
            case "HELLO":
                if (f.Length > 1 && int.TryParse(f[1], out int protocol) && protocol != k_Protocol)
                    Fail("Your partner is running a different version of the game.");
                break;

            case "SLOTS":
                if (!IsHost && f.Length > 1 && int.TryParse(f[1], out int hostSlot))
                    ApplySlots(hostSlot == 0 ? 1 : 0);
                break;

            case "SWAP":
                if (IsHost) AssignSlots(RemoteSlot);
                break;

            // The partner's edits wait until this machine has finished its own copy of the
            // current run: the queues are read live while a run executes.
            case "QUEUE":
                if (f.Length > 2 && int.TryParse(f[1], out int qSlot) && qSlot == RemoteSlot)
                {
                    m_PendingRemoteQueue = Decode(f[2]);
                    m_PendingRemoteReady = null;   // an edit always comes with its own READY after it
                }
                break;

            case "READY":
                if (f.Length > 2 && int.TryParse(f[1], out int rSlot) && rSlot == RemoteSlot)
                    m_PendingRemoteReady = f[2] == "1";
                break;

            case "RUN":
                if (!IsHost && f.Length > 2) StartRun(Decode(f[1]), Decode(f[2]));
                break;

            case "LEVEL":
                if (!IsHost && f.Length > 1 && int.TryParse(f[1], out int level) &&
                    SceneManager.GetActiveScene().buildIndex != level)
                {
                    m_PendingLevel = level;
                    m_PendingLevelSince = Time.unscaledTime;
                }
                break;

            case "RESTART":
                GameManager.Instance?.RestartLevel();
                break;

            case "BYE":
                Fail("Your partner left the session.");
                break;
        }
    }

    // ─── Slots (who controls which robot) ────────────────────────────────────────

    private void AssignSlots(int hostSlot)
    {
        ApplySlots(hostSlot);
        m_Link?.Send($"SLOTS|{hostSlot}");
    }

    private void ApplySlots(int localSlot)
    {
        LocalSlot = Mathf.Clamp(localSlot, 0, 1);
        PlayerParty party = PlayerParty.Coop;
        if (party != null)
        {
            party.ClearReady();
            party.SelectForPlayer(LocalSlot);
        }
        Changed?.Invoke();
    }

    // ─── Queues ──────────────────────────────────────────────────────────────────

    private SequenceManager m_HookedSequence;
    private bool m_ApplyingRemote;

    private void HookSequence()
    {
        UnhookSequence();
        m_HookedSequence = SequenceManager.Instance;
        if (m_HookedSequence != null) m_HookedSequence.OnSlotChanged += OnSlotChanged;
    }

    private void UnhookSequence()
    {
        if (m_HookedSequence != null) m_HookedSequence.OnSlotChanged -= OnSlotChanged;
        m_HookedSequence = null;
    }

    private void OnSlotChanged(int slot)
    {
        if (!IsConnected || slot != LocalSlot) return;
        SendQueue(slot);

        // An edit takes a confirmation back — but not the clear at the end of a turn.
        PlayerParty party = PlayerParty.Coop;
        if (party != null && !party.IsBusy && party.IsReady(LocalSlot)) party.SetReady(LocalSlot, false);
    }

    private void SendQueue(int slot)
    {
        IReadOnlyList<ActionTypeEnum> q = SequenceManager.Instance != null ? SequenceManager.Instance.GetSequence(slot) : null;
        m_Link?.Send($"QUEUE|{slot}|{Encode(q)}");
    }

    private void OnReadyChangedLocally()
    {
        if (!IsConnected || m_ApplyingRemote || PlayerParty.Coop == null) return;
        m_Link.Send($"READY|{LocalSlot}|{(PlayerParty.Coop.IsReady(LocalSlot) ? 1 : 0)}");
    }

    // ─── Remote edits ────────────────────────────────────────────────────────────

    private List<ActionTypeEnum> m_PendingRemoteQueue;
    private bool? m_PendingRemoteReady;

    /// <summary>True when this machine is between runs and taking input.</summary>
    private static bool LevelIsIdle(PlayerParty party) =>
        party != null && !party.IsBusy &&
        (DeviceInputProvider.Instance == null || DeviceInputProvider.Instance.IsEnabled);

    private void ApplyRemoteWhenIdle()
    {
        PlayerParty party = PlayerParty.Coop;
        if (!IsConnected || !LevelIsIdle(party)) return;

        if (m_PendingRemoteQueue != null)
        {
            SequenceManager.Instance?.SetSequence(RemoteSlot, m_PendingRemoteQueue);
            m_PendingRemoteQueue = null;
            Changed?.Invoke();
        }
        if (m_PendingRemoteReady.HasValue)
        {
            m_ApplyingRemote = true;
            party.SetReady(RemoteSlot, m_PendingRemoteReady.Value);
            m_ApplyingRemote = false;
            m_PendingRemoteReady = null;
        }
        TryStartRun();
    }

    // ─── Run ─────────────────────────────────────────────────────────────────────

    private void TryStartRun()
    {
        PlayerParty party = PlayerParty.Coop;
        SequenceManager seq = SequenceManager.Instance;
        if (!IsHost || !IsConnected || party == null || seq == null) return;
        if (!party.AllReady || !LevelIsIdle(party) || !seq.CanExecute) return;

        var q0 = new List<ActionTypeEnum>(seq.GetSequence(0) ?? new List<ActionTypeEnum>());
        var q1 = new List<ActionTypeEnum>(seq.GetSequence(1) ?? new List<ActionTypeEnum>());
        m_Link.Send($"RUN|{Encode(q0)}|{Encode(q1)}");
        StartRun(q0, q1);
    }

    private void StartRun(List<ActionTypeEnum> q0, List<ActionTypeEnum> q1)
    {
        SequenceManager seq = SequenceManager.Instance;
        if (seq == null) return;
        // The host's copy of both queues is the one that runs, on both machines.
        seq.SetSequence(0, q0);
        seq.SetSequence(1, q1);
        GameManager.Instance?.OnPlayClicked();
        AudioManager.Instance?.PlaySubmit();
    }

    // ─── Scenes ──────────────────────────────────────────────────────────────────

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (m_PendingLevel == scene.buildIndex) m_PendingLevel = -1;
        if (!IsConnected) return;

        HookSequence();
        PlayerParty party = PlayerParty.Coop;
        if (party != null) party.SelectForPlayer(LocalSlot);
        if (IsHost) m_Link.Send($"LEVEL|{scene.buildIndex}");
        SendQueue(LocalSlot);
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────

    private static string Encode(IReadOnlyList<ActionTypeEnum> q)
    {
        if (q == null || q.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < q.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append((int)q[i]);
        }
        return sb.ToString();
    }

    private static List<ActionTypeEnum> Decode(string s)
    {
        var list = new List<ActionTypeEnum>();
        if (string.IsNullOrEmpty(s)) return list;
        foreach (string part in s.Split(','))
            if (int.TryParse(part, out int v) && System.Enum.IsDefined(typeof(ActionTypeEnum), v))
                list.Add((ActionTypeEnum)v);
        return list;
    }

    private void SetState(State state, string status)
    {
        Current = state;
        Status = status;
        Changed?.Invoke();
    }

    private void Fail(string reason)
    {
        CloseLink();
        SetState(State.Failed, reason);
        if (CoopSession.Mode == CoopPlayMode.Online) CoopSession.SetMode(CoopPlayMode.Solo, markChosen: false);
        Debug.LogWarning($"[CoopNetSession] {reason}");
    }

    private void CloseLink()
    {
        UnhookSequence();
        m_Link?.Dispose();
        m_Link = null;
        m_HelloSent = false;
        m_PendingLevel = -1;
        m_PendingRemoteQueue = null;
        m_PendingRemoteReady = null;
    }
}
