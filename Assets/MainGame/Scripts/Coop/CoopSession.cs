using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>How the characters of a co-op level are controlled.</summary>
public enum CoopPlayMode
{
    /// <summary>One person controls every robot, switching with Left Shift / LB (GDD "Single Player").</summary>
    Solo = 0,

    /// <summary>Two people on one screen, each with their own keys or controller (GDD "Connection structure 1").</summary>
    LocalTwoPlayer = 1,

    /// <summary>Two machines joined by a room code (GDD "Connection structure 2").</summary>
    Online = 2,
}

/// <summary>
/// The co-op choices that outlive a single level: how the robots are controlled, and whether
/// the player has asked that question yet this session.
///
/// Nothing here is read in a single-character level. In a co-op level (<see cref="PlayerParty"/>)
/// it decides who types for which robot:
///   • Solo           — the existing switch flow: one queue is edited at a time, Enter runs all.
///   • LocalTwoPlayer — <see cref="LocalCoopInput"/> gives each player their own device and
///                      queue; each confirms with Enter / A and the run starts when both have.
///   • Online         — <see cref="CoopNetSession"/> types for the local robot and mirrors the
///                      remote one; the host starts the run once both are ready.
///
/// The mode is remembered across launches (PlayerPrefs). Online is never restored on launch —
/// a connection cannot be — so a saved Online falls back to Solo.
/// </summary>
public static class CoopSession
{
    private const string k_ModeKey = "Coop.PlayMode";

    private static bool s_Loaded;
    private static CoopPlayMode s_Mode;

    /// <summary>Raised whenever <see cref="Mode"/> changes.</summary>
    public static event System.Action<CoopPlayMode> ModeChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        s_Loaded = false;
        ModeChosenThisSession = false;
        ModeChanged = null;
    }

    /// <summary>The current control mode.</summary>
    public static CoopPlayMode Mode
    {
        get
        {
            if (!s_Loaded)
            {
                s_Loaded = true;
                s_Mode = (CoopPlayMode)PlayerPrefs.GetInt(k_ModeKey, (int)CoopPlayMode.Solo);
                if (s_Mode == CoopPlayMode.Online || !System.Enum.IsDefined(typeof(CoopPlayMode), s_Mode))
                    s_Mode = CoopPlayMode.Solo;
            }
            return s_Mode;
        }
    }

    /// <summary>True once the "who is playing?" question has been answered since launch.</summary>
    public static bool ModeChosenThisSession { get; private set; }

    /// <summary>Two people on one screen.</summary>
    public static bool IsLocalTwoPlayer => Mode == CoopPlayMode.LocalTwoPlayer;

    /// <summary>Online with a live connection.</summary>
    public static bool IsOnline => Mode == CoopPlayMode.Online && CoopNetSession.Instance != null && CoopNetSession.Instance.IsConnected;

    /// <summary>
    /// True when each player owns one robot, so the switch key / button does nothing:
    /// local two-player and online.
    /// </summary>
    public static bool EachPlayerOwnsARobot => Mode == CoopPlayMode.LocalTwoPlayer || Mode == CoopPlayMode.Online;

    /// <summary>Sets the mode. Refused (returns false) for a mode that is still locked.</summary>
    public static bool SetMode(CoopPlayMode mode, bool markChosen = true)
    {
        if (mode != CoopPlayMode.Solo && !CoopProgression.IsMultiplayerUnlocked) return false;

        bool changed = Mode != mode;
        s_Mode = mode;
        if (mode != CoopPlayMode.Online) PlayerPrefs.SetInt(k_ModeKey, (int)mode);
        if (markChosen) ModeChosenThisSession = true;
        if (changed) ModeChanged?.Invoke(mode);
        return true;
    }
}

/// <summary>
/// When a second person may join. GDD: "introduce Player 2 after the initial 10–15% of the
/// game" — until then the co-op levels are played Solo (one person switching robots), which is
/// also how the player learns what each robot does.
/// </summary>
public static class CoopProgression
{
    /// <summary>Share of the campaign that has to be cleared before two-player modes open.</summary>
    public const float UnlockFraction = 0.12f;

    /// <summary>Overrides the rule (tests, demos, a debug menu). Null = use the save.</summary>
    public static bool? ForceUnlocked;

    /// <summary>Number of playable levels: build indices 1..N (0 is the launcher, the last is home).</summary>
    public static int TotalLevels => Mathf.Max(1, SceneManager.sceneCountInBuildSettings - 2);

    /// <summary>The level whose completion unlocks two-player modes (1-based).</summary>
    public static int UnlockLevel => Mathf.Max(1, Mathf.CeilToInt(TotalLevels * UnlockFraction));

    /// <summary>True once local and online two-player may be chosen.</summary>
    public static bool IsMultiplayerUnlocked
    {
        get
        {
            if (ForceUnlocked.HasValue) return ForceUnlocked.Value;
            // GetHighestUnlocked is the next level to play, so N completed levels read as N + 1.
            int completed = ModernLevelSelection.SaveManager.GetHighestUnlocked() - 1;
            return completed >= UnlockLevel;
        }
    }
}
