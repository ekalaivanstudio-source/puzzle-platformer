using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// On-screen "switch character" button for co-op levels — the touch / mouse twin of the
/// switch key (Left Shift / gamepad LB). It lives in the shared gameplay HUD, so every level
/// has it, and it hides itself in any level with a single character.
///
/// Shows which character is selected ("P1", "P2", ...) in that character's marker colour, and
/// greys out while a run is playing, while the level is resetting, or while paused — the same
/// times the switch key is ignored (<see cref="PlayerParty.CanSwitch"/>).
///
/// Added to the HUD by Tools > Co-op > Add Switch Button To HUD.
/// </summary>
[RequireComponent(typeof(Button))]
[RequireComponent(typeof(CanvasGroup))]
public class CoopSwitchButton : MonoBehaviour
{
    [Tooltip("Tinted with the selected character's colour.")]
    [SerializeField] private Image m_Accent;

    [Tooltip("Shows the selected character, e.g. \"P1\".")]
    [SerializeField] private TMPro.TMP_Text m_Label;

    [Tooltip("Label format. {0} is the selected character's number (1, 2, ...).")]
    [SerializeField] private string m_LabelFormat = "P{0}\n<size=45%>SHIFT  SWITCH</size>";

    [Tooltip("Opacity while switching is not possible right now (mid-run, resetting, paused).")]
    [SerializeField, Range(0f, 1f)] private float m_DisabledAlpha = 0.45f;

    private Button m_Button;
    private CanvasGroup m_Group;
    private int m_ShownIndex = -1;

    private void Awake()
    {
        m_Button = GetComponent<Button>();
        m_Group = GetComponent<CanvasGroup>();

        // Enter and Space are gameplay keys here; a button left selected would also be
        // "submitted" by them through the UI module.
        Navigation none = m_Button.navigation;
        none.mode = Navigation.Mode.None;
        m_Button.navigation = none;

        m_Button.onClick.AddListener(OnClick);
        Hide();
    }

    private void OnDestroy()
    {
        if (m_Button != null) m_Button.onClick.RemoveListener(OnClick);
    }

    private void Update()
    {
        PlayerParty party = PlayerParty.Coop;
        // Two people each own a robot: there is nothing to switch to.
        if (party == null || CoopSession.EachPlayerOwnsARobot)
        {
            Hide();
            return;
        }

        bool canSwitch = party.CanSwitch;
        m_Group.alpha = canSwitch ? 1f : m_DisabledAlpha;
        m_Group.interactable = canSwitch;
        m_Group.blocksRaycasts = true;

        if (party.ActiveIndex != m_ShownIndex)
        {
            m_ShownIndex = party.ActiveIndex;
            if (m_Label != null) m_Label.text = string.Format(m_LabelFormat, m_ShownIndex + 1);
            if (m_Accent != null) m_Accent.color = party.ColorOf(m_ShownIndex);
        }
    }

    private void Hide()
    {
        if (m_Group == null) return;
        m_Group.alpha = 0f;
        m_Group.interactable = false;
        m_Group.blocksRaycasts = false;
        m_ShownIndex = -1;
    }

    private void OnClick()
    {
        if (DeviceInputProvider.Instance != null) DeviceInputProvider.Instance.RequestSwitchCharacter();
        else PlayerParty.TrySwitchCharacter();

        // Drop the UI selection so Enter / Space go back to queuing and submitting.
        if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
    }
}
