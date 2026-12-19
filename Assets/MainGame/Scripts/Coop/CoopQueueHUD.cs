using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// The co-op command HUD: one row of command slots per robot, P1 above P2, each in its robot's
/// colour (GDD: P1 yellow, P2 blue). It replaces the single-row HUD in every co-op level, so
/// both queues are always visible — including the partner's queue online.
///
/// Each row shows: who plays it ("P1 BYTE", and in two-player modes the keys or controller
/// it is on), its command slots, and its state —
///   • Solo:            the row being typed for is lit; SHIFT / LB switches.
///   • Two players:     "ENTER TO CONFIRM" → "READY"; the run starts when both read READY.
///   • While running:   the command each robot is on is filled.
/// Above each robot a name tag ("P1 BYTE", "P2 PIXEL") says who is who.
/// </summary>
public class CoopQueueHUD : MonoBehaviour
{
    private const float k_SlotSize = 64f;
    private const float k_SlotGap = 10f;
    private const float k_RowHeight = 92f;

    private sealed class Row
    {
        public RectTransform Root;
        public Image Panel;
        public TextMeshProUGUI Name, Device, State;
        public readonly List<Image> Slots = new List<Image>();
        public readonly List<Image> Icons = new List<Image>();
        public readonly List<TextMeshProUGUI> Glyphs = new List<TextMeshProUGUI>();
        public float FlashUntil;
        public string FlashText;
        public float Pulse;
    }

    private readonly List<Row> m_Rows = new List<Row>();
    private Canvas m_Canvas;
    private CanvasGroup m_Group;
    private RectTransform m_Stack;
    private TextMeshProUGUI m_Banner;
    private PlayerInputUIHelper m_LegacyHud;
    private int m_BuiltSlots = -1;
    private int m_BuiltRows = -1;
    private readonly List<TextMeshPro> m_Tags = new List<TextMeshPro>();
    private bool m_LegacyHidden;

    public static CoopQueueHUD Ensure(Transform parent)
    {
        var existing = parent.GetComponentInChildren<CoopQueueHUD>(true);
        if (existing != null) return existing;
        var go = new GameObject("Co-op Queue HUD");
        go.transform.SetParent(parent, false);
        return go.AddComponent<CoopQueueHUD>();
    }

    // ─── Lifecycle ───────────────────────────────────────────────────────────────

    private void Awake()
    {
        m_Canvas = CoopUi.Canvas(transform, "Co-op Queue Canvas", 600);
        m_Group = m_Canvas.gameObject.AddComponent<CanvasGroup>();
        m_Group.blocksRaycasts = false;

        m_Stack = CoopUi.Rect(m_Canvas.transform, "Rows");
        CoopUi.Place(m_Stack, new Vector2(0.5f, 0f), new Vector2(1400, 2 * k_RowHeight + 12), new Vector2(0, 52), new Vector2(0.5f, 0f));

        m_Banner = CoopUi.Text(m_Canvas.transform, "Banner", "", 34, Color.white);
        CoopUi.Place(m_Banner.rectTransform, new Vector2(0.5f, 0f), new Vector2(1400, 50), new Vector2(0, 2 * k_RowHeight + 52), new Vector2(0.5f, 0f));
        m_Banner.outlineWidth = 0.2f;
        m_Banner.outlineColor = new Color32(0, 0, 0, 255);
    }

    private void OnEnable()
    {
        LocalCoopInput.SeatFeedback += OnSeatFeedback;
        PlayerParty.ReadyChanged += OnReadyChanged;
        RobotAbility.Activated += OnAbilityActivated;
    }

    private void OnDisable()
    {
        LocalCoopInput.SeatFeedback -= OnSeatFeedback;
        PlayerParty.ReadyChanged -= OnReadyChanged;
        RobotAbility.Activated -= OnAbilityActivated;
        if (m_LegacyHidden && m_LegacyHud != null) m_LegacyHud.SetRowVisible(true);
        m_LegacyHidden = false;
    }

    private void OnDestroy()
    {
        foreach (TextMeshPro t in m_Tags) if (t != null) Destroy(t.gameObject);
    }

    private void OnSeatFeedback(int slot, string message)
    {
        if (slot < 0 || slot >= m_Rows.Count) return;
        m_Rows[slot].FlashText = message;
        m_Rows[slot].FlashUntil = Time.unscaledTime + 1.2f;
        m_Rows[slot].Pulse = 1f;
    }

    private void OnReadyChanged()
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null) return;
        for (int i = 0; i < m_Rows.Count; i++)
            if (party.IsReady(i)) m_Rows[i].Pulse = 1f;
    }

    private void OnAbilityActivated(RobotAbility ability, string label)
    {
        PlayerParty party = PlayerParty.Coop;
        if (party == null) return;
        PlayerController p = ability.GetComponent<PlayerController>();
        int slot = p != null ? party.IndexOf(p) : -1;
        if (slot >= 0 && slot < m_Rows.Count) m_Rows[slot].Pulse = 1f;
    }

    // ─── Per frame ───────────────────────────────────────────────────────────────

    private void LateUpdate()
    {
        PlayerParty party = PlayerParty.Coop;
        SequenceManager seq = SequenceManager.Instance;
        bool show = party != null && seq != null;

        m_Group.alpha = show && !CoopModeMenu.IsOpen ? 1f : 0f;
        HideLegacy(show);
        if (!show)
        {
            foreach (TextMeshPro t in m_Tags) if (t != null) t.gameObject.SetActive(false);
            return;
        }

        int rows = Mathf.Min(party.Members.Count, 2);
        if (rows != m_BuiltRows || seq.MaxLength != m_BuiltSlots) BuildRows(party, rows, seq.MaxLength);

        bool twoPlayer = CoopSession.EachPlayerOwnsARobot;
        bool online = CoopSession.IsOnline;
        bool busy = party.IsBusy;
        CoopNetSession net = CoopNetSession.Instance;

        for (int r = 0; r < rows; r++)
        {
            Row row = m_Rows[r];
            PlayerController member = party.Members[r];
            Color c = CoopUi.SlotColor(party, r);
            IReadOnlyList<ActionTypeEnum> q = seq.GetSequence(r);
            int running = member != null ? member.CurrentCommandIndex : -1;

            // Name + device
            string who = $"P{r + 1}  {CoopUi.RobotName(member)}";
            if (online && net != null) who += r == net.LocalSlot ? "  <size=70%>(YOU)</size>" : "  <size=70%>(PARTNER)</size>";
            row.Name.text = who;
            row.Name.color = c;
            row.Device.text = CoopSession.IsLocalTwoPlayer && LocalCoopInput.Instance != null
                ? LocalCoopInput.Instance.SeatLabel(r)
                : online ? (net != null && r == net.LocalSlot ? "YOUR KEYS / PAD" : "ONLINE")
                : (r == party.ActiveIndex ? "TYPING  ·  SHIFT / LB SWITCH" : "SHIFT / LB TO TYPE HERE");

            // Slots
            for (int i = 0; i < row.Slots.Count; i++)
            {
                bool filled = q != null && i < q.Count;
                bool now = busy && i == running;
                bool done = busy && running >= 0 && i < running;
                Image slot = row.Slots[i];
                slot.color = now ? c
                           : filled ? new Color(c.r * 0.35f, c.g * 0.35f, c.b * 0.35f, done ? 0.55f : 0.95f)
                           : new Color(1f, 1f, 1f, 0.07f);
                CoopUi.SetEdge(slot, filled ? new Color(c.r, c.g, c.b, done ? 0.4f : 1f) : new Color(1f, 1f, 1f, 0.12f));
                slot.rectTransform.localScale = Vector3.one * (now ? 1.12f : 1f);

                SetIcon(row, i, filled ? q[i] : (ActionTypeEnum?)null, now ? new Color(0.08f, 0.08f, 0.12f) : Color.white, done ? 0.5f : 1f);
            }

            // State badge
            string state;
            Color stateColor;
            bool flash = Time.unscaledTime < row.FlashUntil && !string.IsNullOrEmpty(row.FlashText);
            if (busy)
            {
                state = running >= 0 ? "RUNNING" : (member != null && member.IsDead ? "FAILED" : "DONE");
                stateColor = CoopUi.Dim;
            }
            else if (flash)
            {
                state = row.FlashText;
                stateColor = row.FlashText == "READY" ? new Color(0.45f, 1f, 0.55f) : new Color(1f, 0.55f, 0.4f);
            }
            else if (twoPlayer)
            {
                bool ready = party.IsReady(r);
                state = ready ? "READY" : (online && net != null && r != net.LocalSlot ? "TYPING..." : ConfirmHint(r));
                stateColor = ready ? new Color(0.45f, 1f, 0.55f) : CoopUi.Dim;
            }
            else
            {
                state = r == party.ActiveIndex ? "ENTER  RUN ALL" : "";
                stateColor = CoopUi.Dim;
            }
            row.State.text = state;
            row.State.color = stateColor;

            // Panel: lit for the row being typed (solo) or a ready row; pulses on events.
            bool lit = !busy && (twoPlayer ? party.IsReady(r) : r == party.ActiveIndex);
            row.Pulse = Mathf.MoveTowards(row.Pulse, 0f, Time.unscaledDeltaTime * 2.5f);
            float a = (lit ? 0.22f : 0.08f) + row.Pulse * 0.25f;
            row.Panel.color = new Color(c.r * 0.25f, c.g * 0.25f, c.b * 0.25f, 0.85f) + new Color(c.r, c.g, c.b, 0f) * a;
            CoopUi.SetEdge(row.Panel, new Color(c.r, c.g, c.b, lit ? 1f : 0.35f + row.Pulse * 0.6f));
            row.Root.localScale = Vector3.one * (1f + row.Pulse * 0.03f);
        }

        // Banner: the handshake, spelled out.
        m_Banner.text = Banner(party, busy, twoPlayer, online, net);

        UpdateTags(party, rows);
    }

    private static string ConfirmHint(int slot)
    {
        if (CoopSession.IsOnline) return "ENTER / A  CONFIRM";
        return slot == 0 ? "ENTER  CONFIRM" : "F  CONFIRM";
    }

    private static string Banner(PlayerParty party, bool busy, bool twoPlayer, bool online, CoopNetSession net)
    {
        if (busy || !twoPlayer) return "";
        bool r0 = party.IsReady(0), r1 = party.IsReady(1);
        if (r0 && r1) return "<color=#7CFF8C>BOTH READY</color>";
        if (r0 != r1)
        {
            int waiting = r0 ? 1 : 0;
            string who = online && net != null ? (waiting == net.LocalSlot ? "YOU" : "YOUR PARTNER")
                                               : $"P{waiting + 1}";
            return $"Waiting for {who}  ·  the last to confirm starts the run";
        }
        return "";
    }

    // ─── Building ────────────────────────────────────────────────────────────────

    private void BuildRows(PlayerParty party, int rows, int slots)
    {
        foreach (Row r in m_Rows) if (r.Root != null) Destroy(r.Root.gameObject);
        m_Rows.Clear();
        m_BuiltRows = rows;
        m_BuiltSlots = slots;

        float slotsWidth = slots * k_SlotSize + (slots - 1) * k_SlotGap;
        const float nameWidth = 380f, stateWidth = 300f;
        float width = nameWidth + slotsWidth + stateWidth + 60f;

        for (int r = 0; r < rows; r++)
        {
            var row = new Row();
            row.Panel = CoopUi.Frame(m_Stack, $"Row P{r + 1}", CoopUi.Panel, CoopUi.PanelEdge, 2f);
            row.Root = row.Panel.rectTransform;
            // P1 on top.
            CoopUi.Place(row.Root, new Vector2(0.5f, 1f), new Vector2(width, k_RowHeight), new Vector2(0, -r * (k_RowHeight + 12)), new Vector2(0.5f, 1f));

            row.Name = CoopUi.Text(row.Root, "Name", "", 34, Color.white, TextAlignmentOptions.Left);
            CoopUi.Place(row.Name.rectTransform, new Vector2(0f, 0.5f), new Vector2(nameWidth, 44), new Vector2(24, 14), new Vector2(0f, 0.5f));
            row.Device = CoopUi.Text(row.Root, "Device", "", 20, CoopUi.Dim, TextAlignmentOptions.Left);
            CoopUi.Place(row.Device.rectTransform, new Vector2(0f, 0.5f), new Vector2(nameWidth, 30), new Vector2(24, -22), new Vector2(0f, 0.5f));

            for (int i = 0; i < slots; i++)
            {
                Image slot = CoopUi.Frame(row.Root, $"Slot {i + 1}", Color.white, Color.white, 2f);
                float x = 24 + nameWidth + i * (k_SlotSize + k_SlotGap);
                CoopUi.Place(slot.rectTransform, new Vector2(0f, 0.5f), new Vector2(k_SlotSize, k_SlotSize), new Vector2(x + k_SlotSize * 0.5f, 0), new Vector2(0.5f, 0.5f));

                Image icon = CoopUi.Box(slot.transform, "Icon", Color.white);
                CoopUi.Fill(icon.rectTransform, 8f);
                icon.preserveAspect = true;
                TextMeshProUGUI glyph = CoopUi.Text(slot.transform, "Glyph", "", 30, Color.white);
                CoopUi.Fill(glyph.rectTransform);

                row.Slots.Add(slot);
                row.Icons.Add(icon);
                row.Glyphs.Add(glyph);
            }

            row.State = CoopUi.Text(row.Root, "State", "", 26, CoopUi.Dim, TextAlignmentOptions.Right);
            CoopUi.Place(row.State.rectTransform, new Vector2(1f, 0.5f), new Vector2(stateWidth, 44), new Vector2(-24, 0), new Vector2(1f, 0.5f));

            m_Rows.Add(row);
        }
    }

    private void SetIcon(Row row, int i, ActionTypeEnum? action, Color tint, float alpha)
    {
        Image icon = row.Icons[i];
        TextMeshProUGUI glyph = row.Glyphs[i];
        if (action == null)
        {
            icon.enabled = false;
            glyph.text = "";
            return;
        }

        Sprite s = LegacyHud != null ? LegacyHud.GetSpriteForAction(action.Value) : null;
        if (s != null)
        {
            icon.enabled = true;
            icon.sprite = s;
            icon.color = new Color(tint.r, tint.g, tint.b, alpha);
            glyph.text = "";
        }
        else
        {
            icon.enabled = false;
            glyph.text = action.Value switch
            {
                ActionTypeEnum.Left => "\u2190",
                ActionTypeEnum.Right => "\u2192",
                ActionTypeEnum.Jump => "\u2191",
                ActionTypeEnum.JumpRight => "\u2197",
                ActionTypeEnum.JumpLeft => "\u2196",
                ActionTypeEnum.Interact => "E",
                _ => "?",
            };
            glyph.color = new Color(tint.r, tint.g, tint.b, alpha);
        }
    }

    private PlayerInputUIHelper LegacyHud
    {
        get
        {
            if (m_LegacyHud == null) m_LegacyHud = FindAnyObjectByType<PlayerInputUIHelper>();
            return m_LegacyHud;
        }
    }

    private void HideLegacy(bool coop)
    {
        if (coop == m_LegacyHidden) return;
        if (LegacyHud == null) return;
        LegacyHud.SetRowVisible(!coop);
        m_LegacyHidden = coop;
    }

    // ─── Name tags over the robots ───────────────────────────────────────────────

    private void UpdateTags(PlayerParty party, int rows)
    {
        while (m_Tags.Count < rows)
        {
            var go = new GameObject($"Co-op Name Tag P{m_Tags.Count + 1}");
            var tmp = go.AddComponent<TextMeshPro>();
            tmp.font = CoopUi.Font;
            tmp.fontSize = 2.2f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.outlineWidth = 0.28f;
            tmp.outlineColor = new Color32(10, 10, 20, 255);
            tmp.rectTransform.sizeDelta = new Vector2(6f, 1f);
            tmp.sortingOrder = 510;
            m_Tags.Add(tmp);
        }

        for (int r = 0; r < m_Tags.Count; r++)
        {
            TextMeshPro tag = m_Tags[r];
            PlayerController m = r < rows ? party.Members[r] : null;
            bool visible = m != null && m.isActiveAndEnabled && !m.IsDead && !m.IsPortalAnimating && !CoopModeMenu.IsOpen;
            // Solo keeps the bobbing arrow over the robot being typed for; tags label both.
            tag.gameObject.SetActive(visible);
            if (!visible) continue;

            Bounds b = m.ColliderBounds;
            // Solo draws the selection arrow over the active robot; the tag sits above it there.
            float lift = CoopSession.EachPlayerOwnsARobot ? 0.45f : 1.25f;
            tag.transform.position = new Vector3(b.center.x, b.max.y + lift, 0f);
            tag.text = $"P{r + 1} {CoopUi.RobotName(m)}";
            Color c = CoopUi.SlotColor(party, r);
            bool dim = !CoopSession.EachPlayerOwnsARobot && r != party.ActiveIndex && !party.IsBusy;
            tag.color = new Color(c.r, c.g, c.b, dim ? 0.55f : 1f);
        }
    }
}
