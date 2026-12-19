using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Puts the co-op systems into every co-op level (any level with more than one player
/// character — see <see cref="PlayerParty"/>), so no level has to be set up by hand:
///   • <see cref="LocalCoopInput"/>  — per-player seats for local two-player
///   • <see cref="CoopQueueHUD"/>    — both robots' queues, ready state, name tags
///   • <see cref="CoopModeMenu"/>    — 1 player / 2 players / host / join
/// The mode menu opens by itself the first time a co-op level is played in a session.
/// A level with a single character gets nothing and plays exactly as before.
/// </summary>
public static class CoopBootstrap
{
    /// <summary>When false, the menu does not open by itself (recorded demos open it on cue).</summary>
    public static bool AutoOpenMenu = true;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => AutoOpenMenu = true;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
        Setup(SceneManager.GetActiveScene());
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (scene == SceneManager.GetActiveScene()) Setup(scene);
    }

    /// <summary>Adds the co-op systems to <paramref name="scene"/> if it is a co-op level. Idempotent.</summary>
    public static GameObject Setup(Scene scene)
    {
        if (!scene.IsValid() || PlayerParty.Coop == null) return null;

        foreach (GameObject root in scene.GetRootGameObjects())
            if (root.name == "Co-op Systems") return root;

        var go = new GameObject("Co-op Systems");
        SceneManager.MoveGameObjectToScene(go, scene);
        go.AddComponent<LocalCoopInput>();
        CoopQueueHUD.Ensure(go.transform);
        CoopModeMenu menu = CoopModeMenu.Ensure(go.transform);

        // Online: the session lives across levels; this level is played by the same pair.
        CoopNetSession net = CoopNetSession.Instance;
        if (net != null && net.IsConnected)
            PlayerParty.Coop.SelectForPlayer(net.LocalSlot);
        else if (AutoOpenMenu && !CoopSession.ModeChosenThisSession)
            menu.Open();

        return go;
    }
}
