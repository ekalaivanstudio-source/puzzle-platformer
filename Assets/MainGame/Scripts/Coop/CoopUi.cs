using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Builds the co-op overlays (mode menu, two-player queue HUD) from code, so a co-op level
/// needs no extra prefab. Text uses the game's own pixel font when a loaded scene already
/// references it, and TextMesh Pro's default font otherwise.
/// </summary>
public static class CoopUi
{
    public static readonly Color Panel = new Color(0.06f, 0.07f, 0.11f, 0.92f);
    public static readonly Color PanelEdge = new Color(1f, 1f, 1f, 0.10f);
    public static readonly Color Dim = new Color(0.62f, 0.66f, 0.75f, 1f);
    public static readonly Color Locked = new Color(0.40f, 0.42f, 0.48f, 1f);

    private static TMP_FontAsset s_Font;
    private const float k_PixelFontScale = 0.68f;

    /// <summary>The game's pixel font if loaded, else TMP's default.</summary>
    public static TMP_FontAsset Font
    {
        get
        {
            if (s_Font != null) return s_Font;
            TMP_FontAsset fallback = null;
            foreach (TMP_FontAsset f in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
            {
                if (f == null) continue;
                if (f.name == "Pixel-Noir SDF") { s_Font = f; break; }
                if (fallback == null && f.name.StartsWith("Pixel-Noir")) fallback = f;
            }
            if (s_Font == null) s_Font = fallback != null ? fallback : TMP_Settings.defaultFontAsset;
            return s_Font;
        }
    }

    /// <summary>A screen-space canvas scaled for 1920×1080, drawn above the game HUD.</summary>
    public static Canvas Canvas(Transform parent, string name, int sortingOrder)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = sortingOrder;
        var scaler = go.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;
        go.AddComponent<GraphicRaycaster>();
        return canvas;
    }

    public static RectTransform Rect(Transform parent, string name)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return (RectTransform)go.transform;
    }

    /// <summary>Anchors a rect at <paramref name="anchor"/> (0..1) with a pixel size and offset.</summary>
    public static RectTransform Place(RectTransform rt, Vector2 anchor, Vector2 size, Vector2 offset, Vector2? pivot = null)
    {
        rt.anchorMin = rt.anchorMax = anchor;
        rt.pivot = pivot ?? anchor;
        rt.sizeDelta = size;
        rt.anchoredPosition = offset;
        return rt;
    }

    /// <summary>Stretches a rect over its parent with a margin.</summary>
    public static RectTransform Fill(RectTransform rt, float margin = 0f)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(margin, margin);
        rt.offsetMax = new Vector2(-margin, -margin);
        return rt;
    }

    public static Image Box(Transform parent, string name, Color color)
    {
        RectTransform rt = Rect(parent, name);
        var img = rt.gameObject.AddComponent<Image>();
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    /// <summary>A filled panel with a thin coloured outline.</summary>
    // A filled box with a border drawn as four thin strips just outside it. (uGUI's Outline
    // effect is no use here: on a filled Image it draws whole shifted copies of the box, so an
    // opaque edge colour paints over the entire fill.)
    public static Image Frame(Transform parent, string name, Color fill, Color edge, float edgeWidth = 3f)
    {
        Image bg = Box(parent, name, fill);
        float w = edgeWidth;
        Edge(bg, "Edge T", new Vector2(0, 1), new Vector2(1, 1), new Vector2(-w, 0), new Vector2(w, w), edge);
        Edge(bg, "Edge B", new Vector2(0, 0), new Vector2(1, 0), new Vector2(-w, -w), new Vector2(w, 0), edge);
        Edge(bg, "Edge L", new Vector2(0, 0), new Vector2(0, 1), new Vector2(-w, 0), new Vector2(0, 0), edge);
        Edge(bg, "Edge R", new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 0), new Vector2(w, 0), edge);
        return bg;
    }

    private static void Edge(Image frame, string name, Vector2 aMin, Vector2 aMax, Vector2 oMin, Vector2 oMax, Color c)
    {
        Image e = Box(frame.transform, name, c);
        RectTransform rt = e.rectTransform;
        rt.anchorMin = aMin; rt.anchorMax = aMax;
        rt.offsetMin = oMin; rt.offsetMax = oMax;
        e.raycastTarget = false;
    }

    /// <summary>Recolours the border of a box made by <see cref="Frame"/>.</summary>
    public static void SetEdge(Image frame, Color c)
    {
        if (frame == null) return;
        Transform t = frame.transform;
        for (int i = 0; i < t.childCount; i++)
        {
            Transform ch = t.GetChild(i);
            if (ch.name.StartsWith("Edge ") && ch.TryGetComponent(out Image e)) e.color = c;
        }
    }

    public static TextMeshProUGUI Text(Transform parent, string name, string text, float size, Color color,
                                       TextAlignmentOptions align = TextAlignmentOptions.Center)
    {
        RectTransform rt = Rect(parent, name);
        var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
        t.font = Font;
        t.text = text;
        // Pixel-Noir's glyphs come out about 1.5x the nominal size, and its line metrics
        // under-report that, so TMP's auto-size alone never shrinks them. Sizes in the co-op
        // UI are written for a normal font; scale them for this one.
        if (Font != null && Font.name.StartsWith("Pixel-Noir")) size *= k_PixelFontScale;
        t.fontSize = size;
        t.color = color;
        t.alignment = align;
        t.textWrappingMode = TextWrappingModes.Normal;
        t.overflowMode = TextOverflowModes.Overflow;
        // The pixel font draws far taller than its point size; let every label shrink to
        // the box it was given rather than spill over its neighbours.
        t.enableAutoSizing = true;
        t.fontSizeMax = size;
        t.fontSizeMin = Mathf.Max(8f, size * 0.3f);
        // Centre on the glyphs themselves: the font's line metrics sit them high in the box.
        if (t.verticalAlignment == VerticalAlignmentOptions.Middle)
            t.verticalAlignment = VerticalAlignmentOptions.Geometry;
        t.raycastTarget = false;
        return t;
    }

    /// <summary>Hex for TMP rich text, e.g. "#FFD940".</summary>
    public static string Hex(Color c) => "#" + ColorUtility.ToHtmlStringRGB(c);

    /// <summary>The name a robot goes by: its ability's display name, else "BYTE".</summary>
    public static string RobotName(PlayerController p)
    {
        RobotAbility a = p != null ? RobotAbility.Of(p) : null;
        if (a != null && a.Type != RobotAbilityType.None) return a.DisplayName;
        // A second plain robot is Byte's twin; numbering it keeps "BYTE and BYTE" out of the UI.
        PlayerParty party = PlayerParty.Coop;
        return party != null && party.IndexOf(p) > 0 ? "BYTE 2" : "BYTE";
    }

    /// <summary>The colour of a robot's row and name tag (GDD: P1 yellow, P2 blue).</summary>
    public static Color SlotColor(PlayerParty party, int slot)
    {
        if (party != null && slot < party.Members.Count)
        {
            RobotAbility a = RobotAbility.Of(party.Members[slot]);
            if (a != null && a.Type != RobotAbilityType.None) return a.Color;
        }
        // P2's default matches the green the co-op sample tints a plain Player 2 with.
        return slot == 0 ? new Color(1.00f, 0.85f, 0.25f) : new Color(0.50f, 1.00f, 0.55f);
    }
}
