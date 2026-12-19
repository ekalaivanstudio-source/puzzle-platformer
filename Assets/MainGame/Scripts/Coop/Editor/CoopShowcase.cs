using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
/// Builds one demo level per co-op system and records each one playing through the real game
/// code, to Recordings/Coop_*.mp4 (Unity Recorder, 1920×1080, 60 fps).
///
///   Tools > Co-op > Showcase > Build Demo Scenes        writes Scenes/CoopDemos/*.unity
///   Tools > Co-op > Showcase > Record All               every take, one after another
///   Tools > Co-op > Showcase > Record / Rehearse ...    one take (rehearse = no video)
///
/// Takes
///   LocalTwoPlayer  mode menu (locked → unlocked), two seats typing at once, the READY
///                   handshake (the last to confirm starts the run), a failed run resetting
///                   the team, and a winning run.
///   Pixel           PIXEL walks onto spikes unharmed and is the stepping stone Byte lands on.
///   Echo            a pressure plate under a laser: Byte cannot hold it, ECHO can — the
///                   beam stops on ECHO, the plate lowers the spikes and Byte walks out.
///   Nova            a ledge too high for a jump; Byte takes off from NOVA's head and the
///                   launch carries it up to the exit.
///   Collision       robots block each other, bump head-on, stand on and jump over each other.
///   Online          host a room (code), a partner joins through that code, the partner's
///                   queue arrives over the network, both confirm, the host starts the run.
///                   The partner is a scripted client on this PC connecting over TCP to the
///                   room code's address — the same messages a second machine would send.
///
/// Like CoopSetup: Play Mode reloads the domain, so the take in progress lives in SessionState
/// and the driver re-arms from the [InitializeOnLoad] constructor. Auto-refresh is held off for
/// a take, every take has a wall-clock cap, and every step is logged.
/// </summary>
[InitializeOnLoad]
public static class CoopShowcase
{
    // ─── Paths ───────────────────────────────────────────────────────────────────

    private const string k_SampleScene = "Assets/MainGame/Scenes/CoopSample.unity";
    private const string k_DemoFolder = "Assets/MainGame/Scenes/CoopDemos";
    private const string k_SpikePrefab = "Assets/MainGame/Prefabs/ToggleSpike/ToggleSpike.prefab";
    private const string k_LaserPrefab = "Assets/MainGame/Prefabs/Laser/Laser Shooter.prefab";
    private const string k_AllyFolder = "Assets/MainGame/Sprites/CoopAllies";
    private const string k_CaptionName = "Coop Caption";

    // Session keys
    private const string k_TakeKey = "CoopShowcase.Take";
    private const string k_RecordKey = "CoopShowcase.Record";
    private const string k_QueueKey = "CoopShowcase.Queue";
    private const string k_RefreshHeldKey = "CoopShowcase.RefreshHeld";
    private const string k_SavedModeKey = "CoopShowcase.SavedMode";
    private const string k_ModePref = "Coop.PlayMode";

    // Timing
    private const float k_KeySpacing = 0.30f;
    private const float k_RunTimeout = 25f;
    private const float k_ReadyTimeout = 16f;
    private const float k_EventTimeout = 16f;
    private const double k_StartupTimeout = 45.0;
    private const double k_TakeTimeout = 240.0;

    // World rows of the sample level: ground surface cells at y = -4, robots stand at y = -3.
    private const float k_BodyY = -3f;

    private const ActionTypeEnum L = ActionTypeEnum.Left;
    private const ActionTypeEnum R = ActionTypeEnum.Right;
    private const ActionTypeEnum J = ActionTypeEnum.Jump;
    private const ActionTypeEnum JR = ActionTypeEnum.JumpRight;

    private static readonly Color k_PixelColor = new Color(1.00f, 0.55f, 0.20f);
    private static readonly Color k_EchoColor = new Color(0.35f, 0.75f, 1.00f);
    private static readonly Color k_NovaColor = new Color(0.75f, 0.45f, 1.00f);
    private static readonly Color k_P2Blue = new Color(0.35f, 0.75f, 1.00f);

    // ─── Takes ───────────────────────────────────────────────────────────────────

    private sealed class Take
    {
        public string Id;
        public string Scene;
        public Action<Scene> Build;     // null: uses the scene as it is
        public Func<Step[]> Script;
        public Vector3 CaptionAt = new Vector3(1f, 1.6f, 0f);
    }

    private delegate bool Step(float t);

    private static readonly Take[] k_Takes =
    {
        new Take { Id = "LocalTwoPlayer", Scene = Demo("LocalTwoPlayer"), Build = BuildLocal, Script = LocalScript },
        new Take { Id = "Pixel", Scene = Demo("Pixel"), Build = BuildPixel, Script = PixelScript },
        new Take { Id = "Echo", Scene = Demo("Echo"), Build = BuildEcho, Script = EchoScript },
        new Take { Id = "Nova", Scene = Demo("Nova"), Build = BuildNova, Script = NovaScript, CaptionAt = new Vector3(-3f, 2.6f, 0f) },
        new Take { Id = "Collision", Scene = Demo("Collision"), Build = BuildCollision, Script = CollisionScript },
        new Take { Id = "Online", Scene = Demo("Online"), Build = BuildOnline, Script = OnlineScript },
    };

    private static string Demo(string id) => $"{k_DemoFolder}/Coop_{id}.unity";

    private static Take Find(string id) => Array.Find(k_Takes, t => t.Id == id);

    // ─── Menu ────────────────────────────────────────────────────────────────────

    [MenuItem("Tools/Co-op/Showcase/Build Demo Scenes", priority = 50)]
    public static void BuildAll()
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        ImportAllySprites();
        foreach (Take t in k_Takes) BuildScene(t);
        Debug.Log("[CoopShowcase] Demo scenes written to " + k_DemoFolder);
    }

    [MenuItem("Tools/Co-op/Showcase/Record All", priority = 51)]
    public static void RecordAll() => LaunchQueue(Array.ConvertAll(k_Takes, t => t.Id), record: true);

    [MenuItem("Tools/Co-op/Showcase/Rehearse All (no video)", priority = 52)]
    public static void RehearseAll() => LaunchQueue(Array.ConvertAll(k_Takes, t => t.Id), record: false);

    [MenuItem("Tools/Co-op/Showcase/Record/Local Two Player", priority = 60)] public static void RecLocal() => LaunchQueue(new[] { "LocalTwoPlayer" }, true);
    [MenuItem("Tools/Co-op/Showcase/Record/Pixel", priority = 61)] public static void RecPixel() => LaunchQueue(new[] { "Pixel" }, true);
    [MenuItem("Tools/Co-op/Showcase/Record/Echo", priority = 62)] public static void RecEcho() => LaunchQueue(new[] { "Echo" }, true);
    [MenuItem("Tools/Co-op/Showcase/Record/Nova", priority = 63)] public static void RecNova() => LaunchQueue(new[] { "Nova" }, true);
    [MenuItem("Tools/Co-op/Showcase/Record/Collision", priority = 64)] public static void RecCollision() => LaunchQueue(new[] { "Collision" }, true);
    [MenuItem("Tools/Co-op/Showcase/Record/Online", priority = 65)] public static void RecOnline() => LaunchQueue(new[] { "Online" }, true);

    [MenuItem("Tools/Co-op/Showcase/Rehearse/Local Two Player", priority = 70)] public static void RehLocal() => LaunchQueue(new[] { "LocalTwoPlayer" }, false);
    [MenuItem("Tools/Co-op/Showcase/Rehearse/Pixel", priority = 71)] public static void RehPixel() => LaunchQueue(new[] { "Pixel" }, false);
    [MenuItem("Tools/Co-op/Showcase/Rehearse/Echo", priority = 72)] public static void RehEcho() => LaunchQueue(new[] { "Echo" }, false);
    [MenuItem("Tools/Co-op/Showcase/Rehearse/Nova", priority = 73)] public static void RehNova() => LaunchQueue(new[] { "Nova" }, false);
    [MenuItem("Tools/Co-op/Showcase/Rehearse/Collision", priority = 74)] public static void RehCollision() => LaunchQueue(new[] { "Collision" }, false);
    [MenuItem("Tools/Co-op/Showcase/Rehearse/Online", priority = 75)] public static void RehOnline() => LaunchQueue(new[] { "Online" }, false);

    [MenuItem("Tools/Co-op/Showcase/Stop", priority = 90)]
    public static void Stop()
    {
        SessionState.SetString(k_QueueKey, "");
        if (s_Steps != null) Finish("stopped by hand");
        else Cleanup();
    }

    // ─── Scene building ──────────────────────────────────────────────────────────

    private static void ImportAllySprites()
    {
        foreach (string name in new[] { "Pixel", "Echo", "Nova", "Patch" })
        {
            string path = $"{k_AllyFolder}/{name}_Full.png";
            if (!(AssetImporter.GetAtPath(path) is TextureImporter ti)) continue;
            bool dirty = ti.textureType != TextureImporterType.Sprite || ti.spriteImportMode != SpriteImportMode.Single ||
                         !Mathf.Approximately(ti.spritePixelsPerUnit, 72f) || ti.filterMode != FilterMode.Point ||
                         ti.textureCompression != TextureImporterCompression.Uncompressed || ti.mipmapEnabled;
            if (!dirty) continue;
            ti.textureType = TextureImporterType.Sprite;
            ti.spriteImportMode = SpriteImportMode.Single;
            ti.spritePixelsPerUnit = 72f;
            ti.filterMode = FilterMode.Point;
            ti.mipmapEnabled = false;
            ti.alphaIsTransparency = true;
            ti.textureCompression = TextureImporterCompression.Uncompressed;
            ti.SaveAndReimport();
        }
    }

    private static Sprite Ally(string name) =>
        AssetDatabase.LoadAssetAtPath<Sprite>($"{k_AllyFolder}/{name}_Full.png");

    private static void BuildScene(Take take)
    {
        if (!File.Exists(k_SampleScene))
        {
            Debug.LogError($"[CoopShowcase] {k_SampleScene} missing — run Tools > Co-op > Build Sample Scene first.");
            return;
        }
        if (!AssetDatabase.IsValidFolder(k_DemoFolder))
            AssetDatabase.CreateFolder(Path.GetDirectoryName(k_DemoFolder).Replace('\\', '/'), Path.GetFileName(k_DemoFolder));

        if (File.Exists(take.Scene)) AssetDatabase.DeleteAsset(take.Scene);
        if (!AssetDatabase.CopyAsset(k_SampleScene, take.Scene))
        {
            Debug.LogError($"[CoopShowcase] Could not copy the sample to {take.Scene}.");
            return;
        }

        Scene scene = EditorSceneManager.OpenScene(take.Scene, OpenSceneMode.Single);
        take.Build?.Invoke(scene);

        TMPro.TMP_Text caption = Caption();
        if (caption != null)
        {
            caption.text = "CO-OP";
            caption.alignment = TMPro.TextAlignmentOptions.Center;
            caption.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            caption.rectTransform.sizeDelta = new Vector2(20f, 2.2f);
            caption.transform.position = take.CaptionAt;
            caption.fontSize = Mathf.Max(caption.fontSize, 1f) * 1.6f;
        }

        EditorSceneManager.MarkSceneDirty(scene);
        EditorSceneManager.SaveScene(scene);
        Debug.Log($"[CoopShowcase] Built {take.Scene}.");
    }

    // ── Layout helpers (edit mode) ──

    private static PlayerController Member(int slot)
    {
        foreach (PlayerController p in Object.FindObjectsByType<PlayerController>(FindObjectsInactive.Include))
            if (p.PartySlot == slot) return p;
        return null;
    }

    private static void Place(Component c, float x, float y)
    {
        if (c == null) return;
        Vector3 p = c.transform.position;
        c.transform.position = new Vector3(x, y, p.z);
    }

    private static Tilemap Ground()
    {
        GameObject g = GameObject.Find("Ground");
        return g != null ? g.GetComponent<Tilemap>() : null;
    }

    // Fills world cells x0..x1 × y0..y1 (cell centres on integers) with the ground tile.
    private static void Paint(int x0, int x1, int y0, int y1)
    {
        Tilemap map = Ground();
        if (map == null) { Debug.LogError("[CoopShowcase] No 'Ground' tilemap."); return; }
        Vector3Int probe = map.WorldToCell(new Vector3(0f, k_BodyY - 1f, 0f));
        TileBase tile = map.GetTile(probe);
        if (tile == null)
        {
            // Find any ground tile to copy.
            foreach (Vector3Int pos in map.cellBounds.allPositionsWithin)
                if ((tile = map.GetTile(pos)) != null) break;
        }
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                map.SetTile(map.WorldToCell(new Vector3(x, y, 0f)), tile);
        map.CompressBounds();
        RebuildCollider(map);
    }

    // Tiles set from an editor script do not regenerate the tilemap's collider on their own,
    // and the composite's saved geometry would still be the old outline: a painted ledge with
    // no collision. Rebuild both so the scene is saved with the new shape.
    private static void RebuildCollider(Tilemap map)
    {
        if (map == null) return;
        TilemapCollider2D tc = map.GetComponent<TilemapCollider2D>();
        if (tc != null) tc.ProcessTilemapChanges();
        CompositeCollider2D cc = map.GetComponent<CompositeCollider2D>();
        if (cc != null) cc.GenerateGeometry();
    }

    private static void RemoveSpikesAndPlate(bool keepPlate)
    {
        foreach (ToggleSpike s in Object.FindObjectsByType<ToggleSpike>(FindObjectsInactive.Include))
            Object.DestroyImmediate(s.gameObject);
        if (!keepPlate)
            foreach (PressurePlate p in Object.FindObjectsByType<PressurePlate>(FindObjectsInactive.Include))
            {
                FillRecess(Mathf.RoundToInt(p.transform.position.x));
                Object.DestroyImmediate(p.gameObject);
            }
    }

    // The plate sits in a one-cell gap in the floor; a level without it gets the floor back.
    private static void FillRecess(int x)
    {
        Tilemap map = Ground();
        if (map != null && !map.HasTile(map.WorldToCell(new Vector3(x, k_BodyY - 1f, 0f))))
            Paint(x, x, (int)k_BodyY - 1, (int)k_BodyY - 1);
    }

    // Moves the plate together with its recess.
    private static void MovePlate(PressurePlate plate, int x)
    {
        if (plate == null) return;
        int from = Mathf.RoundToInt(plate.transform.position.x);
        Tilemap map = Ground();
        bool recessed = map != null && !map.HasTile(map.WorldToCell(new Vector3(from, k_BodyY - 1f, 0f)));
        FillRecess(from);
        if (recessed)
        {
            map.SetTile(map.WorldToCell(new Vector3(x, k_BodyY - 1f, 0f)), null);
            RebuildCollider(map);
        }
        Vector3 p = plate.transform.position;
        plate.transform.position = new Vector3(x, p.y, p.z);
    }

    private static ToggleSpike[] Spikes(Scene scene, int x0, int x1)
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(k_SpikePrefab);
        var list = new List<ToggleSpike>();
        for (int x = x0; x <= x1; x++)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            go.name = $"ToggleSpike ({x})";
            go.transform.position = new Vector3(x, k_BodyY, 0f);
            list.Add(go.GetComponent<ToggleSpike>());
        }
        return list.ToArray();
    }

    private static void WirePlate(PressurePlate plate, ToggleSpike[] spikes)
    {
        if (plate == null) return;
        var so = new SerializedObject(plate);
        SerializedProperty targets = so.FindProperty("m_TargetSpikes");
        targets.arraySize = spikes.Length;
        for (int i = 0; i < spikes.Length; i++)
            targets.GetArrayElementAtIndex(i).objectReferenceValue = spikes[i];
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void MoveExit(float x, float bodyY)
    {
        LevelExitDoor door = Object.FindAnyObjectByType<LevelExitDoor>(FindObjectsInactive.Include);
        if (door == null) return;
        // Keep the door's height above the floor it stands on.
        float lift = door.transform.position.y - k_BodyY;
        Place(door, x, bodyY + lift);
    }

    private static void SetExitRule(PlayerParty.ExitRule rule)
    {
        PlayerParty party = Object.FindAnyObjectByType<PlayerParty>(FindObjectsInactive.Include);
        if (party == null) return;
        var so = new SerializedObject(party);
        so.FindProperty("m_ExitRule").enumValueIndex = (int)rule;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void MakeAlly(PlayerController p, RobotAbilityType type, string name, Color color, Sprite skin)
    {
        if (p == null) return;
        RobotAbility a = p.GetComponent<RobotAbility>();
        if (a == null) a = p.gameObject.AddComponent<RobotAbility>();
        a.Configure(type, name, color, skin);
        // The sample tints Player 2 green; an ally is drawn in its own colours.
        var sr = p.GetComponent<SpriteRenderer>();
        if (sr != null) sr.color = Color.white;
        EditorUtility.SetDirty(a);
        EditorUtility.SetDirty(p.gameObject);
    }

    private static void PlainP2(PlayerController p)
    {
        if (p == null) return;
        var sr = p.GetComponent<SpriteRenderer>();
        if (sr != null) sr.color = new Color(0.55f, 1f, 0.55f, 1f);   // Byte's twin in the sample's P2 green
    }

    // ── The levels ──

    // The sample's puzzle: P1 Byte at -3, P2 at -8, plate at 2 lowering spikes 3..10, won when
    // either robot gets out. Robots are solid, so P2 cannot walk through P1 on the plate: it
    // jumps over. The exit moves to 15, where that route ends.
    //   P1: Right (→ plate, holds it)      P2: Right (-3), JumpRight (5, over P1), Right (10), Right (15)
    private static void BuildLocal(Scene s) { PlainP2(Member(1)); MoveExit(15f, k_BodyY); }

    private static void BuildOnline(Scene s) { PlainP2(Member(1)); MoveExit(15f, k_BodyY); }

    // PIXEL is the stepping stone across a long spike bed.
    //   Byte (P1) -6 · PIXEL (P2) 2 · spikes 3..13 · exit 15 · won when Byte gets out.
    //   beat 1: Byte → -1            PIXEL → 7 (on the spikes, unharmed) and stays
    //   beat 2: Byte jumps → 7, onto PIXEL's head
    //   beat 3: Byte jumps → 15, the exit
    private static void BuildPixel(Scene s)
    {
        RemoveSpikesAndPlate(keepPlate: false);
        Spikes(s, 3, 13);
        Place(Member(0), -6f, k_BodyY);
        Place(Member(1), 2f, k_BodyY);
        MakeAlly(Member(1), RobotAbilityType.SpikeResistant, "PIXEL", k_PixelColor, Ally("Pixel"));
        MoveExit(15f, k_BodyY);
        SetExitRule(PlayerParty.ExitRule.AnyCharacter);
    }

    // A pressure plate under a laser. Only ECHO can stand there; the plate lowers the spikes.
    //   ECHO (P2) -11 · plate -6 (laser straight down onto it) · Byte (P1) -1 · spikes 1..10 · exit 14
    //   beat 1: ECHO → -6, onto the plate in the beam      Byte hops in place (spikes still up)
    //   beat 2..4:                                           Byte → 4 → 9 → 14, the exit
    private static void BuildEcho(Scene s)
    {
        RemoveSpikesAndPlate(keepPlate: true);
        PressurePlate plate = Object.FindAnyObjectByType<PressurePlate>(FindObjectsInactive.Include);
        MovePlate(plate, -6);
        WirePlate(plate, Spikes(s, 1, 10));

        var laser = AssetDatabase.LoadAssetAtPath<GameObject>(k_LaserPrefab);
        if (laser != null)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(laser, s);
            go.name = "Laser Over Plate";
            go.transform.position = new Vector3(-6f, 1f, 0f);
            go.transform.rotation = Quaternion.Euler(0f, 0f, -90f);   // local +X points down
        }

        Place(Member(0), -1f, k_BodyY);
        Place(Member(1), -11f, k_BodyY);
        MakeAlly(Member(1), RobotAbilityType.LaserResistant, "ECHO", k_EchoColor, Ally("Echo"));
        MoveExit(14f, k_BodyY);
        SetExitRule(PlayerParty.ExitRule.AnyCharacter);
    }

    // A ledge 8 cells above the floor with the exit on top: a normal jump reaches 6.
    //   Byte (P1) -9 · NOVA (P2) -1 · wall x 8..18, top cells y -3..4 · exit (12, 5)
    //   beat 1: Byte → -4            NOVA → 4, below the ledge
    //   beat 2: Byte jumps → 4, onto NOVA's head
    //   beat 3: Byte jumps off NOVA: launched 10 high → lands on the ledge at 12, the exit
    private const float k_LedgeBodyY = 5f;
    private static void BuildNova(Scene s)
    {
        RemoveSpikesAndPlate(keepPlate: false);
        Paint(8, 18, -3, 4);
        Place(Member(0), -9f, k_BodyY);
        Place(Member(1), -1f, k_BodyY);
        MakeAlly(Member(1), RobotAbilityType.LeapAssist, "NOVA", k_NovaColor, Ally("Nova"));
        MoveExit(12f, k_LedgeBodyY);
        SetExitRule(PlayerParty.ExitRule.AnyCharacter);
    }

    // Open floor: Byte (P1) -9 · P2 -1 · exit 14 · the level needs BOTH robots out (GDD rule).
    //   Last run: P2 → 4 → 9 → 14 (out)    Byte → -4 → 1, jumps → 9, → 14 (out) = next level
    private static void BuildCollision(Scene s)
    {
        RemoveSpikesAndPlate(keepPlate: false);
        Place(Member(0), -9f, k_BodyY);
        Place(Member(1), -1f, k_BodyY);
        PlainP2(Member(1));
        MoveExit(14f, k_BodyY);
        SetExitRule(PlayerParty.ExitRule.AllCharacters);
    }

    // ─── Scripts ─────────────────────────────────────────────────────────────────

    private static Step[] LocalScript() => new[]
    {
        Caption("CO-OP MODES\nThe first co-op level of a session asks who is playing"),
        Unlock(false),
        MenuOpen(),
        Hold(2.6f),
        Caption($"Early on, two-player is LOCKED -\nPlayer 2 joins after the first {CoopProgression.UnlockFraction:P0} of the game"),
        MenuHighlight(1), Hold(1.6f), MenuChoose(1), Hold(2.4f),
        Caption("Unlocked: choose 2 PLAYERS\nOne screen - P1 on arrows / pad 1, P2 on WASD / pad 2"),
        Unlock(true),
        MenuHighlight(0), Hold(0.7f), MenuHighlight(1), Hold(1.6f),
        MenuChoose(1),
        Hold(1.2f),

        Caption("Both players type their OWN robot's sequence at the same time"),
        Hold(1.6f),
        SeatsType(new[] { R, R }, new[] { R }),
        Hold(0.6f),
        Caption("P2 confirms (F / A) - READY, waiting for P1"),
        SeatConfirm(1),
        Hold(2.0f),
        Caption("P1 confirms LAST - and that press starts the run"),
        Hold(0.8f),
        SeatConfirm(0),
        WaitTurnEnd(),
        Caption("P1 left the plate - the spikes rose under it.\nOne robot fails: the whole team resets"),
        WaitReady(),
        Hold(2.2f),

        Caption("Try again: P1 parks on the plate, P2 jumps over it and crosses"),
        Hold(1.2f),
        SeatsType(new[] { R }, new[] { R, JR, R, R }),
        Hold(0.5f),
        Caption("P1 confirms first..."),
        SeatConfirm(0),
        Hold(1.4f),
        Caption("...P2 confirms last: GO"),
        SeatConfirm(1),
        WaitFor(() => PlayerAt(0, 2f)),
        Caption("Both queues run beat for beat: P1 holds the plate down"),
        WaitFor(AnyExited),
        Caption("P2 is out - level complete!"),
        Hold(1.6f),
    };

    private static Step[] PixelScript() => new[]
    {
        UseMode(CoopPlayMode.LocalTwoPlayer),
        Caption("PIXEL - SPIKE PROOF\nByte cannot cross the spike bed alone"),
        Hold(2.8f),
        SeatsType(new[] { R, R, R }, new ActionTypeEnum[0]),
        SeatConfirm(1), Hold(0.5f), SeatConfirm(0),
        WaitTurnEnd(),
        Caption("Spikes are deadly for Byte. A death resets the team."),
        WaitReady(),
        Hold(1.6f),

        Caption("PIXEL walks onto the spikes - its ability switches on by itself\n(no button: it activates where it stands)"),
        Hold(1.0f),
        SeatsType(new[] { R, JR, JR }, new[] { R }),
        Caption("Byte jumps onto PIXEL - a platform in the middle of the spikes"),
        SeatConfirm(0), Hold(0.4f), SeatConfirm(1),
        WaitFor(() => PlayerAt(1, 7f)),
        WaitFor(() => PlayerAtY(0, 7f, -2f)),
        Caption("Byte stands on PIXEL's head..."),
        WaitFor(AnyExited),
        Caption("...and leaps clear to the exit. PIXEL was the bridge"),
        Hold(1.8f),
    };

    private static Step[] EchoScript() => new[]
    {
        UseMode(CoopPlayMode.LocalTwoPlayer),
        Caption("ECHO - LASER PROOF\nThe plate lowers the spikes, but a laser covers it"),
        Hold(3.0f),
        Caption("Byte alone: the spikes are up"),
        SeatsType(new[] { R }, new ActionTypeEnum[0]),
        SeatConfirm(1), Hold(0.4f), SeatConfirm(0),
        WaitTurnEnd(),
        WaitReady(),
        Hold(1.2f),

        Caption("ECHO walks into the beam: the laser stops ON ECHO\nand the plate goes down"),
        SeatsType(new[] { J, R, R, R }, new[] { R }),
        Caption("Byte hops in place for one beat, then runs"),
        SeatConfirm(1), Hold(0.4f), SeatConfirm(0),
        WaitFor(() => PlayerAt(1, -6f)),
        Caption("ECHO holds the plate under the laser - the spikes are down"),
        WaitFor(AnyExited),
        Caption("Byte is through - level complete!"),
        Hold(1.6f),
    };

    private static Step[] NovaScript() => new[]
    {
        UseMode(CoopPlayMode.LocalTwoPlayer),
        Widen(1.12f),
        Caption("NOVA - LAUNCH PAD\nThe exit is on a ledge too high to jump"),
        Hold(2.8f),
        SeatsType(new[] { R, JR, JR }, new ActionTypeEnum[0]),
        SeatConfirm(1), Hold(0.4f), SeatConfirm(0),
        WaitFor(() => PlayerAt(0, 4f)),
        Caption("A normal jump only climbs 6 cells - Byte hits the wall"),
        WaitTurnEnd(),
        WaitReady(),
        Hold(1.4f),

        Caption("NOVA moves next to the wall.\nByte jumps on - then takes off from NOVA's head"),
        SeatsType(new[] { R, JR, JR }, new[] { R }),
        SeatConfirm(0), Hold(0.4f), SeatConfirm(1),
        WaitFor(() => PlayerAtY(0, 4f, -2f)),
        Caption("Launch!"),
        WaitFor(AnyExited),
        Caption("NOVA launched Byte up to the exit - level complete!"),
        Hold(1.6f),
    };

    private static Step[] CollisionScript() => new[]
    {
        UseMode(CoopPlayMode.LocalTwoPlayer),
        Caption("ROBOTS ARE SOLID\nNo walking through each other"),
        Hold(2.6f),
        SeatsType(new[] { R, R }, new ActionTypeEnum[0]),
        SeatConfirm(0), Hold(0.4f), SeatConfirm(1),
        WaitFor(() => PlayerAt(0, -2f)),
        Caption("Byte walks up to P2 - and stops. Two robots never share a cell"),
        WaitTurnEnd(),
        WaitReady(),
        Hold(1.0f),

        Caption("Head-on: both walk at each other"),
        SeatsType(new[] { R }, new[] { L }),
        SeatConfirm(0), Hold(0.4f), SeatConfirm(1),
        WaitTurnEnd(),
        Caption("They meet in the middle and bump - nobody passes"),
        WaitReady(),
        Hold(1.2f),

        Caption("But a robot CAN stand on another, and jump over it"),
        SeatsType(new[] { JR, J, JR }, new ActionTypeEnum[0]),
        SeatConfirm(0), Hold(0.4f), SeatConfirm(1),
        WaitFor(() => PlayerAtY(0, -1f, -2f)),
        Caption("Byte stands on P2's head..."),
        WaitFor(() => PlayerAt(0, 7f)),
        Caption("...and jumps off the other side"),
        WaitTurnEnd(),
        WaitReady(),
        Hold(1.0f),

        Caption("The level is won only when BOTH robots reach the door"),
        SeatsType(new[] { R, R, JR, R }, new[] { R, R, R }),
        SeatConfirm(1), Hold(0.4f), SeatConfirm(0),
        WaitFor(AnyExited),
        Caption("P2 is in - the level waits for Byte..."),
        WaitFor(AllExited),
        Caption("...both in: NEXT LEVEL"),
        Hold(1.6f),
    };

    private static Step[] OnlineScript() => new[]
    {
        Unlock(true),
        Caption("ONLINE CO-OP\nPlayer 1 hosts a room"),
        MenuOpen(),
        Hold(1.6f),
        MenuHighlight(2), Hold(1.2f),
        MenuChoose(2),
        Hold(2.6f),
        Caption("The game shows a room code. Player 2 types it in on their machine.\n(Here: a scripted partner on this PC joins through the same code)"),
        Hold(3.0f),
        PeerJoin(),
        WaitFor(() => CoopSession.IsOnline),
        Hold(2.6f),
        Caption("Connected. Host plays P1 BYTE, partner plays P2"),
        Hold(2.2f),
        MenuStart(),
        Hold(1.0f),

        Caption("Each player types for their own robot -\nthe partner's queue arrives over the network"),
        LocalQueue(new[] { R }),
        PeerSend("QUEUE|1|1"), Hold(0.35f),
        PeerSend("QUEUE|1|1,5"), Hold(0.35f),
        PeerSend("QUEUE|1|1,5,1"), Hold(0.35f),
        PeerSend("QUEUE|1|1,5,1,1"),
        Hold(1.6f),
        Caption("Partner confirms..."),
        PeerSend("READY|1|1"),
        Hold(2.0f),
        Caption("...host confirms last: the host sends RUN with both queues\nand both machines play the same deterministic run"),
        LocalReady(),
        WaitFor(() => PlayerAt(0, 2f)),
        WaitFor(AnyExited),
        Caption("Level complete - on both screens"),
        Hold(1.8f),
    };

    // ─── Launch / lifecycle ──────────────────────────────────────────────────────

    private static Step[] s_Steps;
    private static int s_StepIndex = -1;
    private static float s_StepStarted;
    private static double s_TakeStartedReal;
    private static RecorderController s_Recorder;
    private static int s_Done;
    private static bool s_TurnEnded;
    private static TMPro.TMP_Text s_Caption;
    private static Take s_Take;
    private static CoopNetLink s_Peer;
    private static TMPro.TextMeshProUGUI s_PeerLog;
    private static readonly List<string> s_PeerLines = new List<string>();
    private static float s_LastTrace;

    static CoopShowcase()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (!string.IsNullOrEmpty(SessionState.GetString(k_TakeKey, "")) && EditorApplication.isPlaying)
            EditorApplication.delayCall += () => { if (s_Steps == null) Begin(); };
    }

    private static void LaunchQueue(string[] ids, bool record)
    {
        if (EditorApplication.isPlaying) { Debug.LogWarning("[CoopShowcase] Leave Play Mode first."); return; }
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        SessionState.SetString(k_QueueKey, string.Join(",", ids));
        SessionState.SetBool(k_RecordKey, record);
        SessionState.SetInt(k_SavedModeKey, PlayerPrefs.GetInt(k_ModePref, 0));
        StartNextInQueue();
    }

    private static void StartNextInQueue()
    {
        string queue = SessionState.GetString(k_QueueKey, "");
        if (string.IsNullOrEmpty(queue)) { Cleanup(); Debug.Log("[CoopShowcase] All takes done."); return; }

        string[] parts = queue.Split(',');
        string id = parts[0];
        SessionState.SetString(k_QueueKey, string.Join(",", parts, 1, parts.Length - 1));

        Take take = Find(id);
        if (take == null) { Debug.LogError($"[CoopShowcase] Unknown take '{id}'."); StartNextInQueue(); return; }

        ImportAllySprites();
        if (!File.Exists(take.Scene)) BuildScene(take);

        EditorSceneManager.OpenScene(take.Scene, OpenSceneMode.Single);
        SessionState.SetString(k_TakeKey, id);
        if (!SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.DisallowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, true);
        }
        Debug.Log($"[CoopShowcase] Take '{id}' (record={SessionState.GetBool(k_RecordKey, false)}): entering Play Mode.");
        EditorApplication.EnterPlaymode();
    }

    private static void OnPlayModeChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredPlayMode &&
            !string.IsNullOrEmpty(SessionState.GetString(k_TakeKey, "")) && s_Steps == null)
            Begin();

        if (change == PlayModeStateChange.ExitingPlayMode && s_Steps != null)
            Finish("Play Mode exited");

        // The next take of a queue starts once the editor is back in Edit Mode.
        if (change == PlayModeStateChange.EnteredEditMode &&
            !string.IsNullOrEmpty(SessionState.GetString(k_QueueKey, "")) &&
            string.IsNullOrEmpty(SessionState.GetString(k_TakeKey, "")))
            EditorApplication.delayCall += StartNextInQueue;
        else if (change == PlayModeStateChange.EnteredEditMode &&
                 string.IsNullOrEmpty(SessionState.GetString(k_QueueKey, "")) &&
                 string.IsNullOrEmpty(SessionState.GetString(k_TakeKey, "")))
            Cleanup();
    }

    private static void Begin()
    {
        s_Take = Find(SessionState.GetString(k_TakeKey, ""));
        if (s_Take == null) return;

        // Statics were reset by the domain reload; the demo owns the mode and the unlock.
        CoopProgression.ForceUnlocked = true;
        if (s_Take.Id != "LocalTwoPlayer" && s_Take.Id != "Online") CoopBootstrap.AutoOpenMenu = false;

        s_TakeStartedReal = EditorApplication.timeSinceStartup;
        s_StepIndex = -1;
        s_Steps = s_Take.Script();
        s_PeerLines.Clear();
        s_PeerHello = false;

        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        GameManager.OnTurnReset += OnTurnReset;
        Debug.Log($"[CoopShowcase] '{s_Take.Id}': waiting for the level to accept input.");
    }

    private static void OnTurnReset() => s_TurnEnded = true;

    private static void Tick()
    {
        if (!EditorApplication.isPlaying || s_Steps == null) return;

        double elapsed = EditorApplication.timeSinceStartup - s_TakeStartedReal;
        if (elapsed > k_TakeTimeout) { Finish($"timed out after {k_TakeTimeout:0}s at step {s_StepIndex}"); return; }

        PumpPeer();

        if (s_StepIndex < 0)
        {
            if (elapsed > k_StartupTimeout) { Finish("level never became ready for input"); return; }
            if (!LevelReady()) return;
            if (PlayerParty.Coop == null) { Finish("scene is not a co-op level"); return; }

            // The scene's world-space caption would sit behind the mode menu; captions go on
            // a screen-space plate at the top instead, above every other canvas.
            GameObject cap = GameObject.Find(k_CaptionName);
            if (cap != null) cap.SetActive(false);
            s_Caption = BuildCaptionPanel();

            if (SessionState.GetBool(k_RecordKey, false)) StartRecorder(s_Take.Id);
            Enter(0);
            return;
        }

        if (s_StepIndex >= s_Steps.Length) { Finish("done"); return; }
        if (SceneManager.GetActiveScene().path != s_Take.Scene) { Finish("level left"); return; }

        if (Time.time - s_LastTrace >= 1f)
        {
            s_LastTrace = Time.time;
            PlayerParty party = PlayerParty.Coop;
            if (party != null)
            {
                string who = "";
                foreach (PlayerController m in party.Members)
                    who += $" {m.name}@{(Vector2)m.transform.position} exec={m.IsExecuting} dead={m.IsDead} win={m.IsWinning};";
                Debug.Log($"[CoopShowcase][trace] t={Time.time:0.0} step={s_StepIndex} mode={CoopSession.Mode}{who}");
            }
        }

        if (s_Steps[s_StepIndex](Time.time - s_StepStarted))
            Enter(s_StepIndex + 1);
    }

    private static void Enter(int index)
    {
        s_StepIndex = index;
        s_StepStarted = Time.time;
        s_Done = 0;
    }

    private static void Finish(string reason)
    {
        EditorApplication.update -= Tick;
        GameManager.OnTurnReset -= OnTurnReset;
        s_Steps = null;
        s_StepIndex = int.MaxValue;

        if (s_Recorder != null)
        {
            if (s_Recorder.IsRecording()) s_Recorder.StopRecording();
            s_Recorder = null;
        }
        s_Peer?.Dispose();
        s_Peer = null;

        string id = SessionState.GetString(k_TakeKey, "");
        SessionState.SetString(k_TakeKey, "");
        Debug.Log($"[CoopShowcase] Take '{id}' finished ({reason}).");

        if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
    }

    // Puts back what a take changed: auto-refresh and the player's saved co-op mode.
    private static void Cleanup()
    {
        if (SessionState.GetBool(k_RefreshHeldKey, false))
        {
            AssetDatabase.AllowAutoRefresh();
            SessionState.SetBool(k_RefreshHeldKey, false);
        }
        int saved = SessionState.GetInt(k_SavedModeKey, -1);
        if (saved >= 0)
        {
            PlayerPrefs.SetInt(k_ModePref, saved);
            SessionState.SetInt(k_SavedModeKey, -1);
        }
        SessionState.SetString(k_TakeKey, "");
    }

    // ─── Steps ───────────────────────────────────────────────────────────────────

    private static Step Caption(string text) => _ =>
    {
        if (s_Caption != null)
        {
            s_Caption.text = text;
            s_Caption.transform.parent.gameObject.SetActive(!string.IsNullOrEmpty(text));
        }
        Debug.Log($"[CoopShowcase] {text.Replace('\n', ' ')}  (t={Time.time:0.00})");
        return true;
    };

    private static Step Hold(float seconds) => t => t >= seconds;

    // Shows more of the level: scales the view's height by `factor` (perspective FOV or
    // orthographic size, whichever the camera uses).
    private static Step Widen(float factor) => _ =>
    {
        Camera cam = Camera.main;
        if (cam == null) return true;
        if (cam.orthographic) cam.orthographicSize *= factor;
        else cam.fieldOfView = 2f * Mathf.Rad2Deg * Mathf.Atan(Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * factor);
        return true;
    };

    private static Step WaitFor(Func<bool> condition, float timeout = k_EventTimeout) => t =>
    {
        if (condition()) return true;
        if (t <= timeout) return false;
        Debug.LogWarning($"[CoopShowcase] Step {s_StepIndex} timed out waiting.");
        return true;
    };

    private static Step WaitTurnEnd() => t =>
    {
        if (s_Done == 0) { s_Done = 1; return false; }   // s_TurnEnded is cleared by the confirm/submit step
        return s_TurnEnded || t > k_RunTimeout;
    };

    private static Step WaitReady() => t => t > k_ReadyTimeout || LevelReady();

    private static Step Unlock(bool unlocked) => _ =>
    {
        CoopProgression.ForceUnlocked = unlocked;
        if (CoopModeMenu.IsOpen) CoopModeMenu.Instance.Highlight(0);   // redraw locked / unlocked rows
        return true;
    };

    private static Step UseMode(CoopPlayMode mode) => _ =>
    {
        CoopProgression.ForceUnlocked = true;
        CoopSession.SetMode(mode);
        if (CoopModeMenu.IsOpen) CoopModeMenu.Instance.Close();
        Debug.Log($"[CoopShowcase] Mode = {CoopSession.Mode}");
        return true;
    };

    private static Step MenuOpen() => _ =>
    {
        CoopModeMenu.Instance?.Open();
        return true;
    };

    private static Step MenuHighlight(int i) => _ => { CoopModeMenu.Instance?.Highlight(i); return true; };

    private static Step MenuChoose(int i) => _ => { CoopModeMenu.Instance?.Choose(i); return true; };

    // Enter on the lobby page.
    private static Step MenuStart() => _ =>
    {
        AudioManager.Instance?.PlaySubmit();
        CoopModeMenu.Instance?.Close();
        return true;
    };

    // Both seats type at the same time, keys interleaved the way two people would.
    private static Step SeatsType(ActionTypeEnum[] p1, ActionTypeEnum[] p2) => t =>
    {
        int total = Mathf.Max(p1.Length, p2.Length);
        SequenceManager seq = SequenceManager.Instance;
        if (s_Done == 0)
        {
            seq.SetCorrectSequence(null);
            seq.SetMaxLength(Mathf.Max(seq.MaxLength, total));
        }
        // Key k of P1 at k*spacing, key k of P2 half a spacing later.
        while (s_Done < total * 2)
        {
            int k = s_Done / 2;
            bool p2Turn = (s_Done & 1) == 1;
            float at = k * k_KeySpacing + (p2Turn ? k_KeySpacing * 0.5f : 0f);
            if (t < at) return false;
            ActionTypeEnum[] run = p2Turn ? p2 : p1;
            if (k < run.Length) LocalCoopInput.Instance?.SimulateAction(p2Turn ? 1 : 0, run[k]);
            s_Done++;
        }
        return t >= total * k_KeySpacing + 0.3f;
    };

    private static Step SeatConfirm(int slot) => _ =>
    {
        s_TurnEnded = false;
        LocalCoopInput.Instance?.Simulate(slot, LocalCoopInput.SeatKey.Confirm, true);
        Debug.Log($"[CoopShowcase] Seat P{slot + 1} confirm -> ready={PlayerParty.Coop?.IsReady(slot)}");
        return true;
    };

    // ── Online ──

    private static Step PeerJoin() => _ =>
    {
        CoopNetSession net = CoopNetSession.Instance;
        if (net == null || !CoopRoomCode.TryDecode(net.RoomCode, out IPAddress address, out int port))
        {
            Debug.LogError("[CoopShowcase] No room to join.");
            return true;
        }
        BuildPeerPanel();
        s_Peer = new CoopNetLink();
        s_Peer.ConnectAsync(address, port);
        PeerLog($"<color=#9aa>typed code</color> {net.RoomCode}  =  {address}:{port}");
        return true;
    };

    private static bool s_PeerHello;

    private static void PumpPeer()
    {
        if (s_Peer == null) return;
        if (!s_PeerHello && s_Peer.IsConnected)
        {
            s_PeerHello = true;
            PeerSend($"HELLO|1|{SceneManager.GetActiveScene().buildIndex}")(0f);
        }
        while (s_Peer.TryReceive(out string line))
            PeerLog($"<color=#7CFF8C>IN   {line}</color>");
        if (s_Peer.Error != null && s_Peer.IsClosed)
        {
            PeerLog($"<color=#f88>{s_Peer.Error}</color>");
            s_Peer = null;
        }
    }

    private static Step PeerSend(string message) => _ =>
    {
        if (s_Peer != null && s_Peer.Send(message)) PeerLog($"<color=#8cf>OUT  {message}</color>");
        return true;
    };

    private static Step LocalQueue(ActionTypeEnum[] run) => t =>
    {
        if (s_Done < run.Length)
        {
            if (t < s_Done * k_KeySpacing) return false;
            CoopNetSession net = CoopNetSession.Instance;
            if (SequenceManager.Instance.AddAction(net != null ? net.LocalSlot : 0, run[s_Done]))
                AudioManager.Instance?.PlayQueue();
            s_Done++;
            return false;
        }
        return t >= run.Length * k_KeySpacing;
    };

    private static Step LocalReady() => _ =>
    {
        s_TurnEnded = false;
        CoopNetSession.Instance?.ToggleLocalReady();
        return true;
    };

    // A corner panel showing the partner's side of the wire, so the video shows the traffic.
    private static TMPro.TMP_Text BuildCaptionPanel()
    {
        var host = new GameObject("Showcase Caption");
        Canvas canvas = CoopUi.Canvas(host.transform, "Canvas", 960);
        UnityEngine.UI.Image plate = CoopUi.Box(canvas.transform, "Plate", new Color(0.02f, 0.03f, 0.06f, 0.82f));
        CoopUi.Place(plate.rectTransform, new Vector2(0.5f, 1f), new Vector2(980, 96), new Vector2(0, -8), new Vector2(0.5f, 1f));
        TMPro.TextMeshProUGUI text = CoopUi.Text(plate.transform, "Text", "", 36, Color.white);
        CoopUi.Fill(text.rectTransform);
        text.margin = new Vector4(20, 6, 20, 6);
        plate.gameObject.SetActive(false);
        return text;
    }

    private static void BuildPeerPanel()
    {
        s_PeerLines.Clear();
        var host = new GameObject("Showcase Partner Panel");
        Canvas canvas = CoopUi.Canvas(host.transform, "Canvas", 950);
        UnityEngine.UI.Image bg = CoopUi.Frame(canvas.transform, "Panel", new Color(0.03f, 0.05f, 0.08f, 0.9f), new Color(0.35f, 0.75f, 1f, 0.8f), 2f);
        CoopUi.Place(bg.rectTransform, new Vector2(1f, 1f), new Vector2(400, 360), new Vector2(-20, -104), new Vector2(1f, 1f));
        TMPro.TextMeshProUGUI title = CoopUi.Text(bg.transform, "Title", "PARTNER'S PC\n<size=60%>scripted client on this machine</size>", 26, new Color(0.35f, 0.75f, 1f), TMPro.TextAlignmentOptions.TopLeft);
        CoopUi.Place(title.rectTransform, new Vector2(0f, 1f), new Vector2(372, 48), new Vector2(14, -8), new Vector2(0f, 1f));
        s_PeerLog = CoopUi.Text(bg.transform, "Log", "", 26, Color.white, TMPro.TextAlignmentOptions.TopLeft);
        CoopUi.Place(s_PeerLog.rectTransform, new Vector2(0f, 1f), new Vector2(372, 296), new Vector2(14, -58), new Vector2(0f, 1f));
    }

    private static void PeerLog(string line)
    {
        s_PeerLines.Add(line);
        while (s_PeerLines.Count > 9) s_PeerLines.RemoveAt(0);
        if (s_PeerLog != null) s_PeerLog.text = string.Join("\n", s_PeerLines);
        Debug.Log("[CoopShowcase][peer] " + line);
    }

    // ─── Queries ─────────────────────────────────────────────────────────────────

    private static bool LevelReady()
    {
        if (SequenceManager.Instance == null || GameManager.Instance == null ||
            DeviceInputProvider.Instance == null || !DeviceInputProvider.Instance.IsEnabled)
            return false;
        foreach (PlayerController p in PlayerController.All)
            if (p.IsExecuting || p.IsDead || p.IsPortalAnimating) return false;
        PlayerParty party = PlayerParty.Coop;
        if (party != null && party.IsBusy) return false;
        return PlayerController.All.Count > 0;
    }

    private static bool PlayerAt(int slot, float x)
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null || slot >= party.Members.Count) return false;
        return Mathf.Abs(party.Members[slot].transform.position.x - x) < 0.3f;
    }

    private static bool PlayerAtY(int slot, float x, float y)
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null || slot >= party.Members.Count) return false;
        Vector3 p = party.Members[slot].transform.position;
        return Mathf.Abs(p.x - x) < 0.3f && Mathf.Abs(p.y - y) < 0.3f;
    }

    private static bool AnyExited()
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null) return false;
        foreach (PlayerController m in party.Members)
            if (m.IsWinning) return true;
        return false;
    }

    private static bool AllExited()
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null) return false;
        foreach (PlayerController m in party.Members)
            if (!m.IsWinning) return false;
        return true;
    }

    private static TMPro.TMP_Text Caption()
    {
        GameObject cap = GameObject.Find(k_CaptionName);
        return cap != null ? cap.GetComponent<TMPro.TMP_Text>() : null;
    }

    // ─── Recorder ────────────────────────────────────────────────────────────────

    private static void StartRecorder(string id)
    {
        string folder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Recordings"));
        Directory.CreateDirectory(folder);

        var movie = ScriptableObject.CreateInstance<MovieRecorderSettings>();
        movie.name = $"Co-op {id}";
        movie.Enabled = true;
        movie.EncoderSettings = new CoreEncoderSettings
        {
            Codec = CoreEncoderSettings.OutputCodec.MP4,
            EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.High,
        };
        movie.CaptureAlpha = false;
        movie.ImageInputSettings = new GameViewInputSettings { OutputWidth = 1920, OutputHeight = 1080 };
        movie.AudioInputSettings.PreserveAudio = true;
        movie.OutputFile = Path.Combine(folder, $"Coop_{id}");

        var settings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
        settings.AddRecorderSettings(movie);
        settings.SetRecordModeToManual();
        settings.FrameRatePlayback = FrameRatePlayback.Constant;
        settings.FrameRate = 60f;
        settings.CapFrameRate = true;

        s_Recorder = new RecorderController(settings);
        s_Recorder.PrepareRecording();
        bool started = s_Recorder.StartRecording();
        Debug.Log($"[CoopShowcase] Recorder started={started} -> {movie.OutputFile}.mp4");
    }
}
