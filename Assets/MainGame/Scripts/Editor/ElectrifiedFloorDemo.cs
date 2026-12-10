using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

/// <summary>
/// A sample level for the <see cref="ElectrifiedFloor"/> + <see cref="ElectricFloorSwitch"/>,
/// and a one-click video of how they work.
///
/// Tools > Electrified Floor > Build Sample Scene copies LiftSample (a flat floor with the level
/// wiring in place), strips the lift, cuts three ground tiles out of the walking row and drops a
/// live 3-cell ElectrifiedFloor into the gap, with a PowerSwitch on the player's spawn cell.
///
/// Tools > Electrified Floor > Record Demo opens that scene, enters Play Mode and records the
/// Game view to Recordings/ElectrifiedFloor_Demo.mp4 (git-ignored) while it plays the whole
/// ON → OFF → ON cycle through the real sequence path (SequenceManager + OnPlayClicked):
///
///   1. Floor LIVE  — Right walks onto it and the player is electrocuted.
///   2. Press E     — the switch cuts the power; the floor goes dark.
///      Right Right Left Left walks across the dead floor and back to the switch, safely.
///   3. Press E     — the SAME switch powers it back on; Right is deadly again.
///
/// Tools > Electrified Floor > Record Mid-Run Demo records Recordings/ElectrifiedFloor_MidRun_Demo.mp4:
/// E pressed WHILE the player is walking. For this take only, the switch is moved at runtime onto
/// the walking path (x = -1, between spawn and the floor):
///
///   1. Queue Right Right and Play — unchecked, the first Right ends on the LIVE floor.
///   2. As the player reaches the switch, press E: the run stops dead on the switch's cell, the
///      floor goes dark and the rest of the queue is dropped.
///   3. A fresh Right continues from the switch, straight across the dead floor.
///
/// "Press E" is the switch's own interact handler, invoked directly — the same code path the
/// Player/Interact action reaches, minus the keyboard.
///
/// Entering Play Mode reloads the domain, so the "demo running" flag lives in SessionState and
/// the driver re-arms from the [InitializeOnLoad] constructor. Auto-refresh is held off for the
/// take (a script save from another session would otherwise recompile mid-recording), and a
/// wall-clock cap stops the recording and leaves Play Mode however far it got, so the editor is
/// never left stuck.
/// </summary>
[InitializeOnLoad]
public static class ElectrifiedFloorDemo
{
    private const string k_SourceScene = "Assets/MainGame/Scenes/LiftSample.unity";
    private const string k_SampleScene = "Assets/MainGame/Scenes/ElectrifiedFloorSample.unity";
    private const string k_FloorPrefab = "Assets/MainGame/Prefabs/ElectrifiedFloor/ElectrifiedFloor.prefab";
    private const string k_SwitchPrefab = "Assets/MainGame/Prefabs/ElectrifiedFloor/PowerSwitch.prefab";

    // Player spawns at (-3, -3) standing on the ground row y = -4, and one Right moves 5 cells.
    // The floor takes cells 0..2 of the ground row, so a Right from spawn ends on it, and two
    // Rights carry the player right across it.
    private static readonly Vector3 k_SwitchPosition = new Vector3(-3f, -3f, 0f);
    private static readonly Vector3 k_FloorPosition = new Vector3(0f, -4f, 0f);
    private const int k_FloorLength = 3;

    private static readonly string[] k_RootsToRemove =
    {
        "Lift System", "Battery Text", "Battery Text (1)", "Door Text (2)",
    };

    private const string k_CaptionName = "Floor Caption";
    private static readonly Vector3 k_CaptionPosition = new Vector3(2f, -1.1f, 0f);
    private static readonly Vector2 k_CaptionSize = new Vector2(14f, 1.6f);

    private static readonly ActionTypeEnum[] k_RunOnto = { ActionTypeEnum.Right };
    private static readonly ActionTypeEnum[] k_RunAcrossAndBack =
    {
        ActionTypeEnum.Right, ActionTypeEnum.Right, ActionTypeEnum.Left, ActionTypeEnum.Left,
    };

    private const string k_OutputName = "ElectrifiedFloor_Demo";
    private const string k_MidRunOutputName = "ElectrifiedFloor_MidRun_Demo";

    // Mid-run take: the switch sits on the walking path, one cell short of the floor's edge, so
    // the Right from spawn (-3 -> 2) passes straight over it on its way onto the floor.
    private static readonly Vector3 k_MidRunSwitchPosition = new Vector3(-1f, -3f, 0f);
    private static readonly ActionTypeEnum[] k_RunPastSwitch = { ActionTypeEnum.Right, ActionTypeEnum.Right };
    private static readonly ActionTypeEnum[] k_ContinueFromSwitch = { ActionTypeEnum.Right };

    // Pacing in GAME seconds (the recorder locks game time to its frame rate).
    private const float k_QueueSpacing = 0.35f;
    private const float k_RunTimeout = 14f;
    private const float k_ReadyTimeout = 10f;

    private const double k_StartupTimeout = 30.0;
    private const double k_TotalTimeout = 150.0;

    private const string k_FlagKey = "ElectrifiedFloorDemo.Running";
    private const string k_RefreshHeldKey = "ElectrifiedFloorDemo.RefreshHeld";
    private const string k_MidRunKey = "ElectrifiedFloorDemo.MidRun";

    // One step of the script: given the game time spent in it so far, returns true when done.
    private delegate bool Step(float stepTime);

    private static Step[] s_Steps;
    private static int s_StepIndex = -1;
    private static float s_StepStartedGame;
    private static double s_StartedReal;
    private static RecorderController s_Recorder;
    private static int s_Queued;
    private static bool s_TurnEnded;
    private static ElectricFloorSwitch s_Switch;
    private static ElectrifiedFloor s_Floor;
    private static TMPro.TMP_Text s_Caption;

    static ElectrifiedFloorDemo()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (SessionState.GetBool(k_FlagKey, false) && EditorApplication.isPlaying)
            Begin();
    }

    // --- Sample scene -----------------------------------------------------------------

    [MenuItem("Tools/Electrified Floor/Build Sample Scene", priority = 30)]
    public static void BuildSampleScene()
    {
        var floorPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_FloorPrefab);
        var switchPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SwitchPrefab);
        if (floorPrefab == null || switchPrefab == null)
        {
            Debug.LogError("[ElectrifiedFloorDemo] Prefabs missing - run Tools > Electrified Floor > Build Prefabs first.");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (File.Exists(k_SampleScene)) AssetDatabase.DeleteAsset(k_SampleScene);
        if (!AssetDatabase.CopyAsset(k_SourceScene, k_SampleScene))
        {
            Debug.LogError($"[ElectrifiedFloorDemo] Could not copy {k_SourceScene} to {k_SampleScene}.");
            return;
        }

        Scene scene = EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);

        foreach (GameObject root in scene.GetRootGameObjects())
            if (Array.IndexOf(k_RootsToRemove, root.name) >= 0)
                Object.DestroyImmediate(root);

        // The key sits on the walking row and would be collected mid-demo.
        GameObject keySystem = GameObject.Find("Door&KeySystem");
        Transform key = keySystem != null ? keySystem.transform.Find("Key") : null;
        if (key != null) key.gameObject.SetActive(false);

        GameObject label = GameObject.Find("Text (TMP)");
        if (label != null)
        {
            label.name = k_CaptionName;
            var tmp = label.GetComponent<TMPro.TMP_Text>();
            if (tmp != null)
            {
                tmp.text = "ELECTRIFIED FLOOR";
                PlaceCaption(tmp);
            }
        }

        // Cut the floor's cells out of the ground so the floor IS the ground there, rather than
        // being drawn over a tile that would still be standing underneath it.
        foreach (Tilemap tilemap in Object.FindObjectsByType<Tilemap>())
        {
            if (tilemap.gameObject.scene != scene) continue;
            for (int i = 0; i < k_FloorLength; i++)
                tilemap.SetTile(tilemap.WorldToCell(k_FloorPosition + new Vector3(i, 0f, 0f)), null);
        }

        var floorGo = (GameObject)PrefabUtility.InstantiatePrefab(floorPrefab, scene);
        floorGo.transform.position = k_FloorPosition;
        var floor = floorGo.GetComponent<ElectrifiedFloor>();
        var floorSo = new SerializedObject(floor);
        floorSo.FindProperty("m_LengthInCells").intValue = k_FloorLength;
        floorSo.FindProperty("m_StartsOn").boolValue = true;
        floorSo.ApplyModifiedPropertiesWithoutUndo();
        floor.ApplyLayout();

        var switchGo = (GameObject)PrefabUtility.InstantiatePrefab(switchPrefab, scene);
        switchGo.transform.position = k_SwitchPosition;
        var switchSo = new SerializedObject(switchGo.GetComponent<ElectricFloorSwitch>());
        SerializedProperty targets = switchSo.FindProperty("m_TargetFloors");
        targets.arraySize = 1;
        targets.GetArrayElementAtIndex(0).objectReferenceValue = floor;
        switchSo.ApplyModifiedPropertiesWithoutUndo();

        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[ElectrifiedFloorDemo] Sample scene written to {k_SampleScene}.");
    }

    // --- Recording --------------------------------------------------------------------

    [MenuItem("Tools/Electrified Floor/Record Demo", priority = 31)]
    public static void RecordDemo() => StartTake(midRun: false);

    [MenuItem("Tools/Electrified Floor/Record Mid-Run Demo", priority = 32)]
    public static void RecordMidRunDemo() => StartTake(midRun: true);

    private static void StartTake(bool midRun)
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[ElectrifiedFloorDemo] Leave Play Mode first.");
            return;
        }
        if (!File.Exists(k_SampleScene)) BuildSampleScene();
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);
        SessionState.SetBool(k_FlagKey, true);
        SessionState.SetBool(k_MidRunKey, midRun);
        if (!SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.DisallowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, true);
        }
        Debug.Log("[ElectrifiedFloorDemo] Entering Play Mode to record.");
        EditorApplication.EnterPlaymode();
    }

    private static void OnPlayModeChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredPlayMode &&
            SessionState.GetBool(k_FlagKey, false) && s_Recorder == null)
            Begin();

        if (change == PlayModeStateChange.ExitingPlayMode && s_Recorder != null)
            Finish("Play Mode exited");
    }

    private static void Begin()
    {
        s_StartedReal = EditorApplication.timeSinceStartup;
        s_StepIndex = -1;
        s_Steps = SessionState.GetBool(k_MidRunKey, false) ? BuildMidRunScript() : BuildScript();

        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        GameManager.OnTurnReset += OnTurnReset;
        Debug.Log("[ElectrifiedFloorDemo] Waiting for the level to accept input.");
    }

    // The take, top to bottom.
    private static Step[] BuildScript() => new Step[]
    {
        Caption("ELECTRIFIED FLOOR\nOne switch turns it ON and OFF"),
        Hold(2.4f),

        Caption("1) Floor is LIVE: stepping on it is deadly"),
        Hold(1.0f),
        QueueAndSubmit(k_RunOnto),
        WaitTurnEnd(),
        WaitReady(),
        Hold(0.6f),

        Caption("2) Press E: the switch cuts the power"),
        Hold(0.8f),
        Press(),
        Hold(1.4f),
        Caption("Floor OFF: safe to walk across and back"),
        Hold(0.6f),
        QueueAndSubmit(k_RunAcrossAndBack),
        WaitTurnEnd(),
        WaitReady(),
        Hold(0.6f),

        Caption("3) Press E again: the SAME switch turns it back ON"),
        Hold(0.8f),
        Press(),
        Hold(1.6f),
        Caption("Live again: deadly"),
        QueueAndSubmit(k_RunOnto),
        WaitTurnEnd(),
        WaitReady(),

        Caption("ELECTRIFIED FLOOR\nE toggles: ON <-> OFF"),
        Hold(2.2f),
    };

    // Mid-run take, top to bottom.
    private static Step[] BuildMidRunScript() => new Step[]
    {
        Caption("PRESS E WHILE MOVING\nThe run stops on the switch"),
        Hold(2.4f),

        Caption("1) Queue Right, Right: the floor ahead is LIVE"),
        Hold(0.8f),
        QueueAndSubmit(k_RunPastSwitch),

        Caption("2) Press E as the player passes the switch"),
        PressWhenPlayerReachesSwitch(),
        Hold(1.6f),
        Caption("Stopped on the switch. Floor OFF. Queue cleared."),
        Hold(2.0f),

        Caption("3) New input carries on from the switch"),
        Hold(0.6f),
        QueueAndSubmit(k_ContinueFromSwitch),
        WaitTurnEnd(),
        WaitReady(),

        Caption("E works mid-run:\nstop on the switch, flip, re-plan"),
        Hold(2.4f),
    };

    private static void OnTurnReset() => s_TurnEnded = true;

    private static void Tick()
    {
        if (!EditorApplication.isPlaying) return;

        double elapsed = EditorApplication.timeSinceStartup - s_StartedReal;
        if (elapsed > k_TotalTimeout)
        {
            Finish($"timed out after {k_TotalTimeout:0}s at step {s_StepIndex}");
            return;
        }

        // Not started yet: wait until the level is live, then roll the camera.
        if (s_StepIndex < 0)
        {
            if (elapsed > k_StartupTimeout) { Finish("level never became ready for input"); return; }
            if (!LevelReady()) return;

            s_Switch = Object.FindAnyObjectByType<ElectricFloorSwitch>();
            s_Floor = Object.FindAnyObjectByType<ElectrifiedFloor>();
            GameObject cap = GameObject.Find(k_CaptionName);
            s_Caption = cap != null ? cap.GetComponent<TMPro.TMP_Text>() : null;
            PlaceCaption(s_Caption);
            if (s_Switch == null || s_Floor == null) { Finish("switch or floor missing from scene"); return; }
            if (SessionState.GetBool(k_MidRunKey, false))
                s_Switch.transform.position = k_MidRunSwitchPosition;

            StartRecorder();
            Enter(0);
            return;
        }

        if (s_StepIndex >= s_Steps.Length) { Finish("done"); return; }

        if (s_Steps[s_StepIndex](Time.time - s_StepStartedGame))
            Enter(s_StepIndex + 1);
    }

    private static void Enter(int index)
    {
        s_StepIndex = index;
        s_StepStartedGame = Time.time;
        s_Queued = 0;
    }

    // --- Steps ------------------------------------------------------------------------

    private static Step Caption(string text) => _ =>
    {
        if (s_Caption != null) s_Caption.text = text;
        Debug.Log($"[ElectrifiedFloorDemo] {text.Replace('\n', ' ')}");
        return true;
    };

    private static Step Hold(float seconds) => t => t >= seconds;

    // Queues one action per spacing interval, as a player tapping them in, then presses Play.
    private static Step QueueAndSubmit(ActionTypeEnum[] run) => t =>
    {
        if (s_Queued == 0)
        {
            SequenceManager.Instance.SetCorrectSequence(null);
            SequenceManager.Instance.SetMaxLength(Mathf.Max(SequenceManager.Instance.MaxLength, run.Length));
        }

        if (s_Queued < run.Length)
        {
            if (t < s_Queued * k_QueueSpacing) return false;
            SequenceManager.Instance.AddAction(run[s_Queued]);
            AudioManager.Instance?.PlayQueue();
            s_Queued++;
            return false;
        }

        if (t < run.Length * k_QueueSpacing) return false;

        s_TurnEnded = false;
        GameManager.Instance.OnPlayClicked();
        AudioManager.Instance?.PlaySubmit();
        Debug.Log($"[ElectrifiedFloorDemo] Submitted {run.Length} actions. Floor on: {s_Floor.IsOn}");
        return true;
    };

    // A finished turn and a death both end in OnTurnReset.
    private static Step WaitTurnEnd() => t =>
    {
        if (!s_TurnEnded && t <= k_RunTimeout) return false;
        Debug.Log($"[ElectrifiedFloorDemo] Turn over (timedOut={!s_TurnEnded}). Player at {BodyPosition(PlayerController.Instance)}, floor on: {s_Floor.IsOn}");
        return true;
    };

    // After a death the fade and respawn still have to play out before E is accepted again.
    private static Step WaitReady() => t => t > k_ReadyTimeout || LevelReady();

    // The switch's E handler. It still checks that the player is in range and input is live.
    private static Step Press() => _ =>
    {
        MethodInfo onInteract = typeof(ElectricFloorSwitch).GetMethod(
            "OnInteract", BindingFlags.Instance | BindingFlags.NonPublic);
        if (onInteract == null)
        {
            Debug.LogError("[ElectrifiedFloorDemo] ElectricFloorSwitch.OnInteract not found.");
            return true;
        }

        bool before = s_Floor.IsOn;
        object ctx = Activator.CreateInstance(onInteract.GetParameters()[0].ParameterType);
        onInteract.Invoke(s_Switch, new[] { ctx });
        Debug.Log($"[ElectrifiedFloorDemo] Pressed E. Floor on: {before} -> {s_Floor.IsOn}");
        return true;
    };

    // Waits for the running player to walk onto the switch's cell, then presses E. Logs whether the
    // run actually stopped there, so a broken take says so in the console instead of looking fine.
    private static Step PressWhenPlayerReachesSwitch() => t =>
    {
        PlayerController player = PlayerController.Instance;
        if (player == null) return true;

        bool arrived = player.IsExecuting &&
                       player.transform.position.x >= s_Switch.transform.position.x - 0.25f;
        if (!arrived)
        {
            if (t <= k_RunTimeout && !s_TurnEnded) return false;
            Debug.LogError("[ElectrifiedFloorDemo] Player never reached the switch mid-run.");
            return true;
        }

        Vector2 at = BodyPosition(player);
        Press()(0f);
        Vector2 after = BodyPosition(player);
        Debug.Log($"[ElectrifiedFloorDemo] Mid-run press at x={at.x:0.00}: stopped={!player.IsExecuting}, " +
                  $"player now {after}, input enabled={DeviceInputProvider.Instance?.IsEnabled}, " +
                  $"queue length={SequenceManager.Instance?.SequenceLength}, floor on={s_Floor.IsOn}");
        return true;
    };

    // Where the player really is. Teleports (ResetAtCheckpoint, the turn-end return to spawn) write
    // the Rigidbody2D, and with Physics2D.autoSyncTransforms off the Transform only catches up on
    // the next physics step — so reading transform.position from this editor-update tick reports
    // the old cell or the new one depending on which side of a step it lands.
    private static Vector2 BodyPosition(PlayerController player)
    {
        if (player == null) return Vector2.zero;
        Rigidbody2D body = player.GetComponent<Rigidbody2D>();
        return body != null ? body.position : (Vector2)player.transform.position;
    }

    private static bool LevelReady() =>
        SequenceManager.Instance != null && GameManager.Instance != null &&
        DeviceInputProvider.Instance != null && DeviceInputProvider.Instance.IsEnabled &&
        PlayerController.Instance != null && !PlayerController.Instance.IsExecuting;

    // --- Helpers ----------------------------------------------------------------------

    private static void PlaceCaption(TMPro.TMP_Text tmp)
    {
        if (tmp == null) return;
        tmp.alignment = TMPro.TextAlignmentOptions.Center;
        tmp.rectTransform.pivot = new Vector2(0.5f, 0.5f);
        tmp.rectTransform.sizeDelta = k_CaptionSize;
        tmp.transform.position = k_CaptionPosition;
    }

    private static void StartRecorder()
    {
        string folder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Recordings"));
        Directory.CreateDirectory(folder);

        var movie = ScriptableObject.CreateInstance<MovieRecorderSettings>();
        movie.name = "Electrified Floor Demo";
        movie.Enabled = true;
        movie.EncoderSettings = new CoreEncoderSettings
        {
            Codec = CoreEncoderSettings.OutputCodec.MP4,
            EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.High,
        };
        movie.CaptureAlpha = false;
        movie.ImageInputSettings = new GameViewInputSettings { OutputWidth = 1920, OutputHeight = 1080 };
        movie.AudioInputSettings.PreserveAudio = true;
        movie.OutputFile = Path.Combine(folder,
            SessionState.GetBool(k_MidRunKey, false) ? k_MidRunOutputName : k_OutputName);

        var settings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
        settings.AddRecorderSettings(movie);
        settings.SetRecordModeToManual();
        settings.FrameRatePlayback = FrameRatePlayback.Constant;
        settings.FrameRate = 60f;
        settings.CapFrameRate = true;

        s_Recorder = new RecorderController(settings);
        s_Recorder.PrepareRecording();
        bool started = s_Recorder.StartRecording();
        Debug.Log($"[ElectrifiedFloorDemo] Recorder started={started} -> {movie.OutputFile}.mp4");
    }

    private static void Finish(string reason)
    {
        EditorApplication.update -= Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        SessionState.SetBool(k_FlagKey, false);
        s_StepIndex = int.MaxValue;

        if (s_Recorder != null)
        {
            if (s_Recorder.IsRecording()) s_Recorder.StopRecording();
            s_Recorder = null;
        }

        if (SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.AllowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, false);
        }

        Debug.Log($"[ElectrifiedFloorDemo] Finished ({reason}).");
        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }
}
