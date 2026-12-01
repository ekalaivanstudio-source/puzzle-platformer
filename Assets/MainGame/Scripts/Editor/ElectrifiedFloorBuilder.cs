using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Turns the electrified-floor art exported from Figma into two ready-to-place prefabs:
/// <see cref="ElectrifiedFloor"/> and the <see cref="ElectricFloorSwitch"/> that powers it.
///
/// The art lives in the Figma file "RE RE RE", section "Electrified Floor":
///   - ElectricFloor_Off, ElectricFloor_On_F0..F3 — 72 x 96 px. The bottom 72 px is one floor
///     cell; the top 24 px is headroom the arcs crackle in. Each frame tiles seamlessly with
///     itself, so the whole image is the repeating unit (no caps, no sprite borders).
///   - PowerSwitch_Off, PowerSwitch_On — 72 x 72 px, one cell.
/// Export them at 1x into <see cref="k_SpriteFolder"/> and run
/// Tools > Electrified Floor > Build Prefabs.
///
/// The import settings are what make the art work and are easy to lose by hand:
///   - 72 pixels per unit, so one cell of art is one grid cell;
///   - floor pivot at (0.5, 36/96) — the centre of the floor cell, not of the image — so the
///     headroom hangs above the collider instead of pushing the floor down half a cell;
///   - Full Rect mesh, without which a SpriteRenderer refuses Tiled draw mode.
///
/// Re-running is safe and idempotent: it re-applies the import settings and overwrites both
/// prefabs. Floors and switches already placed in scenes keep their own length, start state
/// and targets — those are instance overrides on top of the prefab.
/// </summary>
public static class ElectrifiedFloorBuilder
{
    private const string k_SpriteFolder = "Assets/MainGame/Sprites/ElectrifiedFloor";
    private const string k_FloorOff = "ElectricFloor_Off";
    private const string k_FloorOnPrefix = "ElectricFloor_On_F";
    private const int k_FloorOnFrames = 4;
    private const string k_SwitchOff = "PowerSwitch_Off";
    private const string k_SwitchOn = "PowerSwitch_On";

    private const string k_PrefabFolder = "Assets/MainGame/Prefabs/ElectrifiedFloor";
    private const string k_FloorPrefabPath = k_PrefabFolder + "/ElectrifiedFloor.prefab";
    private const string k_SwitchPrefabPath = k_PrefabFolder + "/PowerSwitch.prefab";

    // The "Press E" prompt is copied from the spike switch so every switch prompts alike.
    private const string k_PromptSourcePrefab = "Assets/MainGame/Prefabs/ToggleSpike/SpikeSwitch.prefab";
    private const string k_PromptChildName = "Press";

    private const int k_PixelsPerUnit = 72;

    // Centre of the 72 px floor cell inside the 96 px image, measured from the bottom.
    private static readonly Vector2 k_FloorPivot = new Vector2(0.5f, 36f / 96f);

    // URP's Sprite-Lit-Default — what the level's tiles, bricks and conveyor render with.
    private const string k_LitSpriteMaterialGuid = "a97c105638bdf8b4a8650670310a4cd3";

    // The floor must be stood on, and the player finds it with its ground probe.
    private const string k_GroundLayer = "Ground";

    // Above bricks (0), below the player (3-4) — same as the conveyor.
    private const int k_SortingOrder = 1;

    [MenuItem("Tools/Electrified Floor/Build Prefabs", priority = 0)]
    public static void BuildPrefabs()
    {
        Sprite floorOff = ImportSprite(k_FloorOff, k_FloorPivot);
        var floorOn = new List<Sprite>();
        for (int i = 0; i < k_FloorOnFrames; i++)
        {
            Sprite s = ImportSprite(k_FloorOnPrefix + i, k_FloorPivot);
            if (s != null) floorOn.Add(s);
        }

        Sprite switchOff = ImportSprite(k_SwitchOff, new Vector2(0.5f, 0.5f));
        Sprite switchOn = ImportSprite(k_SwitchOn, new Vector2(0.5f, 0.5f));

        if (floorOff == null || floorOn.Count == 0)
        {
            Debug.LogError($"[ElectrifiedFloor] Floor art missing in {k_SpriteFolder}. Export " +
                           $"{k_FloorOff} and {k_FloorOnPrefix}0..{k_FloorOnFrames - 1} from Figma first.");
            return;
        }

        EnsureFolder(k_PrefabFolder);

        Material litMaterial = AssetDatabase.LoadAssetAtPath<Material>(
            AssetDatabase.GUIDToAssetPath(k_LitSpriteMaterialGuid));

        BuildFloorPrefab(floorOff, floorOn, litMaterial);
        BuildSwitchPrefab(switchOff, switchOn, litMaterial);

        AssetDatabase.SaveAssets();
        Debug.Log($"[ElectrifiedFloor] Prefabs written to {k_PrefabFolder} " +
                  $"({floorOn.Count} ON frames).");
    }

    // --- Floor ------------------------------------------------------------------

    private static void BuildFloorPrefab(Sprite off, List<Sprite> on, Material material)
    {
        var root = new GameObject("ElectrifiedFloor");
        try
        {
            int layer = LayerMask.NameToLayer(k_GroundLayer);
            if (layer < 0)
                Debug.LogWarning($"[ElectrifiedFloor] No '{k_GroundLayer}' layer; the floor stays on " +
                                 "Default and the player will not be able to stand on it.");
            else
                root.layer = layer;

            root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.layer = root.layer;
            visual.transform.SetParent(root.transform, false);

            var renderer = visual.AddComponent<SpriteRenderer>();
            renderer.sprite = on[0];
            renderer.sortingOrder = k_SortingOrder;
            if (material != null) renderer.sharedMaterial = material;

            ElectrifiedFloor floor = root.AddComponent<ElectrifiedFloor>();
            var so = new SerializedObject(floor);
            so.FindProperty("m_Renderer").objectReferenceValue = renderer;
            so.FindProperty("m_OffSprite").objectReferenceValue = off;

            SerializedProperty frames = so.FindProperty("m_OnFrames");
            frames.arraySize = on.Count;
            for (int i = 0; i < on.Count; i++)
                frames.GetArrayElementAtIndex(i).objectReferenceValue = on[i];

            so.ApplyModifiedPropertiesWithoutUndo();

            // Lay out now rather than on first Awake, so the prefab looks right in the Project
            // window and when first dragged into a scene.
            floor.ApplyLayout();

            PrefabUtility.SaveAsPrefabAsset(root, k_FloorPrefabPath);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    // --- Switch -----------------------------------------------------------------

    private static void BuildSwitchPrefab(Sprite off, Sprite on, Material material)
    {
        if (off == null || on == null)
        {
            Debug.LogWarning($"[ElectrifiedFloor] Switch art missing ({k_SwitchOff}/{k_SwitchOn}); " +
                             "switch prefab not built.");
            return;
        }

        var root = new GameObject("PowerSwitch");
        try
        {
            var trigger = root.AddComponent<BoxCollider2D>();
            trigger.isTrigger = true;
            trigger.size = Vector2.one;

            GameObject offVisual = CreateSpriteChild(root.transform, "Visual_Off", off, material);
            GameObject onVisual = CreateSpriteChild(root.transform, "Visual_On", on, material);
            onVisual.SetActive(false);

            GameObject prompt = CopyPrompt(root.transform);

            ElectricFloorSwitch sw = root.AddComponent<ElectricFloorSwitch>();
            var so = new SerializedObject(sw);
            so.FindProperty("m_OffVisual").objectReferenceValue = offVisual;
            so.FindProperty("m_OnVisual").objectReferenceValue = onVisual;
            so.FindProperty("m_PromptUI").objectReferenceValue = prompt;
            so.ApplyModifiedPropertiesWithoutUndo();

            PrefabUtility.SaveAsPrefabAsset(root, k_SwitchPrefabPath);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    private static GameObject CreateSpriteChild(Transform parent, string name, Sprite sprite, Material material)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = sprite;
        renderer.sortingOrder = k_SortingOrder;
        if (material != null) renderer.sharedMaterial = material;
        return go;
    }

    // Copies the spike switch's prompt (sprite, animator, placement) as a plain child.
    private static GameObject CopyPrompt(Transform parent)
    {
        var source = AssetDatabase.LoadAssetAtPath<GameObject>(k_PromptSourcePrefab);
        Transform child = source != null ? source.transform.Find(k_PromptChildName) : null;
        if (child == null)
        {
            Debug.LogWarning($"[ElectrifiedFloor] No '{k_PromptChildName}' prompt in {k_PromptSourcePrefab}; " +
                             "the switch will have no 'Press E' prompt.");
            return null;
        }

        GameObject prompt = Object.Instantiate(child.gameObject, parent, false);
        prompt.name = k_PromptChildName;
        prompt.SetActive(false);
        return prompt;
    }

    // --- Import -----------------------------------------------------------------

    private static Sprite ImportSprite(string fileName, Vector2 pivot)
    {
        string path = $"{k_SpriteFolder}/{fileName}.png";
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null)
        {
            Debug.LogWarning($"[ElectrifiedFloor] Missing sprite {path}; skipped.");
            return null;
        }

        importer.textureType = TextureImporterType.Sprite;
        importer.spriteImportMode = SpriteImportMode.Single;
        importer.spritePixelsPerUnit = k_PixelsPerUnit;
        importer.spriteBorder = Vector4.zero;
        importer.mipmapEnabled = false;
        importer.alphaIsTransparency = true;
        importer.filterMode = FilterMode.Bilinear;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.textureCompression = TextureImporterCompression.Uncompressed;

        var settings = new TextureImporterSettings();
        importer.ReadTextureSettings(settings);
        settings.spriteMeshType = SpriteMeshType.FullRect;
        settings.spriteAlignment = (int)SpriteAlignment.Custom;
        settings.spritePivot = pivot;
        importer.SetTextureSettings(settings);

        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Sprite>(path);
    }

    private static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;

        string parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }
}
