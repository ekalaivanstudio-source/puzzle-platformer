using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// A sample level for the timed spike switch (<see cref="SpikeToggleSwitch"/> in Timed mode),
/// and a one-click video of how it works.
///
/// Tools > Spikes > Build Timed Spike Sample Scene copies LiftSample (a flat floor with the
/// level wiring in place), strips the lift, stands a TimedSpikeSwitch on the player's spawn
/// cell and lays a row of ToggleSpikes ahead of it.
///
/// Tools > Spikes > Record Timed Spike Demo opens that scene, enters Play Mode and records
/// the Game view to Recordings/TimedSpike_Demo.mp4 (git-ignored) while it plays two runs
/// through the real sequence path (SequenceManager + GameManager.OnPlayClicked):
///
///   1. In time  — press E, spikes drop, Right Right walks straight across. The timer then
///                 runs out: the spikes blink and come back.
///   2. Too slow — press E, Right stops ON a spike cell and the player waits there. The
///                 timer runs out under them and the spike kills them.
///
/// "Press E" is the switch's own interact handler, invoked directly — same code path the
/// Player/Interact action reaches, minus the keyboard.
///
/// Entering Play Mode reloads the domain, so the "demo running" flag lives in SessionState
/// and the driver re-arms from the [InitializeOnLoad] constructor. A wall-clock cap stops
/// the recording and leaves Play Mode however far it got, so the editor is never left stuck.
/// </summary>
[InitializeOnLoad]
public static class TimedSpikeDemo
{
    private const string k_SourceScene = "Assets/MainGame/Scenes/LiftSample.unity";
    private const string k_SampleScene = "Assets/MainGame/Scenes/TimedSpikeSample.unity";
    private const string k_SwitchPrefab = "Assets/MainGame/Prefabs/ToggleSpike/TimedSpikeSwitch.prefab";
    private const string k_SpikePrefab = "Assets/MainGame/Prefabs/ToggleSpike/ToggleSpike.prefab";

    // Player spawns at (-3, -3) and one Right moves 5 cells, so Right lands on x = 2 and a
    // second Right on x = 7. Spikes on 0..2: the first Right ENDS on a spike (run 2 waits
    // there), two Rights clear them all (run 1).
    private static readonly Vector3 k_SwitchPosition = new Vector3(-3f, -3f, 0f);
    private static readonly float[] k_SpikeXs = { 0f, 1f, 2f };
    private const float k_SpikeY = -3f;
    private const float k_DisableDuration = 3f;

    private static readonly string[] k_RootsToRemove =
    {
        "Lift System", "Battery Text", "Battery Text (1)", "Door Text (2)",
    };

    private const string k_CaptionName = "Spike Caption";

    // Centred over the action (switch at x = -3, run 1 ends at x = 7), clear of the left wall.
    private static readonly Vector3 k_CaptionPosition = new Vector3(2f, -1.1f, 0f);
    private static readonly Vector2 k_CaptionSize = new Vector2(14f, 1.6f);

    private static readonly ActionTypeEnum[] k_RunInTime = { ActionTypeEnum.Right, ActionTypeEnum.Right };

    // Interact with nothing in reach is a plain wait beat: the player stands still on the spike.
    private static readonly ActionTypeEnum[] k_RunTooSlow =
    {
        ActionTypeEnum.Right, ActionTypeEnum.Interact, ActionTypeEnum.Interact,
        ActionTypeEnum.Interact, ActionTypeEnum.Interact, ActionTypeEnum.Interact,
        ActionTypeEnum.Interact,
    };

    private const string k_OutputName = "TimedSpike_Demo";

    // Pacing in GAME seconds (the recorder locks game time to its frame rate).
    private const float k_IntroHold = 2.2f;
    private const float k_QueueSpacing = 0.35f;
    private const float k_AfterPress = 0.7f;   // spikes visibly drop before the walk starts
    private const float k_AfterRearm = 1.2f;
    private const float k_BetweenRuns = 2.0f;
    private const float k_RunTimeout = 12f;
    private const float k_TailHold = 2.0f;

    private const double k_StartupTimeout = 30.0;
    private const double k_TotalTimeout = 150.0;

    private const string k_FlagKey = "TimedSpikeDemo.Running";

    // Auto-refresh is held off for the take: another session saving a script would otherwise
    // recompile mid-recording and kill it. The flag keeps Disallow/Allow paired across the
    // Play Mode domain reload.
    private const string k_RefreshHeldKey = "TimedSpikeDemo.RefreshHeld";

    private enum Step
    {
        WaitForReady, Intro,
        Run1Queue, Run1Press, Run1Running, Run1Rearm,
        Between,
        Run2Queue, Run2Press, Run2Running,
        Tail, Done,
    }

    private static Step s_Step;
    private static RecorderController s_Recorder;
    private static double s_StartedReal;
    private static float s_StepStartedGame;
    private static int s_Queued;
    private static bool s_TurnEnded;
    private static SpikeToggleSwitch s_Switch;
    private static ToggleSpike[] s_Spikes;
    private static TMPro.TMP_Text s_Caption;

    static TimedSpikeDemo()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (SessionState.GetBool(k_FlagKey, false) && EditorApplication.isPlaying)
            Begin();
    }

    // --- Sample scene -----------------------------------------------------------------

    [MenuItem("Tools/Spikes/Build Timed Spike Sample Scene", priority = 30)]
    public static void BuildSampleScene()
    {
        var switchPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SwitchPrefab);
        var spikePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SpikePrefab);
        if (switchPrefab == null || spikePrefab == null)
        {
            Debug.LogError("[TimedSpikeDemo] Prefabs missing - run Tools > Spikes > Build Timed Spike Switch first.");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (File.Exists(k_SampleScene)) AssetDatabase.DeleteAsset(k_SampleScene);
        if (!AssetDatabase.CopyAsset(k_SourceScene, k_SampleScene))
        {
            Debug.LogError($"[TimedSpikeDemo] Could not copy {k_SourceScene} to {k_SampleScene}.");
            return;
        }

        Scene scene = EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);

        foreach (GameObject root in scene.GetRootGameObjects())
            if (System.Array.IndexOf(k_RootsToRemove, root.name) >= 0)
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
                tmp.text = "TIMED SPIKE SWITCH";
                PlaceCaption(tmp);
            }
        }

        var spikes = new ToggleSpike[k_SpikeXs.Length];
        for (int i = 0; i < k_SpikeXs.Length; i++)
        {
            var spike = (GameObject)PrefabUtility.InstantiatePrefab(spikePrefab, scene);
            spike.name = $"ToggleSpike ({i})";
            spike.transform.position = new Vector3(k_SpikeXs[i], k_SpikeY, 0f);
            spikes[i] = spike.GetComponent<ToggleSpike>();
        }

        var sw = (GameObject)PrefabUtility.InstantiatePrefab(switchPrefab, scene);
        sw.transform.position = k_SwitchPosition;
        var so = new SerializedObject(sw.GetComponent<SpikeToggleSwitch>());
        so.FindProperty("m_DisableDuration").floatValue = k_DisableDuration;
        SerializedProperty targets = so.FindProperty("m_TargetSpikes");
        targets.arraySize = spikes.Length;
        for (int i = 0; i < spikes.Length; i++)
            targets.GetArrayElementAtIndex(i).objectReferenceValue = spikes[i];
        so.ApplyModifiedPropertiesWithoutUndo();

        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[TimedSpikeDemo] Sample scene written to {k_SampleScene}.");
    }

    // --- Recording --------------------------------------------------------------------

    [MenuItem("Tools/Spikes/Record Timed Spike Demo", priority = 31)]
    public static void RecordDemo()
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[TimedSpikeDemo] Leave Play Mode first.");
            return;
        }
        if (!File.Exists(k_SampleScene)) BuildSampleScene();
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);
        SessionState.SetBool(k_FlagKey, true);
        if (!SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.DisallowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, true);
        }
        Debug.Log("[TimedSpikeDemo] Entering Play Mode to record.");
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
        s_Step = Step.WaitForReady;
        s_StartedReal = EditorApplication.timeSinceStartup;
        s_Queued = 0;
        s_TurnEnded = false;

        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        GameManager.OnTurnReset += OnTurnReset;
        Debug.Log("[TimedSpikeDemo] Waiting for the level to accept input.");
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
                if (elapsed > k_StartupTimeout) { Finish("level never became ready for input"); return; }
                if (SequenceManager.Instance == null || GameManager.Instance == null ||
                    DeviceInputProvider.Instance == null || !DeviceInputProvider.Instance.IsEnabled ||
                    PlayerController.Instance == null)
                    return;

                s_Switch = Object.FindAnyObjectByType<SpikeToggleSwitch>();
                s_Spikes = Object.FindObjectsByType<ToggleSpike>();
                GameObject cap = GameObject.Find(k_CaptionName);
                s_Caption = cap != null ? cap.GetComponent<TMPro.TMP_Text>() : null;
                PlaceCaption(s_Caption);
                if (s_Switch == null) { Finish("no SpikeToggleSwitch in scene"); return; }

                StartRecorder();
                Caption("TIMED SPIKE SWITCH\nPress E: spikes turn OFF for 3 seconds");
                Advance(Step.Intro);
                break;

            case Step.Intro:
                if (stepTime >= k_IntroHold)
                {
                    Caption("1) Press E, then cross before the timer runs out");
                    s_Queued = 0;
                    Advance(Step.Run1Queue);
                }
                break;

            case Step.Run1Queue:
                if (QueueNext(k_RunInTime, stepTime)) Advance(Step.Run1Press);
                break;

            case Step.Run1Press:
                if (stepTime < k_QueueSpacing) return;
                PressSwitch();
                Advance(Step.Run1Running);
                break;

            case Step.Run1Running:
                if (stepTime < k_AfterPress) return;
                if (!s_Submitted) { Submit(k_RunInTime.Length); return; }
                if (s_TurnEnded || stepTime > k_RunTimeout)
                {
                    Caption("Timer ends: spikes blink, then switch back ON");
                    Advance(Step.Run1Rearm);
                }
                break;

            case Step.Run1Rearm:
                if (!AllSpikesOn()) { s_StepStartedGame = Time.time; return; }
                if (stepTime >= k_AfterRearm)
                {
                    Caption("2) Too slow: the spike comes back under you");
                    Advance(Step.Between);
                }
                break;

            case Step.Between:
                if (stepTime >= k_BetweenRuns)
                {
                    s_Queued = 0;
                    Advance(Step.Run2Queue);
                }
                break;

            case Step.Run2Queue:
                if (QueueNext(k_RunTooSlow, stepTime)) Advance(Step.Run2Press);
                break;

            case Step.Run2Press:
                if (stepTime < k_QueueSpacing) return;
                PressSwitch();
                Advance(Step.Run2Running);
                break;

            case Step.Run2Running:
                if (stepTime < k_AfterPress) return;
                if (!s_Submitted) { Submit(k_RunTooSlow.Length); return; }
                if (s_TurnEnded || stepTime > k_RunTimeout)
                {
                    Caption("TIMED SPIKE SWITCH\nDisable time is set per switch");
                    Advance(Step.Tail);
                }
                break;

            case Step.Tail:
                if (stepTime >= k_TailHold) Finish("done");
                break;
        }
    }

    private static bool s_Submitted;

    // Queues one action per spacing interval; true once the whole run is queued.
    private static bool QueueNext(ActionTypeEnum[] run, float stepTime)
    {
        if (s_Queued == 0)
        {
            SequenceManager.Instance.SetCorrectSequence(null);
            SequenceManager.Instance.SetMaxLength(Mathf.Max(SequenceManager.Instance.MaxLength, run.Length));
        }
        else if (stepTime < k_QueueSpacing) return false;

        SequenceManager.Instance.AddAction(run[s_Queued]);
        AudioManager.Instance?.PlayQueue();
        s_Queued++;
        s_StepStartedGame = Time.time;
        return s_Queued >= run.Length;
    }

    private static void Submit(int length)
    {
        s_TurnEnded = false;
        s_Submitted = true;
        GameManager.Instance.OnPlayClicked();
        AudioManager.Instance?.PlaySubmit();
        Debug.Log($"[TimedSpikeDemo] Submitted {length} actions.");
    }

    // The switch's E handler. It still checks that the player is in range and input is live.
    private static void PressSwitch()
    {
        s_Submitted = false;
        MethodInfo onInteract = typeof(SpikeToggleSwitch).GetMethod(
            "OnInteract", BindingFlags.Instance | BindingFlags.NonPublic);
        if (onInteract == null) { Debug.LogError("[TimedSpikeDemo] SpikeToggleSwitch.OnInteract not found."); return; }

        object ctx = System.Activator.CreateInstance(onInteract.GetParameters()[0].ParameterType);
        onInteract.Invoke(s_Switch, new[] { ctx });
        Debug.Log($"[TimedSpikeDemo] Pressed E. Spikes on: {AllSpikesOn()}");
    }

    private static bool AllSpikesOn()
    {
        if (s_Spikes == null) return true;
        foreach (ToggleSpike s in s_Spikes)
            if (s != null && !s.IsOn) return false;
        return true;
    }

    private static void PlaceCaption(TMPro.TMP_Text tmp)
    {
        if (tmp == null) return;
        tmp.alignment = TMPro.TextAlignmentOptions.Center;
        tmp.rectTransform.pivot = new Vector2(0.5f, 0.5f);
        tmp.rectTransform.sizeDelta = k_CaptionSize;
        tmp.transform.position = k_CaptionPosition;
    }

    private static void Caption(string text)
    {
        if (s_Caption != null) s_Caption.text = text;
        Debug.Log($"[TimedSpikeDemo] {text.Replace('\n', ' ')}");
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
        movie.name = "Timed Spike Demo";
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
        settings.FrameRate = 60f; // 60 fps so a 0.5x slow-motion cut stays smooth
        settings.CapFrameRate = true;

        s_Recorder = new RecorderController(settings);
        s_Recorder.PrepareRecording();
        bool started = s_Recorder.StartRecording();
        Debug.Log($"[TimedSpikeDemo] Recorder started={started} -> {movie.OutputFile}.mp4");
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

        if (SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.AllowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, false);
        }

        Debug.Log($"[TimedSpikeDemo] Finished ({reason}).");
        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }
}
