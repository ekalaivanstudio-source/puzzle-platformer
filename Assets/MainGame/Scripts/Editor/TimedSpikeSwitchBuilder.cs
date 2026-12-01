using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Builds the "delayed spike" switch: a copy of SpikeSwitch.prefab set to
/// <see cref="SpikeToggleSwitch.SwitchMode.Timed"/>, with a countdown bar above it.
///
/// Menu: Tools/Spikes/Build Timed Spike Switch. Safe to re-run — it overwrites
/// TimedSpikeSwitch.prefab from the current SpikeSwitch.prefab each time.
///
/// Placing it: drop the prefab in a level, drag the spikes it should drop into
/// "Target Spikes", and set "Disable Duration" (seconds) per instance.
/// </summary>
public static class TimedSpikeSwitchBuilder
{
    private const string k_Folder = "Assets/MainGame/Prefabs/ToggleSpike";
    private const string k_SourcePrefab = k_Folder + "/SpikeSwitch.prefab";
    private const string k_OutputPrefab = k_Folder + "/TimedSpikeSwitch.prefab";
    private const string k_BarSpritePath = "Assets/MainGame/Sprites/Spikes/TimerBar.png";

    private const float k_DefaultDuration = 3f;

    // Bar layout, in the switch's local units (the switch is one grid cell).
    private const float k_BarWidth = 0.8f;
    private const float k_BarHeight = 0.09f;
    private const float k_BarY = 0.62f;
    private static readonly Color k_TrackColor = new Color(0.08f, 0.08f, 0.1f, 0.75f);
    private static readonly Color k_FillColor = new Color(1f, 0.78f, 0.2f, 1f);

    [MenuItem("Tools/Spikes/Build Timed Spike Switch")]
    public static void Build()
    {
        if (AssetDatabase.LoadAssetAtPath<GameObject>(k_SourcePrefab) == null)
        {
            Debug.LogError($"[TimedSpikeSwitch] Source prefab missing: {k_SourcePrefab}");
            return;
        }

        Sprite barSprite = EnsureBarSprite();

        GameObject root = PrefabUtility.LoadPrefabContents(k_SourcePrefab);
        try
        {
            root.name = "TimedSpikeSwitch";

            var sw = root.GetComponent<SpikeToggleSwitch>();
            if (sw == null)
            {
                Debug.LogError("[TimedSpikeSwitch] SpikeSwitch.prefab has no SpikeToggleSwitch.");
                return;
            }

            int baseOrder = root.TryGetComponent(out SpriteRenderer rootRenderer)
                ? rootRenderer.sortingOrder : 0;

            // Track (background) holds the fill so the two show/hide together.
            var track = new GameObject("TimerBar");
            track.transform.SetParent(root.transform, false);
            track.transform.localPosition = new Vector3(0f, k_BarY, 0f);
            AddBarRenderer(track, barSprite, k_TrackColor, baseOrder + 1,
                new Vector3(k_BarWidth + 0.06f, k_BarHeight + 0.06f, 1f));

            var fill = new GameObject("Fill");
            fill.transform.SetParent(track.transform, false);
            AddBarRenderer(fill, barSprite, k_FillColor, baseOrder + 2,
                new Vector3(k_BarWidth, k_BarHeight, 1f));

            var so = new SerializedObject(sw);
            so.FindProperty("m_Mode").enumValueIndex = (int)SpikeToggleSwitch.SwitchMode.Timed;
            so.FindProperty("m_DisableDuration").floatValue = k_DefaultDuration;
            so.FindProperty("m_TimerBar").objectReferenceValue = fill.transform;
            so.FindProperty("m_TimerBarRoot").objectReferenceValue = track;
            so.ApplyModifiedPropertiesWithoutUndo();

            track.SetActive(false); // hidden until a press starts the timer

            PrefabUtility.SaveAsPrefabAsset(root, k_OutputPrefab);
            Debug.Log($"[TimedSpikeSwitch] Prefab written to {k_OutputPrefab}.");
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
    }

    private static void AddBarRenderer(GameObject go, Sprite sprite, Color color, int order, Vector3 scale)
    {
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = sprite;
        sr.color = color;
        sr.sortingOrder = order;
        go.transform.localScale = scale;
    }

    // A plain white square, 1 world unit across, so the bar is sized purely by scale.
    private static Sprite EnsureBarSprite()
    {
        var existing = AssetDatabase.LoadAssetAtPath<Sprite>(k_BarSpritePath);
        if (existing != null) return existing;

        const int size = 4;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        var pixels = new Color32[size * size];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
        tex.SetPixels32(pixels);
        tex.Apply();

        Directory.CreateDirectory(Path.GetDirectoryName(k_BarSpritePath));
        File.WriteAllBytes(k_BarSpritePath, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
        AssetDatabase.ImportAsset(k_BarSpritePath, ImportAssetOptions.ForceSynchronousImport);

        var importer = (TextureImporter)AssetImporter.GetAtPath(k_BarSpritePath);
        importer.textureType = TextureImporterType.Sprite;
        importer.spriteImportMode = SpriteImportMode.Single;
        importer.spritePixelsPerUnit = size;
        importer.filterMode = FilterMode.Point;
        importer.mipmapEnabled = false;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.SaveAndReimport();

        return AssetDatabase.LoadAssetAtPath<Sprite>(k_BarSpritePath);
    }
}
