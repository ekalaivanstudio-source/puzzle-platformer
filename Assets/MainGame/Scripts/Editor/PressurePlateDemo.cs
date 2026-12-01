using System;
using System.IO;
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
/// A sample level for the <see cref="PressurePlate"/>, and a one-click video of how it works.
///
/// Tools > Pressure Plate > Build Sample Scene copies LiftSample (a flat floor with the level
/// wiring in place), strips the lift, swaps one floor tile for a pressure plate with a one-block
/// wall after it, lays a row of ToggleSpikes past the wall wired to the plate, and parks a
/// (hidden) push brick in front of the spawn for the second half.
///
/// Tools > Pressure Plate > Record Demo opens that scene, enters Play Mode and records the Game
/// view to Recordings/PressurePlate_Demo.mp4 (git-ignored) while it plays two runs through the
/// real sequence path (SequenceManager + GameManager.OnPlayClicked):
///
///   1. Player — Right walks onto the plate: the spikes go DOWN. Two wait beats, then Left
///               walks off it: the plate pops up and the spikes come straight back UP.
///   2. Brick  — Right shoves the brick until the wall stops it on the plate. The plate stays
///               held, so JumpRight lands on a lowered spike and Right walks along them.
///
/// Tools > Pressure Plate > Rehearse Demo plays the same script without recording.
///
/// Entering Play Mode reloads the domain, so the "demo running" flags live in SessionState and
/// the driver re-arms from the [InitializeOnLoad] constructor. Auto-refresh is held off for the
/// take (a script save from another session would otherwise recompile mid-recording), and a
/// wall-clock cap stops the recording and leaves Play Mode however far it got.
/// </summary>
[InitializeOnLoad]
public static class PressurePlateDemo
{
    private const string k_SourceScene = "Assets/MainGame/Scenes/LiftSample.unity";
    private const string k_SampleScene = "Assets/MainGame/Scenes/PressurePlateSample.unity";
    private const string k_PlatePrefab = "Assets/MainGame/Prefabs/PressurePlate/PressurePlate.prefab";
    private const string k_SpikePrefab = "Assets/MainGame/Prefabs/ToggleSpike/ToggleSpike.prefab";
    private const string k_BrickPrefab = "Assets/MainGame/Prefabs/MoveableObjects/MovableBrick.prefab";

    // Player spawns at (-3, -3) on the ground row y = -4. One Right moves 5 cells, so a Right
    // from spawn ends ON the plate at x = 2; a JumpRight carries 8 cells on a high arc.
    // The one-block wall right after the plate is what stops a pushed brick on the plate
    // (a push otherwise slides 7 cells); the player jumps over it.
    private static readonly Vector3 k_PlatePosition = new Vector3(2f, -4f, 0f);
    private static readonly Vector3 k_WallCell = new Vector3(3f, -3f, 0f);
    private static readonly float[] k_SpikeXs = { 4f, 5f, 6f, 7f, 8f, 9f, 10f };
    private const float k_SpikeY = -3f;
    private static readonly Vector3 k_BrickPosition = new Vector3(-2f, -3f, 0f);
    private const string k_BrickName = "Demo Brick";

    private static readonly Vector3 k_CameraPosition = new Vector3(3f, -1.6f, -15f);

    private static readonly string[] k_RootsToRemove =
    {
        "Lift System", "Battery Text", "Battery Text (1)", "Door Text (2)",
    };

    private const string k_CaptionName = "Plate Caption";
    private static readonly Vector3 k_CaptionPosition = new Vector3(3f, 1.3f, 0f);
    private static readonly Vector2 k_CaptionSize = new Vector2(15f, 1.8f);

    // Interact with nothing in reach is a plain wait beat: the player stands on the plate.
    private static readonly ActionTypeEnum[] k_RunStandAndLeave =
    {
        ActionTypeEnum.Right, ActionTypeEnum.Interact, ActionTypeEnum.Interact,
        ActionTypeEnum.Interact, ActionTypeEnum.Interact, ActionTypeEnum.Left,
    };

    // Right shoves the brick onto the plate (the player stays put), JumpRight clears the brick
    // and the wall and lands on a lowered spike at x = 5, Right walks on to x = 10.
    private static readonly ActionTypeEnum[] k_RunBrick =
    {
        ActionTypeEnum.Right, ActionTypeEnum.JumpRight, ActionTypeEnum.Right,
    };

    private const string k_OutputName = "PressurePlate_Demo";

    // Pacing in GAME seconds (the recorder locks game time to its frame rate).
    private const float k_QueueSpacing = 0.35f;
    private const float k_RunTimeout = 16f;
    private const float k_ReadyTimeout = 10f;
    private const float k_EventTimeout = 10f;

    private const double k_StartupTimeout = 30.0;
    private const double k_TotalTimeout = 180.0;

    private const string k_FlagKey = "PressurePlateDemo.Running";
    private const string k_RecordKey = "PressurePlateDemo.Record";
    private const string k_RefreshHeldKey = "PressurePlateDemo.RefreshHeld";

    // One step of the script: given the game time spent in it so far, returns true when done.
    private delegate bool Step(float stepTime);

    private static Step[] s_Steps;
    private static int s_StepIndex = -1;
    private static float s_StepStartedGame;
    private static double s_StartedReal;
    private static RecorderController s_Recorder;
    private static int s_Queued;
    private static bool s_TurnEnded;
    private static PressurePlate s_Plate;
    private static GameObject s_Brick;
    private static TMPro.TMP_Text s_Caption;
    private static float s_LastTrace;

    static PressurePlateDemo()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (SessionState.GetBool(k_FlagKey, false) && EditorApplication.isPlaying)
            Begin();
    }

    // --- Sample scene -----------------------------------------------------------------

    [MenuItem("Tools/Pressure Plate/Build Sample Scene", priority = 30)]
    public static void BuildSampleScene()
    {
        var platePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_PlatePrefab);
        var spikePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SpikePrefab);
        var brickPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_BrickPrefab);
        if (platePrefab == null || spikePrefab == null || brickPrefab == null)
        {
            Debug.LogError("[PressurePlateDemo] Prefabs missing - run Tools > Pressure Plate > Build Prefab first.");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (File.Exists(k_SampleScene)) AssetDatabase.DeleteAsset(k_SampleScene);
        if (!AssetDatabase.CopyAsset(k_SourceScene, k_SampleScene))
        {
            Debug.LogError($"[PressurePlateDemo] Could not copy {k_SourceScene} to {k_SampleScene}.");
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
                tmp.text = "PRESSURE PLATE";
                PlaceCaption(tmp);
            }
        }

        Camera cam = Camera.main;
        if (cam != null) cam.transform.position = k_CameraPosition;

        // The plate takes the place of one floor tile, so the plate IS the floor there.
        Sprite floorSprite = null;
        Material floorMaterial = null;
        foreach (Tilemap tilemap in Object.FindObjectsByType<Tilemap>())
        {
            if (tilemap.gameObject.scene != scene) continue;
            tilemap.SetTile(tilemap.WorldToCell(k_PlatePosition), null);
            if (floorSprite == null)
            {
                floorSprite = tilemap.GetSprite(tilemap.WorldToCell(k_WallCell + Vector3.down));
                var tr = tilemap.GetComponent<TilemapRenderer>();
                if (tr != null) floorMaterial = tr.sharedMaterial;
            }
        }

        // The stop wall: a solid one-cell block on the Ground layer, drawn with the floor's own
        // tile. A standalone collider rather than an extra tile, so it is solid for the brick's
        // sweep without depending on the tilemap's merged collider being rebuilt.
        var wall = new GameObject("Stop Block");
        SceneManager.MoveGameObjectToScene(wall, scene);
        wall.layer = LayerMask.NameToLayer("Ground");
        wall.transform.position = k_WallCell;
        wall.AddComponent<BoxCollider2D>().size = Vector2.one;
        var wallRenderer = wall.AddComponent<SpriteRenderer>();
        wallRenderer.sprite = floorSprite;
        if (floorMaterial != null) wallRenderer.sharedMaterial = floorMaterial;

        var spikes = new ToggleSpike[k_SpikeXs.Length];
        for (int i = 0; i < k_SpikeXs.Length; i++)
        {
            var spike = (GameObject)PrefabUtility.InstantiatePrefab(spikePrefab, scene);
            spike.name = $"ToggleSpike ({i})";
            spike.transform.position = new Vector3(k_SpikeXs[i], k_SpikeY, 0f);
            spikes[i] = spike.GetComponent<ToggleSpike>();
        }

        var plate = (GameObject)PrefabUtility.InstantiatePrefab(platePrefab, scene);
        plate.transform.position = k_PlatePosition;
        var so = new SerializedObject(plate.GetComponent<PressurePlate>());
        SerializedProperty targets = so.FindProperty("m_TargetSpikes");
        targets.arraySize = spikes.Length;
        for (int i = 0; i < spikes.Length; i++)
            targets.GetArrayElementAtIndex(i).objectReferenceValue = spikes[i];
        so.ApplyModifiedPropertiesWithoutUndo();

        // Hidden until the second run, so the first Right walks straight to the pit.
        var brick = (GameObject)PrefabUtility.InstantiatePrefab(brickPrefab, scene);
        brick.name = k_BrickName;
        brick.transform.position = k_BrickPosition;
        brick.SetActive(false);

        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[PressurePlateDemo] Sample scene written to {k_SampleScene}.");
    }

    // --- Recording --------------------------------------------------------------------

    [MenuItem("Tools/Pressure Plate/Record Demo", priority = 31)]
    public static void RecordDemo() => Launch(record: true);

    [MenuItem("Tools/Pressure Plate/Rehearse Demo (no recording)", priority = 32)]
    public static void RehearseDemo() => Launch(record: false);

    private static void Launch(bool record)
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[PressurePlateDemo] Leave Play Mode first.");
            return;
        }
        if (!File.Exists(k_SampleScene)) BuildSampleScene();
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);
        SessionState.SetBool(k_FlagKey, true);
        SessionState.SetBool(k_RecordKey, record);
        if (!SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.DisallowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, true);
        }
        Debug.Log($"[PressurePlateDemo] Entering Play Mode (record={record}).");
        EditorApplication.EnterPlaymode();
    }

    private static void OnPlayModeChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredPlayMode &&
            SessionState.GetBool(k_FlagKey, false) && s_Steps == null)
            Begin();

        if (change == PlayModeStateChange.ExitingPlayMode && s_Steps != null)
            Finish("Play Mode exited");
    }

    private static void Begin()
    {
        s_StartedReal = EditorApplication.timeSinceStartup;
        s_StepIndex = -1;
        s_Steps = BuildScript();

        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        GameManager.OnTurnReset += OnTurnReset;
        Debug.Log("[PressurePlateDemo] Waiting for the level to accept input.");
    }

    // The take, top to bottom.
    private static Step[] BuildScript() => new Step[]
    {
        Caption("PRESSURE PLATE\nActive ONLY while something is standing on it"),
        Hold(2.6f),

        Caption("1) Walk onto the plate..."),
        Hold(0.6f),
        QueueAndSubmit(k_RunStandAndLeave),
        WaitFor(() => s_Plate.IsPressed),
        Caption("Plate pressed: the spikes go DOWN"),
        WaitFor(() => !s_Plate.IsPressed),
        Caption("Step off: the spikes come straight back UP!"),
        WaitTurnEnd(),
        WaitReady(),
        Hold(0.8f),

        Caption("2) Push a brick onto the plate to hold it down"),
        ShowBrick(),
        Hold(1.4f),
        QueueAndSubmit(k_RunBrick),
        WaitFor(() => s_Plate.IsPressed),
        Caption("The brick keeps it pressed: spikes stay DOWN"),
        WaitTurnEnd(),
        WaitFor(() => !s_Plate.IsPressed),
        Caption("Turn reset: brick gone, plate up, spikes back"),
        WaitReady(),
        Hold(1.4f),

        Caption("PRESSURE PLATE\nWeight on = active   |   Weight off = back to normal"),
        Hold(2.6f),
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

            s_Plate = Object.FindAnyObjectByType<PressurePlate>();
            s_Brick = FindInactive(k_BrickName);
            GameObject cap = GameObject.Find(k_CaptionName);
            s_Caption = cap != null ? cap.GetComponent<TMPro.TMP_Text>() : null;
            PlaceCaption(s_Caption);
            if (s_Plate == null || s_Brick == null) { Finish("plate or brick missing from scene"); return; }

            if (SessionState.GetBool(k_RecordKey, false)) StartRecorder();
            Enter(0);
            return;
        }

        if (s_StepIndex >= s_Steps.Length) { Finish("done"); return; }

        // Rehearsal trace: where everything is, four times a game second.
        if (!SessionState.GetBool(k_RecordKey, false) && Time.time - s_LastTrace >= 0.25f)
        {
            s_LastTrace = Time.time;
            PlayerController pc = PlayerController.Instance;
            Debug.Log($"[PressurePlateDemo][trace] t={Time.time:0.00} step={s_StepIndex} " +
                      $"player={(pc != null ? pc.transform.position.ToString() : "-")} exec={(pc != null && pc.IsExecuting)} " +
                      $"brick={(s_Brick.activeSelf ? s_Brick.transform.position.ToString() : "hidden")} plate={s_Plate.IsPressed}");
        }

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
        Debug.Log($"[PressurePlateDemo] {text.Replace('\n', ' ')}  (plate={s_Plate.IsPressed} at t={Time.time:0.00})");
        return true;
    };

    private static Step Hold(float seconds) => t => t >= seconds;

    private static Step WaitFor(Func<bool> condition) => t =>
    {
        if (condition()) return true;
        if (t <= k_EventTimeout) return false;
        Debug.LogWarning($"[PressurePlateDemo] Step {s_StepIndex} timed out waiting.");
        return true;
    };

    private static Step ShowBrick() => _ =>
    {
        s_Brick.SetActive(true);
        AudioManager.Instance?.PlayBrickPush();
        return true;
    };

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
        Debug.Log($"[PressurePlateDemo] Submitted {run.Length} actions.");
        return true;
    };

    // A finished turn and a death both end in OnTurnReset.
    private static Step WaitTurnEnd() => t =>
    {
        if (!s_TurnEnded && t <= k_RunTimeout) return false;
        Vector3 p = PlayerController.Instance != null ? PlayerController.Instance.transform.position : Vector3.zero;
        Vector3 b = s_Brick != null ? s_Brick.transform.position : Vector3.zero;
        Debug.Log($"[PressurePlateDemo] Turn over (timedOut={!s_TurnEnded}). Player at {p}, brick at {b}, plate={s_Plate.IsPressed}");
        return true;
    };

    // After a death the fade and respawn still have to play out before input is accepted again.
    private static Step WaitReady() => t => t > k_ReadyTimeout || LevelReady();

    private static bool LevelReady() =>
        SequenceManager.Instance != null && GameManager.Instance != null &&
        DeviceInputProvider.Instance != null && DeviceInputProvider.Instance.IsEnabled &&
        PlayerController.Instance != null && !PlayerController.Instance.IsExecuting;

    // --- Helpers ----------------------------------------------------------------------

    private static GameObject FindInactive(string name)
    {
        foreach (GameObject root in SceneManager.GetActiveScene().GetRootGameObjects())
            if (root.name == name) return root;
        return null;
    }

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
        movie.name = "Pressure Plate Demo";
        movie.Enabled = true;
        movie.EncoderSettings = new CoreEncoderSettings
        {
            Codec = CoreEncoderSettings.OutputCodec.MP4,
            EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.High,
        };
        movie.CaptureAlpha = false;
        movie.ImageInputSettings = new GameViewInputSettings { OutputWidth = 1920, OutputHeight = 1080 };
        movie.AudioInputSettings.PreserveAudio = true;
        movie.OutputFile = Path.Combine(folder, k_OutputName);

        var settings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
        settings.AddRecorderSettings(movie);
        settings.SetRecordModeToManual();
        settings.FrameRatePlayback = FrameRatePlayback.Constant;
        settings.FrameRate = 60f;
        settings.CapFrameRate = true;

        s_Recorder = new RecorderController(settings);
        s_Recorder.PrepareRecording();
        bool started = s_Recorder.StartRecording();
        Debug.Log($"[PressurePlateDemo] Recorder started={started} -> {movie.OutputFile}.mp4");
    }

    private static void Finish(string reason)
    {
        EditorApplication.update -= Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        SessionState.SetBool(k_FlagKey, false);
        s_Steps = null;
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

        Debug.Log($"[PressurePlateDemo] Finished ({reason}).");
        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }
}
