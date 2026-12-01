using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Turns the conveyor art exported from Figma into a ready-to-place <see cref="ConveyorBelt"/>
/// prefab.
///
/// The art lives in the Figma file "RE RE RE", section "Conveyor Belt": six frames named
/// Conveyor_F0..F5, each a 216 x 72 px strip — left cap | tiling middle | right cap, one 72 px
/// cell each — with the tread stepped 6 px and the rollers turned 20 degrees per frame, so the
/// six loop seamlessly. Export them at 1x into <see cref="k_SpriteFolder"/> and run
/// Tools > Conveyor Belt > Build Prefab.
///
/// The import settings are what make the art work and are easy to lose by hand:
///   - 72 pixels per unit, so one cell of art is one grid cell;
///   - a 72 px border on the left and right, so the caps stay fixed and only the middle
///     repeats when the renderer is stretched to the belt's length;
///   - Full Rect mesh, without which a SpriteRenderer refuses Tiled draw mode.
///
/// Re-running is safe and idempotent: it re-applies the import settings and overwrites the
/// prefab, and touches nothing else. Belts already placed in scenes keep their own direction,
/// length and speed — those are instance overrides on top of the prefab.
/// </summary>
public static class ConveyorBeltBuilder
{
    private const string k_SpriteFolder = "Assets/MainGame/Sprites/ConveyorBelt";
    private const string k_FramePrefix = "Conveyor_F";
    private const int k_FrameCount = 6;

    private const string k_PrefabFolder = "Assets/MainGame/Prefabs/ConveyorBelt";
    private const string k_PrefabPath = k_PrefabFolder + "/ConveyorBelt.prefab";

    private const int k_PixelsPerUnit = 72;
    private const int k_CapPixels = 72;

    // URP's Sprite-Lit-Default — what the level's tiles and bricks render with, so the belt
    // picks up the same 2D lighting. Lives in the package cache rather than in Assets.
    private const string k_LitSpriteMaterialGuid = "a97c105638bdf8b4a8650670310a4cd3";

    // Same layer the level's ground is on, and one of the player's ground layers — the belt
    // has to be stood on, and the player finds it with its ground probe.
    private const string k_GroundLayer = "Ground";

    // Above bricks (0), below the player (3-4).
    private const int k_SortingOrder = 1;

    [MenuItem("Tools/Conveyor Belt/Build Prefab", priority = 0)]
    public static void BuildPrefab()
    {
        List<Sprite> frames = ImportFrames();
        if (frames.Count == 0)
        {
            Debug.LogError($"[ConveyorBelt] No frames found in {k_SpriteFolder}. Export " +
                           $"{k_FramePrefix}0..{k_FrameCount - 1} from Figma first.");
            return;
        }

        EnsureFolder(k_PrefabFolder);

        var root = new GameObject("ConveyorBelt");
        try
        {
            int layer = LayerMask.NameToLayer(k_GroundLayer);
            if (layer < 0)
                Debug.LogWarning($"[ConveyorBelt] No '{k_GroundLayer}' layer; the belt stays on " +
                                 "Default and the player will not be able to stand on it.");
            else
                root.layer = layer;

            root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.layer = root.layer;
            visual.transform.SetParent(root.transform, false);

            var renderer = visual.AddComponent<SpriteRenderer>();
            renderer.sprite = frames[0];
            renderer.sortingOrder = k_SortingOrder;

            var material = AssetDatabase.LoadAssetAtPath<Material>(
                AssetDatabase.GUIDToAssetPath(k_LitSpriteMaterialGuid));
            if (material != null) renderer.sharedMaterial = material;

            ConveyorBelt belt = root.AddComponent<ConveyorBelt>();
            var so = new SerializedObject(belt);
            so.FindProperty("m_Renderer").objectReferenceValue = renderer;

            SerializedProperty frameArray = so.FindProperty("m_Frames");
            frameArray.arraySize = frames.Count;
            for (int i = 0; i < frames.Count; i++)
                frameArray.GetArrayElementAtIndex(i).objectReferenceValue = frames[i];

            so.ApplyModifiedPropertiesWithoutUndo();

            // Lay the collider and tiled renderer out now rather than on first Awake, so the
            // prefab looks right in the Project window and when first dragged into a scene.
            belt.ApplyLayout();

            PrefabUtility.SaveAsPrefabAsset(root, k_PrefabPath);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }

        Debug.Log($"[ConveyorBelt] Prefab written to {k_PrefabPath} with {frames.Count} frames.");
    }

    // Applies the import settings to every frame that exists, in order, and returns the
    // sprites. Missing frames are reported and skipped so a partial export still builds.
    private static List<Sprite> ImportFrames()
    {
        var sprites = new List<Sprite>();

        for (int i = 0; i < k_FrameCount; i++)
        {
            string path = $"{k_SpriteFolder}/{k_FramePrefix}{i}.png";
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null)
            {
                Debug.LogWarning($"[ConveyorBelt] Missing frame {path}; skipped.");
                continue;
            }

            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.spritePixelsPerUnit = k_PixelsPerUnit;
            importer.spritePivot = new Vector2(0.5f, 0.5f);
            importer.spriteBorder = new Vector4(k_CapPixels, 0f, k_CapPixels, 0f); // L, B, R, T
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.filterMode = FilterMode.Bilinear;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.textureCompression = TextureImporterCompression.Uncompressed;

            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            settings.spriteMeshType = SpriteMeshType.FullRect;
            settings.spriteAlignment = (int)SpriteAlignment.Center;
            importer.SetTextureSettings(settings);

            importer.SaveAndReimport();

            Sprite sprite = AssetDatabase.LoadAssetAtPath<Sprite>(path);
            if (sprite != null) sprites.Add(sprite);
        }

        return sprites;
    }

    private static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;

        string parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }
}
