using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// A power switch the player stands in and presses E to flip one or more
/// <see cref="ElectrifiedFloor"/>s — the same switch turns them ON and turns them OFF again.
///
/// Flow:
///   1. Player enters the switch's trigger zone → "Press E" prompt appears.
///   2. Player presses E → every target floor toggles.
///        - While composing a sequence (player idle): just the toggle; the queue is kept.
///        - Mid-run: the run stops dead with the player snapped onto the switch's cell, the
///          remaining queued inputs are dropped and input is restored — the player then
///          queues a new sequence to carry on from the switch (same abort as the laser
///          controllers, via <see cref="PlayerController.ResetAtCheckpoint"/>). There is no
///          control mode; one press does it all.
///
/// Each target flips its own state, so a switch wired to one floor that starts ON and one that
/// starts OFF swaps which of the two is safe — the core "route A or route B" puzzle.
///
/// E is ignored while paused, while the restart dialog is open, mid-run while something else
/// owns the player (<see cref="PlayerController.CanInterruptRun"/>: death, door, portal,
/// cannon, rides), and — outside a run — whenever gameplay input is locked
/// (<see cref="DeviceInputProvider.IsEnabled"/>), e.g. a lever/laser control mode.
///
/// Range is polled with an overlap box rather than OnTrigger callbacks because the player is a
/// kinematic body (same approach as PlatformLever and SpikeToggleSwitch).
///
/// The lever art follows the FIRST target floor and is polled, so a full level restart (which
/// resets the floors themselves) re-syncs the switch with no extra wiring.
///
/// Requires a Collider2D (Is Trigger = true) on this GameObject.
/// </summary>
[RequireComponent(typeof(Collider2D))]
public class ElectricFloorSwitch : MonoBehaviour
{
    [Header("Targets")]
    [Tooltip("Floors flipped by this switch. Each one toggles its own state.")]
    [SerializeField] private ElectrifiedFloor[] m_TargetFloors;

    [Header("UI")]
    [Tooltip("Shown while the player is in range ('Press E').")]
    [SerializeField] private GameObject m_PromptUI;

    [Tooltip("Tag used to identify the player.")]
    [SerializeField] private string m_PlayerTag = "Player";

    [Header("Visuals")]
    [Tooltip("Shown while the first target floor is ON (lever right, lamp lit).")]
    [SerializeField] private GameObject m_OnVisual;

    [Tooltip("Shown while the first target floor is OFF (lever left, lamp dark).")]
    [SerializeField] private GameObject m_OffVisual;

    // --- Private state ----------------------------------------------------------

    private Collider2D m_Collider;
    private InputAction m_InteractAction;
    private bool m_PlayerInRange;

    // The character standing in range — in a co-op level not necessarily the selected one.
    private PlayerController m_PlayerInRangeController;
    private PlayerController InRangePlayer =>
        m_PlayerInRangeController != null ? m_PlayerInRangeController : PlayerController.Instance;
    private bool m_LastShownOn;
    private bool m_VisualInitialized;

    // Reused so the per-frame overlap check allocates no garbage.
    private readonly List<Collider2D> m_OverlapResults = new List<Collider2D>();
    private ContactFilter2D m_NoFilter;

    // --- Lifecycle --------------------------------------------------------------

    private void Awake()
    {
        m_Collider = GetComponent<Collider2D>();
        m_NoFilter = ContactFilter2D.noFilter;
        Show(m_PromptUI, false);
    }

    private void Start()
    {
        InputActionAsset asset = DeviceInputProvider.Instance?.InputActionAsset;
        if (asset != null)
        {
            InputActionMap map = asset.FindActionMap("Player", throwIfNotFound: false);
            m_InteractAction = map?.FindAction("Interact", throwIfNotFound: false);
        }

        if (m_InteractAction == null)
            Debug.LogWarning("[ElectricFloorSwitch] 'Player/Interact' action not found — E will do nothing.", this);

        // Guarantee subscription after all Awake calls have run.
        if (m_InteractAction != null)
        {
            m_InteractAction.performed -= OnInteract;
            m_InteractAction.performed += OnInteract;
        }

        RefreshVisual();
    }

    private void OnEnable()
    {
        if (m_InteractAction != null) m_InteractAction.performed += OnInteract;
    }

    private void OnDisable()
    {
        if (m_InteractAction != null) m_InteractAction.performed -= OnInteract;
        m_PlayerInRange = false;
        Show(m_PromptUI, false);
    }

    private void Update()
    {
        UpdatePlayerInRange();
        RefreshVisual();
    }

    // --- Overlap detection ------------------------------------------------------

    private void UpdatePlayerInRange()
    {
        if (m_Collider == null) return;

        bool inside = false;
        int count = Physics2D.OverlapBox(
            m_Collider.bounds.center, m_Collider.bounds.size, 0f, m_NoFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            Collider2D h = m_OverlapResults[i];
            if (h.gameObject == gameObject) continue;
            if (h.CompareTag(m_PlayerTag)) { inside = true; m_PlayerInRangeController = h.GetComponentInParent<PlayerController>(); break; }
        }

        if (inside == m_PlayerInRange) return;
        m_PlayerInRange = inside;
        Show(m_PromptUI, m_PlayerInRange);
    }

    // --- Interact ---------------------------------------------------------------

    private void OnInteract(InputAction.CallbackContext ctx)
    {
        if (!m_PlayerInRange) return;
        if (m_TargetFloors == null || m_TargetFloors.Length == 0) return;
        // Pause and the restart dialog lock input too, but mid-run input is ALREADY locked,
        // so IsEnabled alone cannot tell "paused during a run" from "running" — ask directly.
        if (MainGame.UI.Unified.PauseMenuScreen.IsPaused || RestartConfirmationUI.IsOpen) return;

        PlayerController player = InRangePlayer;
        if (player != null && player.IsExecuting)
        {
            // Mid-run: stop dead on the switch's cell, drop the rest of the queue and hand
            // input back, so the player can queue a fresh sequence from the switch.
            // Refused while death / door / portal / cannon / a ride owns the body.
            if (!player.CanInterruptRun) return;
            player.ResetAtCheckpoint(transform.position);
        }
        else if (DeviceInputProvider.Instance != null && !DeviceInputProvider.Instance.IsEnabled)
        {
            // Not running and input locked: end-of-turn return, a lever/laser control mode, etc.
            return;
        }

        // After the abort on purpose: ResetAtCheckpoint fires OnTurnReset, and the floors only
        // listen to OnFullReset, so the flip below survives it.
        foreach (ElectrifiedFloor floor in m_TargetFloors)
            if (floor != null) floor.Toggle();

        if (FirstTargetIsOn()) AudioManager.Instance?.PlayControlEnter();
        else AudioManager.Instance?.PlayControlExit();

        RefreshVisual();
    }

    // --- Helpers ----------------------------------------------------------------

    private bool FirstTargetIsOn()
    {
        if (m_TargetFloors == null) return false;
        foreach (ElectrifiedFloor floor in m_TargetFloors)
            if (floor != null) return floor.IsOn;
        return false;
    }

    private void RefreshVisual()
    {
        bool on = FirstTargetIsOn();
        if (m_VisualInitialized && on == m_LastShownOn) return;

        m_VisualInitialized = true;
        m_LastShownOn = on;
        Show(m_OnVisual, on);
        Show(m_OffVisual, !on);
    }

    private static void Show(GameObject go, bool visible)
    {
        if (go != null) go.SetActive(visible);
    }

    private void OnDrawGizmosSelected()
    {
        if (m_TargetFloors == null) return;
        Gizmos.color = new Color(0.2f, 0.85f, 1f, 0.8f);
        foreach (ElectrifiedFloor floor in m_TargetFloors)
            if (floor != null) Gizmos.DrawLine(transform.position, floor.transform.position);
    }
}
