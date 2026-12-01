using System.IO;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// A sample level for the <see cref="OneWayGate"/>, and a one-click video of it working.
///
/// Tools > One-Way Gate > Build Sample Scene copies LiftSample (a flat floor with all the
/// level wiring already in place), strips the lift and its signage, and stands one
/// right-passable gate in the player's path.
///
/// Tools > One-Way Gate > Record Demo opens that scene, enters Play Mode, and drives one turn
/// through the real input path — SequenceManager + GameManager.OnPlayClicked, exactly what
/// the Submit key does — while the Unity Recorder captures the Game view to
/// Recordings/OneWayGate_Demo.mp4 (git-ignored). The turn is:
///
///   Right   -3 → 2   straight through the gate: the flap swings open
///   Left     2 → 1   turned away at the gate's face: chevrons flash red, flap rattles
///   Right    1 → 6   through again, the right way
///
/// Entering Play Mode reloads the domain, so the "a demo is running" flag lives in
/// SessionState and the driver re-arms itself from the [InitializeOnLoad] constructor. A hard
/// wall-clock cap stops the recording and leaves Play Mode however far the turn got, so the
/// tool can never leave the editor stuck in Play Mode with a recorder open.
/// </summary>
[InitializeOnLoad]
public static class OneWayGateDemo
{
    private const string k_SourceScene = "Assets/MainGame/Scenes/LiftSample.unity";
    private const string k_SampleScene = "Assets/MainGame/Scenes/OneWayGateSample.unity";
    private const string k_GatePrefab = "Assets/MainGame/Prefabs/OneWayGate/OneWayGate.prefab";

    // The gate stands on the floor row the player walks along (player spawn is (-3, -3)).
    private static readonly Vector3 k_GatePosition = new Vector3(0f, -3f, 0f);
    private const int k_GateHeight = 2;

    // LiftSample furniture the gate sample has no use for.
    private static readonly string[] k_RootsToRemove =
    {
        "Lift System", "Battery Text", "Battery Text (1)", "Door Text (2)",
    };

    private static readonly ActionTypeEnum[] k_Sequence =
    {
        ActionTypeEnum.Right, ActionTypeEnum.Left, ActionTypeEnum.Right,
    };

    private const string k_OutputName = "OneWayGate_Demo";

    // Recording pacing, in GAME seconds (the recorder locks game time to its frame rate, so
    // these come out the same length in the video however slowly the editor renders).
    private const float k_LeadIn = 1.0f;      // idle shot before the first action is queued
    private const float k_QueueSpacing = 0.4f; // between queued actions, so the slots fill visibly
    private const float k_PreSubmit = 0.6f;
    private const float k_TailHold = 1.2f;    // after the turn ends, before the cut

    // Real-time backstops. Startup covers the level's door intro; the total covers everything.
    private const double k_StartupTimeout = 30.0;
    private const double k_TotalTimeout = 120.0;

    private const string k_FlagKey = "OneWayGateDemo.Running";

    private enum Step { WaitForReady, LeadIn, Queue, PreSubmit, Executing, Tail, Done }

    private static Step s_Step;
    private static RecorderController s_Recorder;
    private static double s_StartedReal;
    private static float s_StepStartedGame;
    private static int s_Queued;
    private static bool s_TurnEnded;

    static OneWayGateDemo()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;

        // Re-armed after the Play Mode domain reload.
        if (SessionState.GetBool(k_FlagKey, false) && EditorApplication.isPlaying)
            Begin();
    }

    // --- Sample scene -----------------------------------------------------------------

    [MenuItem("Tools/One-Way Gate/Build Sample Scene", priority = 20)]
    public static void BuildSampleScene()
    {
        var gatePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_GatePrefab);
        if (gatePrefab == null)
        {
            Debug.LogError("[OneWayGateDemo] Gate prefab missing - run Tools > One-Way Gate > Build Prefab first.");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (!AssetDatabase.CopyAsset(k_SourceScene, k_SampleScene))
        {
            Debug.LogError($"[OneWayGateDemo] Could not copy {k_SourceScene} to {k_SampleScene}.");
            return;
        }

        Scene scene = EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);

        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if (System.Array.IndexOf(k_RootsToRemove, root.name) >= 0)
                Object.DestroyImmediate(root);
        }

        // The key sits right where the gate goes and would be picked up on the way through.
        // Switched off rather than deleted, so the exit door's slot keeps its references.
        GameObject keySystem = GameObject.Find("Door&KeySystem");
        Transform key = keySystem != null ? keySystem.transform.Find("Key") : null;
        if (key != null) key.gameObject.SetActive(false);

        // Reuse the level's floating label as a caption over the gate.
        GameObject label = GameObject.Find("Text (TMP)");
        if (label != null)
        {
            label.name = "Gate Caption";
            label.transform.position = new Vector3(0f, 0.4f, 0f);
            var tmp = label.GetComponent<TMPro.TMP_Text>();
            if (tmp != null)
            {
                tmp.text = "ONE-WAY GATE  >>"; // the level font has no arrow glyph
                tmp.alignment = TMPro.TextAlignmentOptions.Center;
            }
        }

        var gate = (GameObject)PrefabUtility.InstantiatePrefab(gatePrefab, scene);
        gate.transform.position = k_GatePosition;
        var so = new SerializedObject(gate.GetComponent<OneWayGate>());
        // By VALUE, not enumValueIndex: Unity orders the enum's entries by value, so index 0
        // is Left (-1), not the first-declared Right.
        so.FindProperty("m_Direction").intValue = (int)OneWayGate.PassDirection.Right;
        so.FindProperty("m_HeightInCells").intValue = k_GateHeight;
        so.ApplyModifiedPropertiesWithoutUndo();
        gate.GetComponent<OneWayGate>().ApplyLayout();

        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[OneWayGateDemo] Sample scene written to {k_SampleScene}.");
    }

    // --- Recording --------------------------------------------------------------------

    [MenuItem("Tools/One-Way Gate/Record Demo", priority = 21)]
    public static void RecordDemo()
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[OneWayGateDemo] Leave Play Mode first.");
            return;
        }
        if (!File.Exists(k_SampleScene)) BuildSampleScene();
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);
        SessionState.SetBool(k_FlagKey, true);
        Debug.Log("[OneWayGateDemo] Entering Play Mode to record.");
        EditorApplication.EnterPlaymode();
    }

    private static void OnPlayModeChanged(PlayModeStateChange change)
    {
        // Covers Play Mode being entered without a domain reload (Enter Play Mode Options).
        if (change == PlayModeStateChange.EnteredPlayMode &&
            SessionState.GetBool(k_FlagKey, false) && s_Recorder == null)
            Begin();

        // Someone pressed Stop mid-recording: close the file cleanly and disarm.
        if (change == PlayModeStateChange.ExitingPlayMode && s_Recorder != null)
            Finish("Play Mode exited");
    }

    private static void Begin()
    {
        s_Step = Step.WaitForReady;
        s_StartedReal = EditorApplication.timeSinceStartup;
        s_Queued = 0;
        s_TurnEnded = false;

        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        GameManager.OnTurnReset += OnTurnReset;
        Debug.Log("[OneWayGateDemo] Waiting for the level to accept input.");
    }

    private static void OnTurnReset() => s_TurnEnded = true;

    private static void Tick()
    {
        if (!EditorApplication.isPlaying) return;

        double elapsed = EditorApplication.timeSinceStartup - s_StartedReal;
        if (elapsed > k_TotalTimeout)
        {
            Finish($"timed out after {k_TotalTimeout:0}s at step {s_Step}");
            return;
        }

        float stepTime = Time.time - s_StepStartedGame;

        switch (s_Step)
        {
            case Step.WaitForReady:
                if (elapsed > k_StartupTimeout)
                {
                    Finish("level never became ready for input");
                    return;
                }
                if (SequenceManager.Instance == null || GameManager.Instance == null ||
                    DeviceInputProvider.Instance == null || !DeviceInputProvider.Instance.IsEnabled ||
                    PlayerController.Instance == null)
                    return;

                StartRecorder();
                Advance(Step.LeadIn);
                break;

            case Step.LeadIn:
                if (stepTime >= k_LeadIn) Advance(Step.Queue);
                break;

            case Step.Queue:
                if (stepTime < k_QueueSpacing && s_Queued > 0) return;
                SequenceManager.Instance.AddAction(k_Sequence[s_Queued]);
                AudioManager.Instance?.PlayQueue();
                Debug.Log($"[OneWayGateDemo] Queued {k_Sequence[s_Queued]}.");
                s_Queued++;
                s_StepStartedGame = Time.time;
                if (s_Queued >= k_Sequence.Length) Advance(Step.PreSubmit);
                break;

            case Step.PreSubmit:
                if (stepTime < k_PreSubmit) return;

                // A level that demands a full or exact sequence would refuse three actions.
                if (!SequenceManager.Instance.CanExecute)
                {
                    SequenceManager.Instance.SetCorrectSequence(null);
                    SequenceManager.Instance.SetMaxLength(k_Sequence.Length);
                }

                s_TurnEnded = false;
                GameManager.Instance.OnPlayClicked();
                AudioManager.Instance?.PlaySubmit();
                Debug.Log("[OneWayGateDemo] Submitted.");
                Advance(Step.Executing);
                break;

            case Step.Executing:
                if (s_TurnEnded) Advance(Step.Tail);
                break;

            case Step.Tail:
                if (stepTime >= k_TailHold) Finish("done");
                break;
        }
    }

    private static void Advance(Step next)
    {
        s_Step = next;
        s_StepStartedGame = Time.time;
    }

    private static void StartRecorder()
    {
        string folder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Recordings"));
        Directory.CreateDirectory(folder);

        var movie = ScriptableObject.CreateInstance<MovieRecorderSettings>();
        movie.name = "One-Way Gate Demo";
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
        settings.FrameRate = 30f;
        settings.CapFrameRate = true;

        s_Recorder = new RecorderController(settings);
        s_Recorder.PrepareRecording();
        bool started = s_Recorder.StartRecording();
        Debug.Log($"[OneWayGateDemo] Recorder started={started} -> {movie.OutputFile}.mp4");
    }

    private static void Finish(string reason)
    {
        EditorApplication.update -= Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        SessionState.SetBool(k_FlagKey, false);
        s_Step = Step.Done;

        if (s_Recorder != null)
        {
            if (s_Recorder.IsRecording()) s_Recorder.StopRecording();
            s_Recorder = null;
        }

        Debug.Log($"[OneWayGateDemo] Finished ({reason}).");
        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }
}
