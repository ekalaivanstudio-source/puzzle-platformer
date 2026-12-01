using UnityEditor;
using UnityEngine;

/// <summary>
/// Turns the pressure-plate art exported from Figma into a ready-to-place
/// <see cref="PressurePlate"/> prefab.
///
/// The art lives in the Figma file "RE RE RE", section "Pressure Plate": four 72 x 84 px frames
/// sharing one canvas so they line up with no offsets —
///   PressurePlate_Base    housing, slot and unlit lamp (the bottom 72 px are the cell);
///   PressurePlate_Pad     amber pad in its raised position (top 12 px sit above the floor);
///   PressurePlate_PadLit  the same pad, green, for while it is held down;
///   PressurePlate_LampOn  the lit lamp, overlaid on the base while pressed.
/// Export them at 1x into <see cref="k_SpriteFolder"/> and run Tools > Pressure Plate > Build Prefab.
///
/// Import settings that matter: 72 pixels per unit (one cell of art is one grid cell) and a
/// pivot at the centre of the bottom 72 px, so the root sits on the cell centre and the raised
/// pad pokes above the floor.
///
/// Re-running is safe and idempotent: it re-applies the import settings and overwrites the
/// prefab. Plates already placed in scenes keep their own targets as instance overrides.
/// </summary>
public static class PressurePlateBuilder
{
    private const string k_SpriteFolder = "Assets/MainGame/Sprites/PressurePlate";
    private const string k_PrefabFolder = "Assets/MainGame/Prefabs/PressurePlate";
    private const string k_PrefabPath = k_PrefabFolder + "/PressurePlate.prefab";

    private const int k_PixelsPerUnit = 72;
    private const float k_ArtHeight = 84f;
    private const float k_CellPixels = 72f;

    // URP's Sprite-Lit-Default, same as the conveyor and the level's tiles.
    private const string k_LitSpriteMaterialGuid = "a97c105638bdf8b4a8650670310a4cd3";

    // A floor tile: stood on by the player's ground probe and pushed across by bricks.
    private const string k_GroundLayer = "Ground";

    // Base with the belt (1); pad and lamp just above it, still below the player (3-4).
    private const int k_BaseOrder = 1;
    private const int k_PartOrder = 2;

    [MenuItem("Tools/Pressure Plate/Build Prefab", priority = 0)]
    public static void BuildPrefab()
    {
        Sprite baseSprite = ImportSprite("PressurePlate_Base");
        Sprite padSprite = ImportSprite("PressurePlate_Pad");
        Sprite padLitSprite = ImportSprite("PressurePlate_PadLit");
        Sprite lampSprite = ImportSprite("PressurePlate_LampOn");

        if (baseSprite == null || padSprite == null)
        {
            Debug.LogError($"[PressurePlate] Base or Pad art missing in {k_SpriteFolder}. " +
                           "Export the 'Pressure Plate' frames from Figma first.");
            return;
        }

        EnsureFolder(k_PrefabFolder);

        var material = AssetDatabase.LoadAssetAtPath<Material>(
            AssetDatabase.GUIDToAssetPath(k_LitSpriteMaterialGuid));

        var root = new GameObject("PressurePlate");
        try
        {
            int layer = LayerMask.NameToLayer(k_GroundLayer);
            if (layer < 0)
                Debug.LogWarning($"[PressurePlate] No '{k_GroundLayer}' layer; the plate stays on " +
                                 "Default and cannot be stood on.");
            else
                root.layer = layer;

            var collider = root.AddComponent<BoxCollider2D>();
            collider.size = Vector2.one * GridWorld.CellSize;
            collider.offset = Vector2.zero;

            AddPart(root, "Base", baseSprite, k_BaseOrder, material);
            SpriteRenderer pad = AddPart(root, "Pad", padSprite, k_PartOrder, material);
            SpriteRenderer lamp = lampSprite != null
                ? AddPart(root, "LampOn", lampSprite, k_PartOrder, material)
                : null;

            PressurePlate plate = root.AddComponent<PressurePlate>();
            var so = new SerializedObject(plate);
            so.FindProperty("m_Pad").objectReferenceValue = pad;
            so.FindProperty("m_PadIdleSprite").objectReferenceValue = padSprite;
            so.FindProperty("m_PadPressedSprite").objectReferenceValue = padLitSprite;
            so.FindProperty("m_LampOn").objectReferenceValue = lamp != null ? lamp.gameObject : null;
            so.ApplyModifiedPropertiesWithoutUndo();

            if (lamp != null) lamp.gameObject.SetActive(false);

            PrefabUtility.SaveAsPrefabAsset(root, k_PrefabPath);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }

        Debug.Log($"[PressurePlate] Prefab written to {k_PrefabPath}.");
    }

    private static SpriteRenderer AddPart(GameObject root, string name, Sprite sprite, int order, Material material)
    {
        var go = new GameObject(name);
        go.layer = root.layer;
        go.transform.SetParent(root.transform, false);

        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = sprite;
        renderer.sortingOrder = order;
        if (material != null) renderer.sharedMaterial = material;
        return renderer;
    }

    private static Sprite ImportSprite(string name)
    {
        string path = $"{k_SpriteFolder}/{name}.png";
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null)
        {
            Debug.LogWarning($"[PressurePlate] Missing {path}.");
            return null;
        }

        importer.textureType = TextureImporterType.Sprite;
        importer.spriteImportMode = SpriteImportMode.Single;
        importer.spritePixelsPerUnit = k_PixelsPerUnit;
        importer.mipmapEnabled = false;
        importer.alphaIsTransparency = true;
        importer.filterMode = FilterMode.Bilinear;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.textureCompression = TextureImporterCompression.Uncompressed;

        var settings = new TextureImporterSettings();
        importer.ReadTextureSettings(settings);
        settings.spriteAlignment = (int)SpriteAlignment.Custom;
        // Centre of the bottom 72 px — the cell — measured from the bottom of the 84 px canvas.
        settings.spritePivot = new Vector2(0.5f, (k_CellPixels * 0.5f) / k_ArtHeight);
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
