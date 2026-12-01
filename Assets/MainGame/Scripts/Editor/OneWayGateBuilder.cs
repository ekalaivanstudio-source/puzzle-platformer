using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Builds the ready-to-place <see cref="OneWayGate"/> prefab.
///
/// Tools > One-Way Gate > Build Prefab. The gate is drawn from three sprites in
/// <see cref="k_SpriteFolder"/>:
///   - OneWayGate_Arrows: one cell of direction chevrons, drawn pointing RIGHT (72 x 72);
///   - OneWayGate_Flap:   the swinging flap, pivoted on its top edge, 9-sliced (16 x 72);
///   - OneWayGate_Rail:   the rail across the top and bottom of the gate (72 x 12).
///
/// Any of these that does not exist yet is DRAWN here as placeholder art, so the prefab works
/// out of the box. One that already exists is never overwritten — replace a PNG with final art
/// (same name, same orientation) and re-run the menu to rebuild the prefab around it.
///
/// Re-running is safe and idempotent: it re-applies the import settings and overwrites the
/// prefab. Gates already placed in scenes keep their own direction and height — those are
/// instance overrides on top of the prefab.
/// </summary>
public static class OneWayGateBuilder
{
    private const string k_SpriteFolder = "Assets/MainGame/Sprites/OneWayGate";
    private const string k_ArrowsPath = k_SpriteFolder + "/OneWayGate_Arrows.png";
    private const string k_FlapPath = k_SpriteFolder + "/OneWayGate_Flap.png";
    private const string k_RailPath = k_SpriteFolder + "/OneWayGate_Rail.png";

    private const string k_PrefabFolder = "Assets/MainGame/Prefabs/OneWayGate";
    private const string k_PrefabPath = k_PrefabFolder + "/OneWayGate.prefab";

    private const int k_PixelsPerUnit = 72;

    // URP's Sprite-Lit-Default — what the level's tiles, bricks and belts render with.
    private const string k_LitSpriteMaterialGuid = "a97c105638bdf8b4a8650670310a4cd3";

    // Behind the player (3-4) so Byte walks in front of the flap; chevrons behind the flap.
    private const int k_ArrowsOrder = 1;
    private const int k_GateOrder = 2;

    // Placeholder palette: dark gunmetal hardware with a cyan energy strip, matching the
    // chevrons' default tint on the component.
    private static readonly Color k_Metal = new Color32(0x3A, 0x46, 0x57, 0xFF);
    private static readonly Color k_MetalLight = new Color32(0x6B, 0x7C, 0x93, 0xFF);
    private static readonly Color k_MetalDark = new Color32(0x1E, 0x25, 0x30, 0xFF);
    private static readonly Color k_Energy = new Color32(0x5C, 0xFF, 0xD9, 0xFF);

    [MenuItem("Tools/One-Way Gate/Build Prefab", priority = 0)]
    public static void BuildPrefab()
    {
        EnsureFolder(k_SpriteFolder);
        EnsureFolder(k_PrefabFolder);

        bool drewAny = false;
        drewAny |= DrawIfMissing(k_ArrowsPath, DrawArrows);
        drewAny |= DrawIfMissing(k_FlapPath, DrawFlap);
        drewAny |= DrawIfMissing(k_RailPath, DrawRail);
        if (drewAny) AssetDatabase.Refresh();

        Sprite arrows = ImportSprite(k_ArrowsPath, new Vector2(0.5f, 0.5f), Vector4.zero);
        Sprite flap = ImportSprite(k_FlapPath, new Vector2(0.5f, 1f), new Vector4(0f, 6f, 0f, 6f));
        Sprite rail = ImportSprite(k_RailPath, new Vector2(0.5f, 0.5f), new Vector4(6f, 0f, 6f, 0f));

        if (arrows == null || flap == null || rail == null)
        {
            Debug.LogError("[OneWayGate] Could not load the gate sprites; prefab not built.");
            return;
        }

        var litMaterial = AssetDatabase.LoadAssetAtPath<Material>(
            AssetDatabase.GUIDToAssetPath(k_LitSpriteMaterialGuid));

        var root = new GameObject("OneWayGate");
        try
        {
            SpriteRenderer arrowsRenderer = AddSprite(root.transform, "Arrows", arrows, k_ArrowsOrder, litMaterial);
            SpriteRenderer topRail = AddSprite(root.transform, "TopRail", rail, k_GateOrder, litMaterial);
            SpriteRenderer bottomRail = AddSprite(root.transform, "BottomRail", rail, k_GateOrder, litMaterial);

            var hinge = new GameObject("Hinge").transform;
            hinge.SetParent(root.transform, false);
            SpriteRenderer flapRenderer = AddSprite(hinge, "Flap", flap, k_GateOrder, litMaterial);

            OneWayGate gate = root.AddComponent<OneWayGate>();
            var so = new SerializedObject(gate);
            so.FindProperty("m_Hinge").objectReferenceValue = hinge;
            so.FindProperty("m_Flap").objectReferenceValue = flapRenderer;
            so.FindProperty("m_Arrows").objectReferenceValue = arrowsRenderer;
            so.FindProperty("m_TopRail").objectReferenceValue = topRail;
            so.FindProperty("m_BottomRail").objectReferenceValue = bottomRail;
            so.ApplyModifiedPropertiesWithoutUndo();

            // Lay the art out now rather than on first Awake, so the prefab looks right in the
            // Project window and when first dragged into a scene.
            gate.ApplyLayout();

            PrefabUtility.SaveAsPrefabAsset(root, k_PrefabPath);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }

        Debug.Log($"[OneWayGate] Prefab written to {k_PrefabPath}.");
    }

    private static SpriteRenderer AddSprite(Transform parent, string name, Sprite sprite, int order, Material material)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = sprite;
        renderer.sortingOrder = order;
        if (material != null) renderer.sharedMaterial = material;
        return renderer;
    }

    // --- Import ---------------------------------------------------------------------

    // Full Rect mesh, because the arrows tile and the flap and rails 9-slice — a
    // SpriteRenderer refuses both draw modes on a tight mesh.
    private static Sprite ImportSprite(string path, Vector2 pivot, Vector4 border)
    {
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null) return null;

        importer.textureType = TextureImporterType.Sprite;
        importer.spriteImportMode = SpriteImportMode.Single;
        importer.spritePixelsPerUnit = k_PixelsPerUnit;
        importer.spriteBorder = border; // L, B, R, T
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

    // --- Placeholder art --------------------------------------------------------------
    //
    // Drawn as signed-distance shapes with one pixel of anti-aliasing, so the edges hold up at
    // the game's camera zoom without any source art.

    private delegate Texture2D Painter();

    private static bool DrawIfMissing(string path, Painter painter)
    {
        if (File.Exists(path)) return false;

        Texture2D tex = painter();
        File.WriteAllBytes(path, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
        Debug.Log($"[OneWayGate] Drew placeholder sprite {path}.");
        return true;
    }

    // Two chevrons pointing right, one each side of the flap, so the direction still reads
    // with the flap hanging down the middle of the cell.
    private static Texture2D DrawArrows()
    {
        const int size = 72;
        var px = new Color[size * size];
        const float half = 12f;    // half the chevron's height
        const float depth = 11f;   // how far the tip sits ahead of the arms
        const float stroke = 3.2f; // half the stroke width

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
            float d = float.MaxValue;
            foreach (float cx in new[] { 18f, 54f })
            {
                Vector2 tip = new Vector2(cx + depth * 0.5f, 36f);
                d = Mathf.Min(d, Segment(p, new Vector2(cx - depth * 0.5f, 36f + half), tip));
                d = Mathf.Min(d, Segment(p, new Vector2(cx - depth * 0.5f, 36f - half), tip));
            }
            float a = Coverage(d - stroke);
            px[y * size + x] = new Color(1f, 1f, 1f, a);
        }

        return Make(size, size, px);
    }

    // A rounded bar, gunmetal with a bevel, and a cyan energy strip down its middle.
    private static Texture2D DrawFlap()
    {
        const int w = 16, h = 72;
        var px = new Color[w * h];

        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
            float body = RoundedBox(p, new Vector2(w * 0.5f, h * 0.5f), new Vector2(6.5f, 35.5f), 4f);
            float a = Coverage(body);
            if (a <= 0f) continue;

            // Left-lit bevel across the width.
            float u = (p.x - 1.5f) / (w - 3f);
            Color c = Color.Lerp(k_MetalLight, k_MetalDark, Mathf.SmoothStep(0f, 1f, u));
            c = Color.Lerp(c, k_Metal, 0.35f);

            // Dark outline just inside the edge.
            c = Color.Lerp(c, k_MetalDark, Coverage(body + 1.6f) < 1f ? 0.8f : 0f);

            // Energy strip, stopping short of both ends.
            float strip = RoundedBox(p, new Vector2(w * 0.5f, h * 0.5f), new Vector2(1.5f, 27f), 1.5f);
            c = Color.Lerp(c, k_Energy, Coverage(strip));

            c.a = a;
            px[y * w + x] = c;
        }

        return Make(w, h, px);
    }

    // A rounded rail with a light top edge and a bolt at each end.
    private static Texture2D DrawRail()
    {
        const int w = 72, h = 12;
        var px = new Color[w * h];

        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
            float body = RoundedBox(p, new Vector2(w * 0.5f, h * 0.5f), new Vector2(35.5f, 5.5f), 4f);
            float a = Coverage(body);
            if (a <= 0f) continue;

            float v = p.y / h;
            Color c = Color.Lerp(k_MetalDark, k_MetalLight, Mathf.SmoothStep(0.1f, 0.95f, v));
            c = Color.Lerp(c, k_MetalDark, Coverage(body + 1.4f) < 1f ? 0.8f : 0f);

            float bolt = Mathf.Min(
                Vector2.Distance(p, new Vector2(7f, 6f)),
                Vector2.Distance(p, new Vector2(w - 7f, 6f))) - 1.8f;
            c = Color.Lerp(c, k_MetalLight, Coverage(bolt));

            c.a = a;
            px[y * w + x] = c;
        }

        return Make(w, h, px);
    }

    private static Texture2D Make(int w, int h, Color[] px)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        tex.SetPixels(px);
        tex.Apply();
        return tex;
    }

    // Fraction of a pixel inside a shape, from its signed distance (negative = inside).
    private static float Coverage(float signedDistance) => Mathf.Clamp01(0.5f - signedDistance);

    private static float Segment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
        return Vector2.Distance(p, a + ab * t);
    }

    private static float RoundedBox(Vector2 p, Vector2 centre, Vector2 halfSize, float radius)
    {
        Vector2 q = new Vector2(Mathf.Abs(p.x - centre.x), Mathf.Abs(p.y - centre.y)) - halfSize + Vector2.one * radius;
        Vector2 outside = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f));
        return outside.magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - radius;
    }

    private static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;

        string parent = Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
    }
}
