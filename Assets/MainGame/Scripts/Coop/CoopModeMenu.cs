using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// "Who's playing?" — the co-op mode screen (GDD "Co-op mode: single player / co-op" and
/// "COOP Connect").
///
///   1 PLAYER     one person controls both robots and switches between them (Shift / LB).
///   2 PLAYERS    two people, one screen: controller 1 → P1, controller 2 → P2 (or split keys).
///   HOST ONLINE  creates a room and shows its code.
///   JOIN ONLINE  takes a room code and joins it.
///
/// It opens by itself the first time a co-op level is played in a session (see
/// <see cref="CoopBootstrap"/>) and on F2 / gamepad Select+Start at any time between runs.
/// The two-player options stay locked until the player has cleared the first
/// <see cref="CoopProgression.UnlockFraction"/> of the game (GDD: "Player 2 is introduced
/// after the first 10–15% of the game").
///
/// Keyboard / gamepad: ↑ ↓ (D-pad) choose · Enter (A) select · Esc (B) back. Mouse works too.
/// While it is open it owns the keys: neither <see cref="DeviceInputProvider"/> nor
/// <see cref="LocalCoopInput"/> queue anything.
/// </summary>
public class CoopModeMenu : MonoBehaviour
{
    private enum Page { Main, Host, Join, Lobby }

    public static CoopModeMenu Instance { get; private set; }

    /// <summary>True while the menu is on screen and taking the keys.</summary>
    public static bool IsOpen => Instance != null && Instance.m_Open;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => Instance = null;

    private static readonly string[] k_Titles = { "1 PLAYER", "2 PLAYERS", "HOST ONLINE", "JOIN ONLINE" };

    private bool m_Open;
    private bool m_WasConnected;
    private Page m_Page;
    private int m_Highlight;
    private string m_TypedCode = "";
    private float m_OpenedAt;

    // Built UI
    private Canvas m_Canvas;
    private CanvasGroup m_Group;
    private RectTransform m_Window;
    private TextMeshProUGUI m_Title, m_Subtitle, m_Body, m_Code, m_Status, m_Footer;
    private readonly List<Image> m_Rows = new List<Image>();
    private readonly List<TextMeshProUGUI> m_RowTitles = new List<TextMeshProUGUI>();
    private readonly List<TextMeshProUGUI> m_RowBodies = new List<TextMeshProUGUI>();
    private RectTransform m_RowsRoot;

    // ─── Public API ──────────────────────────────────────────────────────────────

    public static CoopModeMenu Ensure(Transform parent)
    {
        if (Instance != null) return Instance;
        var go = new GameObject("Co-op Mode Menu");
        go.transform.SetParent(parent, false);
        return go.AddComponent<CoopModeMenu>();
    }

    /// <summary>Shows the menu on its first page.</summary>
    public void Open()
    {
        if (PlayerParty.Coop == null) return;
        m_Open = true;
        m_OpenedAt = Time.unscaledTime;
        m_Page = CoopNetSession.Instance != null && CoopNetSession.Instance.IsConnected ? Page.Lobby : Page.Main;
        m_Highlight = CoopSession.Mode switch
        {
            CoopPlayMode.LocalTwoPlayer => 1,
            CoopPlayMode.Online => 2,
            _ => 0,
        };
        m_Group.alpha = 1f;
        m_Group.blocksRaycasts = true;
        Refresh();
    }

    /// <summary>Hides the menu.</summary>
    public void Close()
    {
        m_Open = false;
        m_Group.alpha = 0f;
        m_Group.blocksRaycasts = false;
        if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
    }

    /// <summary>Moves the highlight (main page). For scripted demos as well as the arrow keys.</summary>
    public void Highlight(int index)
    {
        m_Highlight = Mathf.Clamp(index, 0, k_Titles.Length - 1);
        AudioManager.Instance?.PlayButton();
        Refresh();
    }

    /// <summary>Activates a main-page option.</summary>
    public void Choose(int index)
    {
        m_Highlight = Mathf.Clamp(index, 0, k_Titles.Length - 1);
        if (index > 0 && !CoopProgression.IsMultiplayerUnlocked)
        {
            Flash($"Two-player modes unlock at level {CoopProgression.UnlockLevel}.");
            return;
        }

        AudioManager.Instance?.PlaySubmit();
        switch (index)
        {
            case 0:
                CoopNetSession.Instance?.Leave();
                CoopSession.SetMode(CoopPlayMode.Solo);
                Close();
                break;
            case 1:
                CoopNetSession.Instance?.Leave();
                CoopSession.SetMode(CoopPlayMode.LocalTwoPlayer);
                Close();
                break;
            case 2:
                CoopNetSession.Ensure().Host();
                m_Page = Page.Host;
                break;
            case 3:
                m_TypedCode = "";
                m_Page = Page.Join;
                break;
        }
        Refresh();
    }

    /// <summary>Types room-code characters on the join page (scripted demos; the keyboard does the same).</summary>
    public void TypeCode(string chars)
    {
        foreach (char c in chars) AppendCodeChar(c);
        Refresh();
    }

    /// <summary>Join page: tries the typed code.</summary>
    public void SubmitCode()
    {
        if (m_Page != Page.Join) return;
        if (CoopNetSession.Ensure().Join(m_TypedCode)) AudioManager.Instance?.PlaySubmit();
        Refresh();
    }

    // ─── Lifecycle ───────────────────────────────────────────────────────────────

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        Build();
        Close();
    }

    private void OnEnable()
    {
        CoopNetSession.Changed += OnNetChanged;
        if (Keyboard.current != null) Keyboard.current.onTextInput += OnTextInput;
    }

    private void OnDisable()
    {
        CoopNetSession.Changed -= OnNetChanged;
        if (Keyboard.current != null) Keyboard.current.onTextInput -= OnTextInput;
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private void OnNetChanged()
    {
        CoopNetSession net = CoopNetSession.Instance;
        if (net == null) return;
        // The moment a partner arrives, the menu moves to the lobby so both players see who
        // controls which robot. Only that transition: Changed also fires for every queue and
        // ready update, and reopening on those would throw the lobby over the game mid-play.
        bool connected = net.IsConnected;
        bool justConnected = connected && !m_WasConnected;
        m_WasConnected = connected;
        if (justConnected)
        {
            if (!m_Open) Open();
            m_Page = Page.Lobby;
        }
        if (m_Open) Refresh();
    }

    private void Update()
    {
        Keyboard kb = Keyboard.current;
        Gamepad pad = Gamepad.current;

        // F2 (or Select + Start) opens the menu between runs.
        bool toggle = kb != null && kb.f2Key.wasPressedThisFrame ||
                      pad != null && pad.selectButton.isPressed && pad.startButton.wasPressedThisFrame;
        if (!m_Open)
        {
            if (toggle && PlayerParty.Coop != null && !PlayerParty.Coop.IsBusy) Open();
            return;
        }

        // Skip the frame it opened on, so the key that opened it is not also read as a choice.
        if (Time.unscaledTime - m_OpenedAt < 0.05f) return;

        bool up = kb != null && (kb.upArrowKey.wasPressedThisFrame || (m_Page != Page.Join && kb.wKey.wasPressedThisFrame)) ||
                  pad != null && pad.dpad.up.wasPressedThisFrame;
        bool down = kb != null && (kb.downArrowKey.wasPressedThisFrame || (m_Page != Page.Join && kb.sKey.wasPressedThisFrame)) ||
                    pad != null && pad.dpad.down.wasPressedThisFrame;
        bool select = kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) ||
                      pad != null && pad.buttonSouth.wasPressedThisFrame;
        bool back = kb != null && kb.escapeKey.wasPressedThisFrame || pad != null && pad.buttonEast.wasPressedThisFrame || toggle;
        bool swap = kb != null && kb.tabKey.wasPressedThisFrame || pad != null && pad.buttonWest.wasPressedThisFrame;

        switch (m_Page)
        {
            case Page.Main:
                if (up) Highlight((m_Highlight + k_Titles.Length - 1) % k_Titles.Length);
                if (down) Highlight((m_Highlight + 1) % k_Titles.Length);
                if (select) Choose(m_Highlight);
                if (back && CoopSession.ModeChosenThisSession) Close();
                break;

            case Page.Host:
                if (back) { CoopNetSession.Instance?.Leave(); m_Page = Page.Main; Refresh(); }
                break;

            case Page.Join:
                if (kb != null && kb.backspaceKey.wasPressedThisFrame && m_TypedCode.Length > 0)
                {
                    m_TypedCode = m_TypedCode.Substring(0, m_TypedCode.Length - 1);
                    Refresh();
                }
                if (select) SubmitCode();
                if (back) { CoopNetSession.Instance?.Leave(); m_Page = Page.Main; Refresh(); }
                break;

            case Page.Lobby:
                if (swap) { CoopNetSession.Instance?.RequestSwap(); AudioManager.Instance?.PlayButton(); }
                if (select) { AudioManager.Instance?.PlaySubmit(); Close(); }
                if (back) { CoopNetSession.Instance?.Leave(); m_Page = Page.Main; Refresh(); }
                break;
        }

        // The host page's status ("waiting…") and the connecting spinner change over time.
        if (m_Page != Page.Main) Refresh();
    }

    private void OnTextInput(char c)
    {
        if (!m_Open || m_Page != Page.Join) return;
        AppendCodeChar(c);
        Refresh();
    }

    private void AppendCodeChar(char c)
    {
        c = char.ToUpperInvariant(c);
        if (!char.IsLetterOrDigit(c)) return;
        string bare = m_TypedCode.Replace("-", "");
        if (bare.Length >= 10) return;
        bare += c;
        m_TypedCode = bare.Length > 5 ? bare.Substring(0, 5) + "-" + bare.Substring(5) : bare;
    }

    // ─── Drawing ─────────────────────────────────────────────────────────────────

    private string m_Flash;
    private float m_FlashUntil;

    private void Flash(string message)
    {
        m_Flash = message;
        m_FlashUntil = Time.unscaledTime + 2.5f;
        AudioManager.Instance?.PlayUndo();
        Refresh();
    }

    private void Build()
    {
        m_Canvas = CoopUi.Canvas(transform, "Co-op Mode Menu Canvas", 900);
        m_Group = m_Canvas.gameObject.AddComponent<CanvasGroup>();

        Image backdrop = CoopUi.Box(m_Canvas.transform, "Backdrop", new Color(0f, 0f, 0f, 0.72f));
        CoopUi.Fill(backdrop.rectTransform);
        backdrop.raycastTarget = true;

        m_Window = CoopUi.Frame(m_Canvas.transform, "Window", CoopUi.Panel, CoopUi.PanelEdge).rectTransform;
        CoopUi.Place(m_Window, new Vector2(0.5f, 0.5f), new Vector2(1180, 860), Vector2.zero);

        m_Title = CoopUi.Text(m_Window, "Title", "CO-OP", 78, Color.white);
        CoopUi.Place(m_Title.rectTransform, new Vector2(0.5f, 1f), new Vector2(1100, 100), new Vector2(0, -40), new Vector2(0.5f, 1f));

        m_Subtitle = CoopUi.Text(m_Window, "Subtitle", "", 34, CoopUi.Dim);
        CoopUi.Place(m_Subtitle.rectTransform, new Vector2(0.5f, 1f), new Vector2(1100, 60), new Vector2(0, -140), new Vector2(0.5f, 1f));

        m_RowsRoot = CoopUi.Rect(m_Window, "Options");
        CoopUi.Place(m_RowsRoot, new Vector2(0.5f, 1f), new Vector2(1060, 450), new Vector2(0, -215), new Vector2(0.5f, 1f));
        for (int i = 0; i < k_Titles.Length; i++)
        {
            Image row = CoopUi.Frame(m_RowsRoot, $"Option {i + 1}", new Color(1f, 1f, 1f, 0.04f), new Color(1f, 1f, 1f, 0.08f), 2f);
            CoopUi.Place(row.rectTransform, new Vector2(0.5f, 1f), new Vector2(1060, 102), new Vector2(0, -i * 112), new Vector2(0.5f, 1f));
            row.raycastTarget = true;
            int index = i;
            var button = row.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            var nav = button.navigation; nav.mode = Navigation.Mode.None; button.navigation = nav;
            button.onClick.AddListener(() => { if (m_Page == Page.Main) Choose(index); });

            TextMeshProUGUI title = CoopUi.Text(row.transform, "Title", k_Titles[i], 46, Color.white, TextAlignmentOptions.Left);
            CoopUi.Place(title.rectTransform, new Vector2(0f, 1f), new Vector2(980, 52), new Vector2(40, -8), new Vector2(0f, 1f));
            TextMeshProUGUI body = CoopUi.Text(row.transform, "Body", "", 28, CoopUi.Dim, TextAlignmentOptions.Left);
            CoopUi.Place(body.rectTransform, new Vector2(0f, 1f), new Vector2(980, 36), new Vector2(40, -60), new Vector2(0f, 1f));

            m_Rows.Add(row);
            m_RowTitles.Add(title);
            m_RowBodies.Add(body);
        }

        m_Body = CoopUi.Text(m_Window, "Body", "", 34, Color.white);
        CoopUi.Place(m_Body.rectTransform, new Vector2(0.5f, 1f), new Vector2(1060, 200), new Vector2(0, -215), new Vector2(0.5f, 1f));

        m_Code = CoopUi.Text(m_Window, "Code", "", 120, Color.white);
        CoopUi.Place(m_Code.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(1100, 170), new Vector2(0, 40));
        m_Code.characterSpacing = 8f;

        m_Status = CoopUi.Text(m_Window, "Status", "", 32, CoopUi.Dim);
        CoopUi.Place(m_Status.rectTransform, new Vector2(0.5f, 0f), new Vector2(1100, 60), new Vector2(0, 112), new Vector2(0.5f, 0f));

        m_Footer = CoopUi.Text(m_Window, "Footer", "", 28, CoopUi.Dim);
        CoopUi.Place(m_Footer.rectTransform, new Vector2(0.5f, 0f), new Vector2(1100, 60), new Vector2(0, 40), new Vector2(0.5f, 0f));

        if (EventSystem.current == null && FindAnyObjectByType<EventSystem>() == null)
        {
            var es = new GameObject("EventSystem (co-op menu)", typeof(EventSystem),
                                    typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule));
            es.transform.SetParent(transform, false);
        }
    }

    private void Refresh()
    {
        if (m_Title == null) return;
        PlayerParty party = PlayerParty.Coop;
        CoopNetSession net = CoopNetSession.Instance;
        bool unlocked = CoopProgression.IsMultiplayerUnlocked;

        bool main = m_Page == Page.Main;
        m_RowsRoot.gameObject.SetActive(main);
        m_Body.gameObject.SetActive(!main);
        m_Code.gameObject.SetActive(m_Page == Page.Host || m_Page == Page.Join);

        string flash = Time.unscaledTime < m_FlashUntil ? m_Flash : null;

        switch (m_Page)
        {
            case Page.Main:
            {
                m_Title.text = "CO-OP";
                m_Subtitle.text = "Who's playing?";
                string p1 = Tag(party, 0), p2 = Tag(party, 1);
                string[] bodies =
                {
                    $"You control {p1} and {p2}  ·  switch robots with SHIFT / LB",
                    "Same screen  ·  P1: ARROWS + ENTER   P2: A D W + F   ·  or two controllers",
                    "Create a room  ·  your partner joins with its code",
                    "Type your partner's room code",
                };
                for (int i = 0; i < m_Rows.Count; i++)
                {
                    bool locked = i > 0 && !unlocked;
                    bool on = i == m_Highlight;
                    Color accent = i == 0 ? CoopUi.SlotColor(party, 0) : CoopUi.SlotColor(party, 1);
                    m_Rows[i].color = on ? new Color(accent.r * 0.3f, accent.g * 0.3f, accent.b * 0.3f, 0.9f) : new Color(1f, 1f, 1f, 0.04f);
                    CoopUi.SetEdge(m_Rows[i], on ? accent : new Color(1f, 1f, 1f, 0.08f));
                    m_RowTitles[i].text = (on ? ">  " : "     ") + k_Titles[i] + (locked ? "   <size=70%>LOCKED</size>" : "");
                    m_RowTitles[i].color = locked ? CoopUi.Locked : Color.white;
                    m_RowBodies[i].text = locked ? $"Unlocks after level {CoopProgression.UnlockLevel}" : bodies[i];
                    m_RowBodies[i].color = locked ? CoopUi.Locked : CoopUi.Dim;
                }
                m_Status.text = flash ?? "";
                m_Footer.text = "UP / DOWN  CHOOSE    ENTER / A  SELECT" + (CoopSession.ModeChosenThisSession ? "    ESC  CLOSE" : "") + "    ·    F2  REOPEN";
                break;
            }

            case Page.Host:
                m_Title.text = "ONLINE ROOM";
                m_Subtitle.text = "Tell your partner this code";
                m_Body.text = "";
                m_Code.text = net != null && !string.IsNullOrEmpty(net.RoomCode) ? net.RoomCode : "-----";
                m_Code.color = CoopUi.SlotColor(party, 0);
                m_Status.text = flash ?? StatusLine(net, "Waiting for a partner");
                m_Footer.text = "ESC / B  CANCEL";
                break;

            case Page.Join:
            {
                m_Title.text = "JOIN A ROOM";
                m_Subtitle.text = "Type the code your partner sees";
                m_Body.text = "";
                string typed = m_TypedCode;
                string shown = typed + "_____-_____".Substring(Mathf.Min(typed.Length, 11));
                m_Code.text = shown;
                m_Code.color = CoopUi.SlotColor(party, 1);
                bool connecting = net != null && net.Current == CoopNetSession.State.Connecting;
                m_Status.text = flash ?? (connecting ? StatusLine(net, "Joining") : net != null && net.Current == CoopNetSession.State.Failed ? net.Status : "");
                m_Footer.text = "ENTER / A  JOIN    BACKSPACE  DELETE    ESC  BACK";
                break;
            }

            case Page.Lobby:
            {
                int mine = net != null ? net.LocalSlot : 0;
                int theirs = mine == 0 ? 1 : 0;
                m_Title.text = "CONNECTED";
                m_Subtitle.text = net != null ? $"Room {net.RoomCode}" : "";
                m_Body.text =
                    $"YOU      <color={CoopUi.Hex(CoopUi.SlotColor(party, mine))}>P{mine + 1}  {RobotName(party, mine)}</color>\n" +
                    $"PARTNER  <color={CoopUi.Hex(CoopUi.SlotColor(party, theirs))}>P{theirs + 1}  {RobotName(party, theirs)}</color>\n\n" +
                    "<size=80%>Each of you types your own robot's sequence and confirms with ENTER / A.\n" +
                    "The run starts when you have both confirmed.</size>";
                m_Status.text = flash ?? (net != null && !net.IsConnected ? net.Status : "");
                m_Footer.text = "TAB / X  SWAP ROBOTS    ENTER / A  PLAY    ESC  LEAVE";
                break;
            }
        }
    }

    private static string StatusLine(CoopNetSession net, string waiting)
    {
        if (net == null) return "";
        if (net.Current == CoopNetSession.State.Failed) return net.Status;
        int dots = 1 + (int)(Time.unscaledTime * 2f) % 3;
        return waiting + new string('.', dots);
    }

    private static string RobotName(PlayerParty party, int slot) =>
        party != null && slot < party.Members.Count ? CoopUi.RobotName(party.Members[slot]) : (slot == 0 ? "BYTE" : "P2");

    private static string Tag(PlayerParty party, int slot) =>
        $"<color={CoopUi.Hex(CoopUi.SlotColor(party, slot))}>{RobotName(party, slot)}</color>";
}
