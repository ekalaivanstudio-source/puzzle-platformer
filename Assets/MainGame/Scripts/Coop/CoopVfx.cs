using System.Collections;
using UnityEngine;

/// <summary>
/// Small procedural effects for the co-op system, built from code so no asset is needed:
/// a ring that bursts outward, a soft glow disc, and a world-space text pop-up.
/// </summary>
public static class CoopVfx
{
    private static Sprite s_Ring;
    private static Sprite s_Disc;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        s_Ring = null;
        s_Disc = null;
    }

    /// <summary>A one-pixel-wide anti-aliased ring, 64 px across, one unit wide at scale 1.</summary>
    public static Sprite Ring => s_Ring != null ? s_Ring : (s_Ring = BuildCircle(ring: true));

    /// <summary>A soft radial glow, one unit wide at scale 1.</summary>
    public static Sprite Disc => s_Disc != null ? s_Disc : (s_Disc = BuildCircle(ring: false));

    private static Sprite BuildCircle(bool ring)
    {
        const int size = 64;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            name = ring ? "CoopRing" : "CoopDisc",
        };
        var px = new Color32[size * size];
        float c = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) / c;   // 0 centre, 1 edge
            float a;
            if (ring) a = Mathf.Clamp01(1f - Mathf.Abs(d - 0.88f) / 0.1f);
            else a = Mathf.Clamp01(1f - d) * Mathf.Clamp01(1f - d);
            px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
        }
        tex.SetPixels32(px);
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
    }

    /// <summary>A ring that grows from <paramref name="from"/> to <paramref name="to"/> units and fades.</summary>
    public static void Burst(MonoBehaviour host, Vector3 position, Color color, float from = 0.6f, float to = 2.6f, float duration = 0.45f)
    {
        if (host == null || !host.isActiveAndEnabled) return;
        var go = new GameObject("Coop Burst");
        go.transform.position = position;
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = Ring;
        sr.color = color;
        sr.sortingOrder = 450;
        host.StartCoroutine(BurstRoutine(go, sr, color, from, to, duration));
    }

    private static IEnumerator BurstRoutine(GameObject go, SpriteRenderer sr, Color color, float from, float to, float duration)
    {
        float t = 0f;
        while (t < duration && go != null)
        {
            t += Time.unscaledDeltaTime;
            float k = Mathf.Clamp01(t / duration);
            float s = Mathf.Lerp(from, to, 1f - (1f - k) * (1f - k));
            go.transform.localScale = new Vector3(s, s, 1f);
            sr.color = new Color(color.r, color.g, color.b, color.a * (1f - k));
            yield return null;
        }
        if (go != null) Object.Destroy(go);
    }

    /// <summary>A short line of text that rises and fades above <paramref name="position"/>.</summary>
    public static void Popup(MonoBehaviour host, Vector3 position, string text, Color color, float duration = 1.1f)
    {
        if (host == null || !host.isActiveAndEnabled) return;
        var go = new GameObject("Coop Popup");
        go.transform.position = position;
        var tmp = go.AddComponent<TMPro.TextMeshPro>();
        tmp.font = CoopUi.Font;
        tmp.text = text;
        tmp.fontSize = 3.2f;
        tmp.fontStyle = TMPro.FontStyles.Bold;
        tmp.alignment = TMPro.TextAlignmentOptions.Center;
        tmp.color = color;
        tmp.outlineWidth = 0.25f;
        tmp.outlineColor = new Color32(10, 10, 20, 255);
        tmp.rectTransform.sizeDelta = new Vector2(8f, 1.2f);
        tmp.sortingOrder = 520;
        host.StartCoroutine(PopupRoutine(go, tmp, color, duration));
    }

    private static IEnumerator PopupRoutine(GameObject go, TMPro.TextMeshPro tmp, Color color, float duration)
    {
        Vector3 start = go.transform.position;
        float t = 0f;
        while (t < duration && go != null)
        {
            t += Time.unscaledDeltaTime;
            float k = Mathf.Clamp01(t / duration);
            go.transform.position = start + Vector3.up * (0.7f * (1f - (1f - k) * (1f - k)));
            float pop = k < 0.15f ? Mathf.Lerp(0.6f, 1.1f, k / 0.15f) : Mathf.Lerp(1.1f, 1f, (k - 0.15f) / 0.2f);
            go.transform.localScale = Vector3.one * pop;
            tmp.color = new Color(color.r, color.g, color.b, k < 0.7f ? 1f : 1f - (k - 0.7f) / 0.3f);
            yield return null;
        }
        if (go != null) Object.Destroy(go);
    }
}
