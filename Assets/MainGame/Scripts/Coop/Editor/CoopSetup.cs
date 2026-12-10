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
using UnityEngine.UI;
using Object = UnityEngine.Object;

/// <summary>
/// Editor tooling for the co-op (two-character) system — see <see cref="PlayerParty"/>.
///
/// Tools > Co-op > Add Switch Button To HUD
///     Adds the on-screen <see cref="CoopSwitchButton"/> to the gameplay HUD inside
///     Managers.prefab, so every level has it (it hides itself in single-character levels).
///
/// Tools > Co-op > Build Sample Scene
///     Copies PressurePlateSample into CoopSample: a second robot (Player 2, green) behind
///     Byte, a pressure plate that lowers a long row of spikes in front of the exit, and a
///     PlayerParty set to win when ANY robot gets out. Neither robot can cross alone — the
///     spikes rise the moment the plate is left — so one has to stay on the plate (by ending
///     its queue there) while the other crosses.
///
/// Tools > Co-op > Record Demo / Rehearse Demo
///     Plays the sample through the real input path (switching with DeviceInputProvider and the
///     on-screen button, queuing into SequenceManager, Submit through GameManager) and records
///     the Game view to Recordings/Coop_Demo.mp4 with Unity Recorder:
///       1. P2 tries alone — the spikes come back up behind it and the whole team resets.
///       2. P1 is given one command and parks on the plate; P2 is given four and walks over
///          the lowered spikes to the exit.
///
/// Entering Play Mode reloads the domain, so the "demo running" flags live in SessionState and
/// the driver re-arms from the [InitializeOnLoad] constructor. Auto-refresh is held off for the
/// take, and a wall-clock cap stops the recording and leaves Play Mode however far it got.
/// </summary>
[InitializeOnLoad]
public static class CoopSetup
{
    // ─── Assets ──────────────────────────────────────────────────────────────────

    private const string k_ManagersPrefab = "Assets/MainGame/Prefabs/Managers/Managers.prefab";
    private const string k_HudName = "PlayerInputUIHelper";
    private const string k_ButtonName = "Coop Switch Button";

    private const string k_SourceScene = "Assets/MainGame/Scenes/PressurePlateSample.unity";
    private const string k_SampleScene = "Assets/MainGame/Scenes/CoopSample.unity";
    private const string k_PlatePrefab = "Assets/MainGame/Prefabs/PressurePlate/PressurePlate.prefab";
    private const string k_SpikePrefab = "Assets/MainGame/Prefabs/ToggleSpike/ToggleSpike.prefab";

    // ─── Sample layout ───────────────────────────────────────────────────────────
    // Ground row y = -4, bodies stand on y = -3. One Right walks 5 cells in this scene.
    //   P2 start -8 · P1 start -3 · plate 2 · spikes 3..10 · exit door 12.
    // The spikes are down only while something rests on the plate.

    private static readonly Vector3 k_Player2Start = new Vector3(-8f, -3f, 0f);
    private static readonly float[] k_SpikeXs = { 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f };
    private const float k_SpikeY = -3f;
    private static readonly Color k_Player2Tint = new Color(0.55f, 1f, 0.55f, 1f);

    private static readonly string[] k_RootsToRemove = { "Stop Block", "Demo Brick" };

    private const string k_CaptionName = "Coop Caption";
    private static readonly Vector3 k_CaptionPosition = new Vector3(1f, 1.6f, 0f);
    private static readonly Vector2 k_CaptionSize = new Vector2(17f, 2f);

    // ─── Demo script ─────────────────────────────────────────────────────────────

    private const ActionTypeEnum R = ActionTypeEnum.Right;

    // Run 1 — P2 alone: onto the plate (spikes down), then off it onto the spikes (they rise).
    private static readonly ActionTypeEnum[] k_P2Alone = { R, R, R };

    // Run 2 — beat by beat (the two queues run in lockstep):
    //   1: P1 → plate (spikes DOWN); its queue is done, so it stays there    P2 → -3
    //   2: P1 holds the plate                                                P2 → plate too
    //   3: P1 holds the plate                                                P2 → 7, over the spikes
    //   4: P1 holds the plate                                                P2 → exit door
    private static readonly ActionTypeEnum[] k_P1Team = { R };
    private static readonly ActionTypeEnum[] k_P2Team = { R, R, R, R };

    private const string k_OutputName = "Coop_Demo";

    private const float k_QueueSpacing = 0.32f;
    private const float k_RunTimeout = 20f;
    private const float k_ReadyTimeout = 14f;
    private const float k_EventTimeout = 14f;
    private const double k_StartupTimeout = 40.0;
    private const double k_TotalTimeout = 240.0;

    private const string k_FlagKey = "CoopDemo.Running";
    private const string k_RecordKey = "CoopDemo.Record";
    private const string k_RefreshHeldKey = "CoopDemo.RefreshHeld";

    private delegate bool Step(float stepTime);

    private static Step[] s_Steps;
    private static int s_StepIndex = -1;
    private static float s_StepStartedGame;
    private static double s_StartedReal;
    private static RecorderController s_Recorder;
    private static int s_Queued;
    private static bool s_TurnEnded;
    private static TMPro.TMP_Text s_Caption;
    private static float s_LastTrace;

    static CoopSetup()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (SessionState.GetBool(k_FlagKey, false) && EditorApplication.isPlaying)
            Begin();
    }

    // ─── HUD button ──────────────────────────────────────────────────────────────

    [MenuItem("Tools/Co-op/Add Switch Button To HUD", priority = 10)]
    public static void AddSwitchButtonToHud()
    {
        GameObject root = PrefabUtility.LoadPrefabContents(k_ManagersPrefab);
        try
        {
            Transform hud = FindDeep(root.transform, k_HudName);
            if (hud == null)
            {
                Debug.LogError($"[CoopSetup] '{k_HudName}' canvas not found in {k_ManagersPrefab}.");
                return;
            }

            Transform existing = hud.Find(k_ButtonName);
            if (existing != null) Object.DestroyImmediate(existing.gameObject);

            // Reuse the HUD's own font so the button reads as part of it.
            TMPro.TMP_FontAsset font = null;
            foreach (TMPro.TMP_Text t in hud.GetComponentsInChildren<TMPro.TMP_Text>(true))
                if (t.font != null) { font = t.font; break; }

            Sprite rounded = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");

            var go = new GameObject(k_ButtonName, typeof(RectTransform), typeof(CanvasRenderer),
                                    typeof(Image), typeof(Button), typeof(CanvasGroup));
            go.layer = hud.gameObject.layer;
            var rt = (RectTransform)go.transform;
            rt.SetParent(hud, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 0f);
            rt.pivot = new Vector2(0f, 0f);
            rt.anchoredPosition = new Vector2(36f, 36f);
            rt.sizeDelta = new Vector2(230f, 120f);

            var bg = go.GetComponent<Image>();
            bg.sprite = rounded;
            bg.type = Image.Type.Sliced;
            bg.color = new Color(0.06f, 0.08f, 0.12f, 0.88f);

            var button = go.GetComponent<Button>();
            button.targetGraphic = bg;
            ColorBlock colors = button.colors;
            colors.highlightedColor = new Color(1f, 1f, 1f, 1f);
            colors.pressedColor = new Color(0.75f, 0.75f, 0.75f, 1f);
            button.colors = colors;

            // Coloured strip down the left edge: the selected robot's colour.
            var accentGo = new GameObject("Accent", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            accentGo.layer = go.layer;
            var art = (RectTransform)accentGo.transform;
            art.SetParent(rt, false);
            art.anchorMin = new Vector2(0f, 0f);
            art.anchorMax = new Vector2(0f, 1f);
            art.pivot = new Vector2(0f, 0.5f);
            art.anchoredPosition = new Vector2(10f, 0f);
            art.sizeDelta = new Vector2(16f, -20f);
            var accent = accentGo.GetComponent<Image>();
            accent.sprite = rounded;
            accent.type = Image.Type.Sliced;
            accent.raycastTarget = false;

            var labelGo = new GameObject("Label", typeof(RectTransform), typeof(CanvasRenderer), typeof(TMPro.TextMeshProUGUI));
            labelGo.layer = go.layer;
            var lrt = (RectTransform)labelGo.transform;
            lrt.SetParent(rt, false);
            lrt.anchorMin = Vector2.zero;
            lrt.anchorMax = Vector2.one;
            lrt.offsetMin = new Vector2(34f, 6f);
            lrt.offsetMax = new Vector2(-8f, -6f);
            var label = labelGo.GetComponent<TMPro.TextMeshProUGUI>();
            if (font != null) label.font = font;
            label.text = "P1\n<size=45%>SHIFT  SWITCH</size>";
            label.fontSize = 54f;
            label.alignment = TMPro.TextAlignmentOptions.Center;
            label.color = Color.white;
            label.raycastTarget = false;

            var switcher = go.AddComponent<CoopSwitchButton>();
            var so = new SerializedObject(switcher);
            so.FindProperty("m_Accent").objectReferenceValue = accent;
            so.FindProperty("m_Label").objectReferenceValue = label;
            so.ApplyModifiedPropertiesWithoutUndo();

            PrefabUtility.SaveAsPrefabAsset(root, k_ManagersPrefab);
            Debug.Log($"[CoopSetup] '{k_ButtonName}' added to the HUD in {k_ManagersPrefab}.");
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    private static Transform FindDeep(Transform t, string name)
    {
        if (t.name == name) return t;
        foreach (Transform c in t)
        {
            Transform hit = FindDeep(c, name);
            if (hit != null) return hit;
        }
        return null;
    }

    // ─── Sample scene ────────────────────────────────────────────────────────────

    [MenuItem("Tools/Co-op/Build Sample Scene", priority = 30)]
    public static void BuildSampleScene()
    {
        var platePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_PlatePrefab);
        var spikePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SpikePrefab);
        if (platePrefab == null || spikePrefab == null)
        {
            Debug.LogError("[CoopSetup] Pressure plate / spike prefabs missing.");
            return;
        }
        if (!File.Exists(k_SourceScene))
        {
            Debug.LogError($"[CoopSetup] {k_SourceScene} missing — run Tools > Pressure Plate > Build Sample Scene first.");
            return;
        }

        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        if (File.Exists(k_SampleScene)) AssetDatabase.DeleteAsset(k_SampleScene);
        if (!AssetDatabase.CopyAsset(k_SourceScene, k_SampleScene))
        {
            Debug.LogError($"[CoopSetup] Could not copy {k_SourceScene} to {k_SampleScene}.");
            return;
        }

        Scene scene = EditorSceneManager.OpenScene(k_SampleScene, OpenSceneMode.Single);

        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if (Array.IndexOf(k_RootsToRemove, root.name) >= 0 ||
                root.GetComponent<ToggleSpike>() != null)
                Object.DestroyImmediate(root);
        }

        GameObject caption = GameObject.Find("Plate Caption");
        if (caption != null)
        {
            caption.name = k_CaptionName;
            var tmp = caption.GetComponent<TMPro.TMP_Text>();
            if (tmp != null) { tmp.text = "CO-OP"; PlaceCaption(tmp); }
        }

        // Player 1 is the scene's own robot; Player 2 is a copy of it, tinted orange.
        PlayerController p1 = Object.FindAnyObjectByType<PlayerController>(FindObjectsInactive.Include);
        if (p1 == null) { Debug.LogError("[CoopSetup] No player in the source scene."); return; }
        p1.name = "Player 1";
        SetPartySlot(p1, 0);

        GameObject p2Go = Object.Instantiate(p1.gameObject, k_Player2Start, p1.transform.rotation);
        SceneManager.MoveGameObjectToScene(p2Go, scene);
        p2Go.name = "Player 2";
        PlayerController p2 = p2Go.GetComponent<PlayerController>();
        SetPartySlot(p2, 1);
        var p2Sprite = p2Go.GetComponent<SpriteRenderer>();
        if (p2Sprite != null) p2Sprite.color = k_Player2Tint;

        // The party, authored so its exit rule can be set: this level is won by whichever
        // robot gets out, while its team-mate keeps the plate down behind it.
        var partyGo = new GameObject("PlayerParty");
        SceneManager.MoveGameObjectToScene(partyGo, scene);
        var party = partyGo.AddComponent<PlayerParty>();
        var partySo = new SerializedObject(party);
        partySo.FindProperty("m_ExitRule").enumValueIndex = (int)PlayerParty.ExitRule.AnyCharacter;
        partySo.ApplyModifiedPropertiesWithoutUndo();

        var spikes = new ToggleSpike[k_SpikeXs.Length];
        for (int i = 0; i < k_SpikeXs.Length; i++)
        {
            var spike = (GameObject)PrefabUtility.InstantiatePrefab(spikePrefab, scene);
            spike.name = $"ToggleSpike ({i})";
            spike.transform.position = new Vector3(k_SpikeXs[i], k_SpikeY, 0f);
            spikes[i] = spike.GetComponent<ToggleSpike>();
        }

        PressurePlate plate = Object.FindAnyObjectByType<PressurePlate>();
        if (plate == null) { Debug.LogError("[CoopSetup] No pressure plate in the source scene."); return; }
        WireSpikes(plate, spikes);

        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[CoopSetup] Sample scene written to {k_SampleScene}.");
    }

    private static void SetPartySlot(PlayerController player, int slot)
    {
        var so = new SerializedObject(player);
        so.FindProperty("m_PartySlot").intValue = slot;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void WireSpikes(PressurePlate plate, ToggleSpike[] spikes)
    {
        if (plate == null) return;
        var so = new SerializedObject(plate);
        SerializedProperty targets = so.FindProperty("m_TargetSpikes");
        targets.arraySize = spikes.Length;
        for (int i = 0; i < spikes.Length; i++)
            targets.GetArrayElementAtIndex(i).objectReferenceValue = spikes[i];
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    // ─── Recording ───────────────────────────────────────────────────────────────

    [MenuItem("Tools/Co-op/Record Demo", priority = 31)]
    public static void RecordDemo() => Launch(record: true);

    [MenuItem("Tools/Co-op/Rehearse Demo (no recording)", priority = 32)]
    public static void RehearseDemo() => Launch(record: false);

    private static void Launch(bool record)
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[CoopSetup] Leave Play Mode first.");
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
        Debug.Log($"[CoopSetup] Entering Play Mode (record={record}).");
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
        Debug.Log("[CoopSetup] Waiting for the level to accept input.");
    }

    private static Step[] BuildScript() => new Step[]
    {
        Caption("CO-OP: TWO ROBOTS, ONE PLAN\nEach robot gets its own commands - Left Shift switches"),
        Hold(3.2f),

        Caption("The plate lowers the spikes -\nbut ONLY while something stands on it"),
        Hold(3.0f),

        Caption("1) Left Shift: select P2 (green)"),
        Hold(0.8f),
        PressSwitchKey(),
        Hold(1.2f),
        Caption("P2 alone: Right, Right, Right"),
        Queue(k_P2Alone),
        Submit(),
        WaitTurnEnd(),
        Caption("Alone it fails: the spikes rise as it leaves the plate.\nA death resets the whole team."),
        WaitReady(),
        Hold(1.6f),

        Caption("2) Team up. On-screen button: select P1 (yellow)"),
        Hold(0.8f),
        ClickSwitchButton(),
        Hold(1.0f),
        Caption("P1: one Right - it ends on the plate and stays there"),
        Queue(k_P1Team),
        Hold(1.0f),
        Caption("Left Shift: switch to P2 - it has its OWN queue"),
        PressSwitchKey(),
        Hold(1.0f),
        Caption("P2: Right x4 - all the way to the exit"),
        Queue(k_P2Team),
        Hold(0.6f),
        Caption("Enter: both robots run their commands TOGETHER"),
        Hold(0.8f),
        Submit(),
        WaitFor(() => PlayerAt(0, 2f)),
        Caption("P1 holds the plate down..."),
        WaitFor(() => PlayerAt(1, 7f)),
        Caption("...so P2 walks over the lowered spikes"),
        WaitFor(() => AnyExited()),
        Caption("P2 reaches the exit - level complete!"),
        Hold(1.1f),   // ends before the outro fades and loads the next scene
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

        if (s_StepIndex < 0)
        {
            if (elapsed > k_StartupTimeout) { Finish("level never became ready for input"); return; }
            if (!LevelReady()) return;
            if (PlayerParty.Coop == null) { Finish("scene is not a co-op level"); return; }

            GameObject cap = GameObject.Find(k_CaptionName);
            s_Caption = cap != null ? cap.GetComponent<TMPro.TMP_Text>() : null;
            PlaceCaption(s_Caption);

            if (SessionState.GetBool(k_RecordKey, false)) StartRecorder();
            Enter(0);
            return;
        }

        if (s_StepIndex >= s_Steps.Length) { Finish("done"); return; }

        // The win's outro loads the next scene; the take must not run on into it.
        if (SceneManager.GetActiveScene().path != k_SampleScene) { Finish("level left"); return; }

        if (Time.time - s_LastTrace >= 0.5f)
        {
            s_LastTrace = Time.time;
            PlayerParty party = PlayerParty.Coop;
            if (party != null)
            {
                string who = "";
                foreach (PlayerController m in party.Members)
                    who += $" {m.name}@{(Vector2)m.transform.position} exec={m.IsExecuting} dead={m.IsDead} win={m.IsWinning};";
                Debug.Log($"[CoopSetup][trace] t={Time.time:0.0} step={s_StepIndex} active={party.ActiveIndex}{who}");
            }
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

    // ─── Steps ───────────────────────────────────────────────────────────────────

    private static Step Caption(string text) => _ =>
    {
        if (s_Caption != null) s_Caption.text = text;
        Debug.Log($"[CoopSetup] {text.Replace('\n', ' ')}  (t={Time.time:0.00})");
        return true;
    };

    private static Step Hold(float seconds) => t => t >= seconds;

    private static Step WaitFor(Func<bool> condition) => t =>
    {
        if (condition()) return true;
        if (t <= k_EventTimeout) return false;
        Debug.LogWarning($"[CoopSetup] Step {s_StepIndex} timed out waiting.");
        return true;
    };

    // The same path Left Shift takes.
    private static Step PressSwitchKey() => _ =>
    {
        bool ok = DeviceInputProvider.Instance != null && DeviceInputProvider.Instance.RequestSwitchCharacter();
        Debug.Log($"[CoopSetup] Switch key -> switched={ok}, active={PlayerParty.Coop?.ActiveIndex}");
        return true;
    };

    // The on-screen button, clicked.
    private static Step ClickSwitchButton() => _ =>
    {
        CoopSwitchButton button = Object.FindAnyObjectByType<CoopSwitchButton>();
        if (button != null) button.GetComponent<Button>().onClick.Invoke();
        else DeviceInputProvider.Instance?.RequestSwitchCharacter();
        Debug.Log($"[CoopSetup] Switch button (found={button != null}) -> active={PlayerParty.Coop?.ActiveIndex}");
        return true;
    };

    // Queues one action per spacing interval into the SELECTED robot's queue.
    private static Step Queue(ActionTypeEnum[] run) => t =>
    {
        SequenceManager seq = SequenceManager.Instance;
        if (s_Queued == 0)
        {
            seq.SetCorrectSequence(null);
            seq.SetMaxLength(Mathf.Max(seq.MaxLength, run.Length));
        }

        if (s_Queued < run.Length)
        {
            if (t < s_Queued * k_QueueSpacing) return false;
            seq.AddAction(run[s_Queued]);
            AudioManager.Instance?.PlayQueue();
            s_Queued++;
            return false;
        }
        return t >= run.Length * k_QueueSpacing;
    };

    private static Step Submit() => _ =>
    {
        s_TurnEnded = false;
        GameManager.Instance.OnPlayClicked();
        AudioManager.Instance?.PlaySubmit();
        Debug.Log("[CoopSetup] Submitted.");
        return true;
    };

    private static Step WaitTurnEnd() => t => s_TurnEnded || t > k_RunTimeout;

    private static Step WaitReady() => t => t > k_ReadyTimeout || LevelReady();

    private static bool LevelReady()
    {
        if (SequenceManager.Instance == null || GameManager.Instance == null ||
            DeviceInputProvider.Instance == null || !DeviceInputProvider.Instance.IsEnabled)
            return false;
        foreach (PlayerController p in PlayerController.All)
            if (p.IsExecuting || p.IsDead || p.IsPortalAnimating) return false;
        return PlayerController.All.Count > 0;
    }

    private static bool PlayerAt(int index, float x)
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null || index >= party.Members.Count) return false;
        return Mathf.Abs(party.Members[index].transform.position.x - x) < 0.3f;
    }

    private static bool AnyExited()
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null) return false;
        foreach (PlayerController m in party.Members)
            if (m.IsWinning) return true;
        return false;
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────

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
        movie.name = "Co-op Demo";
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
        Debug.Log($"[CoopSetup] Recorder started={started} -> {movie.OutputFile}.mp4");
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

        Debug.Log($"[CoopSetup] Finished ({reason}).");
        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }
}
