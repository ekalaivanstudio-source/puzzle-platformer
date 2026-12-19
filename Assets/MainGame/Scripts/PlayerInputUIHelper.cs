using System;
using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// Drives the input hint UI:
///   â€¢ First <see cref="SequenceManager.MaxLength"/> images light up one-by-one as the player
///     queues actions (index 0 = first action added, etc.).
///   â€¢ The remaining images (the Enter/Submit hint) light up when the player presses Submit.
/// All images dim back when the sequence is cleared at turn end.
/// </summary>
public class PlayerInputUIHelper : MonoBehaviour
{
    // Built at runtime by instantiating inputUI_GO into inputContainer,
    // one slot per entry in m_CorrectSequence.
    private Image[] inputsUI;

    [SerializeField] private GameObject inputUI_GO;
    [SerializeField] private Transform inputContainer;

    [SerializeField] private InputActionAsset m_InputActionAsset;

    [SerializeField] private float m_ActiveAlpha = 1f;
    [SerializeField] private float m_InactiveAlpha = 0.3f;

    private InputAction m_SubmitAction;
    private int m_PreviousSequenceCount;
    private bool m_IsRejecting;

    // Blink state â€” tracked so a mid-blink slot can be force-restored
    private Coroutine m_BlinkCoroutine;
    private Image m_BlinkingSlot;
    private Color m_BlinkOriginalColor;
    [SerializeField] private GameObject buttonIndication;
    private RectTransform m_ButtonIndicationRT;

    // The slot the indicator is currently sitting on, so it can keep following it — see
    // LateUpdate.
    private RectTransform m_IndicatorSlot;

    [Header("Correct Sequence")]
    [Tooltip("The exact sequence the player must enter. Leave empty to allow any input.")]
    [SerializeField] private ActionTypeEnum[] m_CorrectSequence;

    [Header("Action Sprites")]
    [Tooltip("Sprites assigned to inputsUI slots based on the correct sequence.")]
    [SerializeField] private Sprite m_LeftSprite;
    [SerializeField] private Sprite m_RightSprite;
    [SerializeField] private Sprite m_JumpSprite;
    [SerializeField] private Sprite m_JumpRightSprite;
    [SerializeField] private Sprite m_JumpLeftSprite;
    [SerializeField] private Sprite m_InteractSprite;
    [SerializeField] private Sprite m_AnySprite;

    [Header("Wrong Input Feedback")]
    [SerializeField] private Color m_WrongColor = Color.red;
    [SerializeField] private float m_BlinkDuration = 0.12f;
    [SerializeField] private int m_BlinkCount = 2;
    [SerializeField] private float m_ShakeMagnitude = 0.08f;
    [SerializeField] private float m_ShakeDuration = 0.25f;

    [Tooltip("Played when a queued command is rejected for not matching the level's " +
             "solution. A two-pulse warning buzz — the same shape a phone uses to say no.")]
    [SerializeField] private FeelPreset m_RejectFeel = new FeelPreset
    {
        Haptic = HapticPattern.Warning,
    };

    [Header("Queue Pop")]
    [Tooltip("Scale the slot a command just landed in grows to before settling back. Only " +
             "that one slot pops — the rest of the row stays still.")]
    [SerializeField] private float m_PopScale = 1.2f;
    [Tooltip("Seconds for the whole pop, out and back.")]
    [SerializeField] private float m_PopDuration = 0.14f;

    [Header("Execution Fill")]
    [Tooltip("Tint of the fill sweeping across the slot whose command is running right now.")]
    [SerializeField] private Color m_FillColor = new Color(0.35f, 0.95f, 1f, 0.55f);
    [Tooltip("Tint the fill is left at on slots whose command has already run, so the one " +
             "running stands out from the ones behind it.")]
    [SerializeField] private Color m_FillDoneColor = new Color(0.35f, 0.95f, 1f, 0.22f);
    [Tooltip("Seconds a command is assumed to take before one of its kind has been timed. " +
             "After that, each action's last measured duration is used instead.")]
    [SerializeField] private float m_DefaultCommandDuration = 0.4f;
    [Tooltip("How far the fill may get before the command reports it has finished. Holds " +
             "short of full so a command running longer than expected never sits 'done'.")]
    [Range(0.5f, 1f)]
    [SerializeField] private float m_FillHoldCap = 0.95f;

    // One overlay per slot, built alongside the slots.
    private Image[] m_Fills;
    private Coroutine[] m_PopCoroutines;
    private Vector3[] m_PopBaseScales;

    // The slot whose command is executing (-1 when none), and how long it has been running.
    private int m_ExecutingSlot = -1;
    private ActionTypeEnum m_ExecutingAction;
    private float m_ExecutingElapsed;
    private float m_ExecutingEstimate;
    private readonly System.Collections.Generic.Dictionary<ActionTypeEnum, float> m_MeasuredDurations
        = new System.Collections.Generic.Dictionary<ActionTypeEnum, float>();

    // â”€â”€â”€ Lifecycle â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private void Awake()
    {
        if (m_InputActionAsset != null)
        {
            InputActionMap map = m_InputActionAsset.FindActionMap("Player", throwIfNotFound: false);
            m_SubmitAction = map?.FindAction("Submit", throwIfNotFound: false);
        }

        if (buttonIndication != null)
        {
            // Instantiate the prefab into this object's canvas hierarchy
            GameObject instance = Instantiate(buttonIndication, transform);
            m_ButtonIndicationRT = instance.GetComponent<RectTransform>();
        }

        BuildInputSlots();
    }

    // Instantiates one inputUI_GO prefab per entry in m_CorrectSequence inside
    // inputContainer, replacing the previously hand-assigned inputsUI array.
    private void BuildInputSlots()
    {
        int count = m_CorrectSequence != null ? m_CorrectSequence.Length : 0;
        inputsUI = new Image[count];
        m_Fills = new Image[count];
        m_PopCoroutines = new Coroutine[count];
        m_PopBaseScales = new Vector3[count];

        if (inputUI_GO == null || inputContainer == null || count == 0)
            return;

        for (int i = 0; i < count; i++)
        {
            GameObject instance = Instantiate(inputUI_GO, inputContainer);
            instance.SetActive(true);
            Image img = instance.GetComponent<Image>();
            if (img == null) img = instance.GetComponentInChildren<Image>(true);
            inputsUI[i] = img;
            if (img != null) m_Fills[i] = CreateFill(img);
        }
    }

    // A filled overlay stretched over the slot, drawn on top of its icon. Appended as the
    // LAST child on purpose: the slot's icon is read everywhere as GetChild(0).
    private Image CreateFill(Image slot)
    {
        var go = new GameObject("ExecutionFill", typeof(RectTransform), typeof(Image));
        var rt = (RectTransform)go.transform;
        rt.SetParent(slot.transform, false);
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
        rt.SetAsLastSibling();

        Image fill = go.GetComponent<Image>();
        fill.raycastTarget = false;
        fill.type = Image.Type.Filled;
        fill.fillMethod = Image.FillMethod.Horizontal;
        fill.fillOrigin = (int)Image.OriginHorizontal.Left;
        fill.fillAmount = 0f;
        fill.color = m_FillColor;
        fill.enabled = false;
        return fill;
    }

    private void OnEnable()
    {
        if (SequenceManager.Instance != null) SequenceManager.Instance.OnSequenceChanged += RefreshSequenceSlots;

        if (m_SubmitAction != null)
            m_SubmitAction.performed += OnSubmit;

        PlayerController.OnCommandStarted += HandleCommandStarted;
        PlayerController.OnCommandFinished += HandleCommandFinished;
    }

    private void OnDisable()
    {
        if (SequenceManager.Instance != null) SequenceManager.Instance.OnSequenceChanged -= RefreshSequenceSlots;

        if (m_SubmitAction != null)
            m_SubmitAction.performed -= OnSubmit;

        PlayerController.OnCommandStarted -= HandleCommandStarted;
        PlayerController.OnCommandFinished -= HandleCommandFinished;
    }

    private void Start()
    {
        // Guarantee the subscription regardless of OnEnable/Awake execution order.
        // If OnEnable ran before SequenceManager.Awake, Instance was null and the
        // subscription was skipped — this ensures it is always in place by Start().
        if (SequenceManager.Instance != null)
        {
            SequenceManager.Instance.OnSequenceChanged -= RefreshSequenceSlots;
            SequenceManager.Instance.OnSequenceChanged += RefreshSequenceSlots;
        }

        // Drive MaxLength and correct-sequence validation from the configured sequence
        if (SequenceManager.Instance != null && m_CorrectSequence != null && m_CorrectSequence.Length > 0)
        {
            SequenceManager.Instance.SetMaxLength(m_CorrectSequence.Length);
            SequenceManager.Instance.SetCorrectSequence(m_CorrectSequence);
        }

        AssignSlotSprites();
        RefreshAll();
    }

    // â”€â”€â”€ Callbacks â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private void RefreshSequenceSlots()
    {
        // Force-stop any running blink UNLESS we're mid-rejection â€” the rejection
        // itself just started the blink and the RemoveLastAction callback must not kill it.
        if (!m_IsRejecting)
            StopBlinkImmediate();
        // Count only non-Interact actions for UI display
        int slots = SequenceManager.Instance != null ? SequenceManager.Instance.MaxLength : 6;
        // Build a filtered list of non-Interact actions
        var filteredActions = new System.Collections.Generic.List<ActionTypeEnum>();
        if (SequenceManager.Instance != null)
        {
            foreach (var act in SequenceManager.Instance.Sequence)
                if (act != ActionTypeEnum.Interact)
                    filteredActions.Add(act);
        }
        int count = filteredActions.Count;

        // Validate the newly added action against the correct sequence.
        // Slots marked ActionTypeEnum.Any are wildcards â€” any input is accepted.
        // Co-op levels skip it: the correct sequence describes one robot's solution, and in
        // two-player modes this row is hidden while both players type (CoopQueueHUD draws them).
        if (!m_IsRejecting && m_CorrectSequence != null && m_CorrectSequence.Length > 0
            && count > m_PreviousSequenceCount
            && (SequenceManager.Instance == null || !SequenceManager.Instance.IsMultiSlot))
        {
            int newIndex = count - 1;
            if (newIndex < m_CorrectSequence.Length
                && m_CorrectSequence[newIndex] != ActionTypeEnum.Any
                && filteredActions[newIndex] != m_CorrectSequence[newIndex])
            {
                // Visual feedback before removing
                int slotIndex = Mathf.Clamp(newIndex, 0, inputsUI.Length - 1);
                if (inputsUI[slotIndex] != null)
                {
                    m_BlinkCoroutine = StartCoroutine(BlinkSlot(inputsUI[slotIndex].transform.GetChild(0).GetComponent<Image>()));
                }
                CameraController.Instance?.Shake(m_ShakeMagnitude, m_ShakeDuration);
                m_RejectFeel.Play(Vector3.zero);

                m_IsRejecting = true;
                SequenceManager.Instance.RemoveLastAction();
                m_IsRejecting = false;
                return;
            }
        }

        for (int i = 0; i < slots && i < inputsUI.Length; i++)
        {
            if (inputsUI[i] == null) continue;
            SetAlpha(inputsUI[i], i < count ? m_ActiveAlpha : m_InactiveAlpha);
        }

        // The slot a command just landed in pops — feedback for the input the player just
        // gave, on the box it went into. Only on an ADDITION: an undo, a turn-end clear and
        // the rejection's own removal all come back through here too.
        if (count > m_PreviousSequenceCount)
            PopSlot(count - 1);

        // When a wildcard (Any) slot is filled, show the sprite of the actual input chosen, but not for Interact
        if (count > m_PreviousSequenceCount)
        {
            int newIndex = count - 1;
            if (m_CorrectSequence != null && newIndex < m_CorrectSequence.Length
                && m_CorrectSequence[newIndex] == ActionTypeEnum.Any
                && newIndex < inputsUI.Length && inputsUI[newIndex] != null)
            {
                var actualAction = filteredActions[newIndex];
                if (actualAction != ActionTypeEnum.Interact)
                {
                    Sprite actualSprite = GetSpriteForAction(actualAction);
                    if (actualSprite != null)
                    {
                        inputsUI[newIndex].sprite = m_AnySprite;
                        Image inputChild = inputsUI[newIndex].transform.GetChild(0).GetComponent<Image>();
                        inputChild.sprite = actualSprite;
                    }
                        
                }
            }
        }

        // When a wildcard slot is un-filled (undo), restore the Any sprite.
        if (count < m_PreviousSequenceCount)
        {
            int removedIndex = count;
            if (m_CorrectSequence != null && removedIndex < m_CorrectSequence.Length
                && m_CorrectSequence[removedIndex] == ActionTypeEnum.Any
                && removedIndex < inputsUI.Length && inputsUI[removedIndex] != null
                && m_AnySprite != null)
            {
                inputsUI[removedIndex].sprite = m_AnySprite;
                Image inputChild = inputsUI[removedIndex].transform.GetChild(0).GetComponent<Image>();
                inputChild.sprite = m_AnySprite;
            }
        }

        // When the sequence is cleared (turn ended), also dim the Enter hint
        if (count == 0)
        {
            AssignSlotSprites(); // restore Any slots back to the Any sprite
            SetSubmitAlpha(m_InactiveAlpha);
            ClearFills();        // turn over — however it ended, nothing is executing now
        }
        else if (count >= slots)
            SetSubmitAlpha(m_ActiveAlpha);

        UpdateButtonIndication(count);
        m_PreviousSequenceCount = count;
    }

    private void OnSubmit(InputAction.CallbackContext ctx)
    {
        SetSubmitAlpha(m_ActiveAlpha);
    }

    // â”€â”€â”€ Helpers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private void AssignSlotSprites()
    {
        if (m_CorrectSequence == null || inputsUI == null) return;
        for (int i = 0; i < m_CorrectSequence.Length && i < inputsUI.Length; i++)
        {
            if (inputsUI[i] == null) continue;
            Sprite s = GetSpriteForAction(m_CorrectSequence[i]);
            if (s != null)
            {
                inputsUI[i].sprite = m_InteractSprite;
                Image inputChild = inputsUI[i].transform.GetChild(0).GetComponent<Image>();
                inputChild.sprite = s;
            }

        }
    }

    /// <summary>
    /// Shows or hides the command row and its Enter hint. Co-op levels hide it: the two-row
    /// <see cref="CoopQueueHUD"/> draws every robot's queue instead.
    /// </summary>
    public void SetRowVisible(bool visible)
    {
        SetGroupVisible(inputContainer, visible);
        if (m_ButtonIndicationRT != null) SetGroupVisible(m_ButtonIndicationRT, visible);
    }

    private static void SetGroupVisible(Transform t, bool visible)
    {
        if (t == null) return;
        CanvasGroup g = t.GetComponent<CanvasGroup>();
        if (g == null) g = t.gameObject.AddComponent<CanvasGroup>();
        g.alpha = visible ? 1f : 0f;
        g.blocksRaycasts = visible;
    }

    /// <summary>
    /// The sprite this HUD draws for <paramref name="action"/>, or null when none is assigned.
    /// Public so anything else showing the same actions — <see cref="PreviousInputDisplay"/>'s
    /// last-attempt recap — reads the icons from here rather than having them authored a
    /// second time and drifting out of step with the HUD.
    /// </summary>
    public Sprite GetSpriteForAction(ActionTypeEnum action)
    {
        return action switch
        {
            ActionTypeEnum.Left => m_LeftSprite,
            ActionTypeEnum.Right => m_RightSprite,
            ActionTypeEnum.Jump => m_JumpSprite,
            ActionTypeEnum.JumpRight => m_JumpRightSprite != null ? m_JumpRightSprite : m_JumpSprite,
            ActionTypeEnum.JumpLeft => m_JumpLeftSprite != null ? m_JumpLeftSprite : m_JumpSprite,
            ActionTypeEnum.Interact => m_InteractSprite,
            ActionTypeEnum.Any => m_AnySprite,
            _ => null
        };
    }

    private void RefreshAll()
    {
        RefreshSequenceSlots();
        SetSubmitAlpha(m_InactiveAlpha);
        UpdateButtonIndication(0);
    }

    private void SetSubmitAlpha(float alpha)
    {
        int slots = SequenceManager.Instance != null ? SequenceManager.Instance.MaxLength : 6;
        for (int i = slots; i < inputsUI.Length; i++)
        {
            if (inputsUI[i] == null) continue;
            SetAlpha(inputsUI[i], alpha);
        }
    }

    // Moves the buttonIndication to sit on top of the next slot to be filled.
    // index == count means "pointing at the slot the player will fill next".
    // When all sequence slots are filled (count == maxLength) it advances to the
    // first Enter/Submit hint image, telling the player to press Enter.
    private void UpdateButtonIndication(int count)
    {
        if (m_ButtonIndicationRT == null || inputsUI == null) return;

        int slots = SequenceManager.Instance != null ? SequenceManager.Instance.MaxLength : 6;
        if (count >= slots)
        {
            m_ButtonIndicationRT.gameObject.SetActive(false);
            return;
        }

        m_ButtonIndicationRT.gameObject.SetActive(true);
        int indicatorIndex = Mathf.Clamp(count, 0, inputsUI.Length - 1);
        Image target = inputsUI[indicatorIndex];
        if (target != null)
        {
            // The slots are instantiated into a layout group, which doesn't position
            // them until the next layout pass (after Start). Force the rebuild now so
            // the very first placement reads each slot's final position, not its
            // pre-layout origin — otherwise the indicator starts in the wrong spot.
            if (inputContainer is RectTransform containerRT)
                LayoutRebuilder.ForceRebuildLayoutImmediate(containerRT);

            m_IndicatorSlot = target.rectTransform;
            m_ButtonIndicationRT.position = SlotCentre(m_IndicatorSlot);
        }
    }

    // Placed once per sequence change, and then it FOLLOWS its slot, because the row moves
    // under it: a slot pops every time a command lands in it, and the level build
    // pops the whole HUD in from nothing. Placed once and left alone, the indicator would
    // come away from the row the first time either of those ran.
    private void LateUpdate()
    {
        if (m_ButtonIndicationRT == null || m_IndicatorSlot == null) return;
        if (!m_ButtonIndicationRT.gameObject.activeSelf) return;

        m_ButtonIndicationRT.position = SlotCentre(m_IndicatorSlot);
    }

    // The middle of the box the layout gave a slot, read in the CONTAINER's space rather than
    // through the slot's own TransformPoint.
    //
    // That distinction matters because a slot's scale is not its own for the whole level: the
    // level build pops the HUD in from nothing, and this placement runs from Start, while the
    // slots are still at zero scale. Scaled through the slot, its centre collapses onto its
    // pivot — and these slots pivot on their BOTTOM edge, so the indicator landed half a slot
    // low and stayed there, since it is only placed again when the sequence changes.
    private static Vector3 SlotCentre(RectTransform slot)
    {
        Vector2 centre = slot.rect.center;

        return slot.parent is RectTransform container
            ? container.TransformPoint(slot.localPosition + (Vector3)centre)
            : slot.TransformPoint(centre);
    }

    // ─── Queue Pop ────────────────────────────────────────────────────────────

    private void PopSlot(int slotIndex)
    {
        if (inputsUI == null || slotIndex < 0 || slotIndex >= inputsUI.Length) return;
        if (inputsUI[slotIndex] == null) return;

        Transform t = inputsUI[slotIndex].transform;

        // A pop still running is restarted from its own resting scale, not from wherever it
        // had grown to — otherwise fast presses would ratchet the slot up.
        if (m_PopCoroutines[slotIndex] != null)
            StopCoroutine(m_PopCoroutines[slotIndex]);
        else
            m_PopBaseScales[slotIndex] = t.localScale;

        m_PopCoroutines[slotIndex] = StartCoroutine(PopRoutine(slotIndex, t));
    }

    private IEnumerator PopRoutine(int slotIndex, Transform t)
    {
        Vector3 baseScale = m_PopBaseScales[slotIndex];
        float half = Mathf.Max(0.01f, m_PopDuration * 0.5f);

        // Scale in: ease out to the peak.
        for (float e = 0f; e < half; e += Time.unscaledDeltaTime)
        {
            float k = 1f - (1f - e / half) * (1f - e / half);
            t.localScale = baseScale * Mathf.Lerp(1f, m_PopScale, k);
            yield return null;
        }

        // Scale out: ease in-out back to rest.
        for (float e = 0f; e < half; e += Time.unscaledDeltaTime)
        {
            float k = Mathf.SmoothStep(0f, 1f, e / half);
            t.localScale = baseScale * Mathf.Lerp(m_PopScale, 1f, k);
            yield return null;
        }

        t.localScale = baseScale;
        m_PopCoroutines[slotIndex] = null;
    }

    // ─── Execution Fill ───────────────────────────────────────────────────────

    // Interact commands have no slot of their own (see RefreshSequenceSlots), so a sequence
    // index maps to the number of non-Interact commands before it. -1 for an Interact.
    private static int SequenceIndexToSlot(int sequenceIndex)
    {
        if (SequenceManager.Instance == null) return -1;
        var seq = SequenceManager.Instance.Sequence;
        if (sequenceIndex < 0 || sequenceIndex >= seq.Count) return -1;
        if (seq[sequenceIndex] == ActionTypeEnum.Interact) return -1;

        int slot = 0;
        for (int i = 0; i < sequenceIndex; i++)
            if (seq[i] != ActionTypeEnum.Interact) slot++;
        return slot;
    }

    private void HandleCommandStarted(int sequenceIndex)
    {
        int slot = SequenceIndexToSlot(sequenceIndex);
        if (slot < 0 || m_Fills == null || slot >= m_Fills.Length || m_Fills[slot] == null) return;

        m_ExecutingSlot = slot;
        m_ExecutingAction = SequenceManager.Instance.Sequence[sequenceIndex];
        m_ExecutingElapsed = 0f;
        m_ExecutingEstimate = m_MeasuredDurations.TryGetValue(m_ExecutingAction, out float measured)
            ? measured
            : m_DefaultCommandDuration;

        Image fill = m_Fills[slot];
        fill.sprite = inputsUI[slot].sprite; // same shape as the box it fills
        fill.color = m_FillColor;
        fill.fillAmount = 0f;
        fill.enabled = true;
    }

    private void HandleCommandFinished(int sequenceIndex)
    {
        int slot = SequenceIndexToSlot(sequenceIndex);
        if (slot < 0 || slot != m_ExecutingSlot) return;

        m_MeasuredDurations[m_ExecutingAction] = Mathf.Max(0.05f, m_ExecutingElapsed);

        Image fill = m_Fills[slot];
        fill.fillAmount = 1f;
        fill.color = m_FillDoneColor;
        m_ExecutingSlot = -1;
    }

    private void Update()
    {
        if (m_ExecutingSlot < 0) return;

        m_ExecutingElapsed += Time.deltaTime;
        float progress = Mathf.Clamp01(m_ExecutingElapsed / Mathf.Max(0.01f, m_ExecutingEstimate));
        m_Fills[m_ExecutingSlot].fillAmount = progress * m_FillHoldCap;
    }

    private void ClearFills()
    {
        m_ExecutingSlot = -1;
        if (m_Fills == null) return;
        foreach (Image fill in m_Fills)
        {
            if (fill == null) continue;
            fill.fillAmount = 0f;
            fill.enabled = false;
        }
    }

    private void StopBlinkImmediate()
    {
        if (m_BlinkCoroutine == null) return;
        StopCoroutine(m_BlinkCoroutine);
        m_BlinkCoroutine = null;
        if (m_BlinkingSlot != null)
        {
            m_BlinkingSlot.color = m_BlinkOriginalColor;
            m_BlinkingSlot = null;
        }
    }

    private IEnumerator BlinkSlot(Image slot)
    {
        m_BlinkingSlot = slot;
        m_BlinkOriginalColor = slot.color;
        Color wrong = m_WrongColor;
        wrong.a = m_BlinkOriginalColor.a;
        for (int i = 0; i < m_BlinkCount; i++)
        {
            slot.color = wrong;
            yield return new WaitForSecondsRealtime(m_BlinkDuration);
            slot.color = m_BlinkOriginalColor;
            yield return new WaitForSecondsRealtime(m_BlinkDuration);
        }
        m_BlinkCoroutine = null;
        m_BlinkingSlot = null;
    }

    private static void SetAlpha(Image image, float alpha)
    {
        Color c = image.color;
        c.a = alpha;
        image.color = c;
    }
}
