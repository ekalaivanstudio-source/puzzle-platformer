using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Singleton. Manages the player's command queue for keyboard/gamepad input.
/// The player builds up actions via <see cref="DeviceInputProvider"/> one key press at a time,
/// then presses Submit (Enter/Start) to execute the full sequence.
/// </summary>
public class SequenceManager : MonoBehaviour, ISequenceSource
{
    public static SequenceManager Instance { get; private set; }

    // Driven by the level's LevelConfig (via LevelContext) at runtime. Kept serialized but
    // hidden so any existing per-scene value survives as a fallback when no config is set.
    [HideInInspector, SerializeField] private int m_MaxSequenceLength = 6;

    [HideInInspector, SerializeField] private bool m_RequireFullSequence = false;

    [Header("Feel")]
    [Tooltip("Played every time a command is queued. This is the single most-felt moment " +
             "in the game — the player presses these dozens of times per level — so it is " +
             "the lightest tick there is and nothing else. Sitting on the queue rather than " +
             "on the input code covers the keyboard, the gamepad and the on-screen buttons " +
             "from one place.")]
    [SerializeField] private FeelPreset m_QueueFeel = new FeelPreset
    {
        Haptic = HapticPattern.Selection,
    };

    [Tooltip("Played instead when the queue is already full and the press does nothing. " +
             "A different answer from the tick above is the whole point: the player should " +
             "be able to feel that the press was refused without looking up.")]
    [SerializeField] private FeelPreset m_QueueFullFeel = new FeelPreset
    {
        Haptic = HapticPattern.Warning,
        Cooldown = 0.25f,
    };


    // One queue per character. A single-character level only ever has slot 0, so everything
    // below behaves exactly as it did with one list. In a co-op level (see PlayerParty) each
    // character owns a slot, and every public member that takes no slot argument — Sequence,
    // AddAction, RemoveLastAction, ClearSequence, IsFull, ... — works on the ACTIVE slot, the
    // character currently selected with the switch key. The UI therefore always shows and
    // edits the selected character's queue without knowing that there is more than one.
    private readonly List<List<ActionTypeEnum>> m_Slots =
        new List<List<ActionTypeEnum>> { new List<ActionTypeEnum>() };
    private readonly List<List<ActionTypeEnum>> m_PreviousSlots =
        new List<List<ActionTypeEnum>> { new List<ActionTypeEnum>() };
    private int m_ActiveSlot;

    private List<ActionTypeEnum> m_Sequence => m_Slots[m_ActiveSlot];

    // Optional correct sequence â€” when set, CanExecute also requires an exact match.
    private ActionTypeEnum[] m_CorrectSequence;

    // The sequence submitted on the turn that has most recently ended. Survives the clear
    // below so the player can still see what they tried while entering their next attempt.
    private List<ActionTypeEnum> m_PreviousSequence => m_PreviousSlots[m_ActiveSlot];

    /// <summary>Read-only view of the current queued command sequence.</summary>
    public IReadOnlyList<ActionTypeEnum> Sequence => m_Sequence;

    /// <summary>
    /// Read-only view of the sequence the player submitted on the last turn that ended —
    /// their previous attempt. Empty until a turn has actually ended, and never emptied
    /// afterwards: each finished attempt replaces the one before it.
    /// Drawn by <see cref="PreviousInputDisplay"/>.
    /// </summary>
    public IReadOnlyList<ActionTypeEnum> PreviousSequence => m_PreviousSequence;

    // â”€â”€â”€ ISequenceSource â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    public int SequenceLength => m_Sequence.Count;

    // Co-op: Submit runs every character at once, so it is allowed as soon as ANY character has
    // something queued (a character with an empty queue simply stands still for the run). With
    // Require Full Sequence on, every character that has a queue must have filled it. The
    // level's correct-sequence check describes one character's solution and is not applied.
    public bool CanExecute
    {
        get
        {
            if (!IsMultiSlot)
                return m_RequireFullSequence ? (IsFull && IsSequenceCorrect()) : !IsEmpty;

            bool any = false;
            foreach (List<ActionTypeEnum> slot in m_Slots)
            {
                if (slot.Count == 0) continue;
                if (m_RequireFullSequence && slot.Count < m_MaxSequenceLength) return false;
                any = true;
            }
            return any;
        }
    }

    public ActionTypeEnum? GetActionAt(int index)
    {
        if (index < 0 || index >= m_Sequence.Count) return null;
        return m_Sequence[index];
    }

    // ─── Per-character slots (co-op) ─────────────────────────────────────────

    /// <summary>True once more than one character has a queue — i.e. in a co-op level.</summary>
    public bool IsMultiSlot => m_Slots.Count > 1;

    /// <summary>Number of character queues.</summary>
    public int SlotCount => m_Slots.Count;

    /// <summary>The queue that the input, the UI and every slot-less member act on.</summary>
    public int ActiveSlot => m_ActiveSlot;

    /// <summary>Makes sure there is one queue per character. Called by <see cref="PlayerParty"/>.</summary>
    public void EnsureSlots(int count)
    {
        while (m_Slots.Count < count)
        {
            m_Slots.Add(new List<ActionTypeEnum>());
            m_PreviousSlots.Add(new List<ActionTypeEnum>());
        }
    }

    /// <summary>
    /// Selects which character's queue the input edits and the UI shows. Raises both change
    /// events so every sequence display redraws for the newly selected character.
    /// </summary>
    public void SetActiveSlot(int slot)
    {
        if (slot < 0) slot = 0;
        EnsureSlots(slot + 1);
        if (slot == m_ActiveSlot) return;

        m_ActiveSlot = slot;
        OnSequenceChanged?.Invoke();
        OnPreviousSequenceChanged?.Invoke();
    }

    /// <summary>Number of actions queued for one character.</summary>
    public int GetSequenceLength(int slot) =>
        slot >= 0 && slot < m_Slots.Count ? m_Slots[slot].Count : 0;

    /// <summary>The action one character has queued at <paramref name="index"/>, or null.</summary>
    public ActionTypeEnum? GetActionAt(int slot, int index)
    {
        if (slot < 0 || slot >= m_Slots.Count) return null;
        List<ActionTypeEnum> list = m_Slots[slot];
        if (index < 0 || index >= list.Count) return null;
        return list[index];
    }

    /// <summary>Read-only view of one character's queue.</summary>
    public IReadOnlyList<ActionTypeEnum> GetSequence(int slot) =>
        slot >= 0 && slot < m_Slots.Count ? m_Slots[slot] : null;

    /// <summary>Read-only view of one character's previous attempt.</summary>
    public IReadOnlyList<ActionTypeEnum> GetPreviousSequence(int slot) =>
        slot >= 0 && slot < m_PreviousSlots.Count ? m_PreviousSlots[slot] : null;

    /// <summary>
    /// Raised with the slot whenever one character's queue changes — through the slot-less
    /// members (the active slot) or the per-slot ones below. <see cref="OnSequenceChanged"/>
    /// still fires only for the active slot, which is all the single-queue HUD draws.
    /// </summary>
    public event Action<int> OnSlotChanged;

    /// <summary>True when one character's queue is full.</summary>
    public bool IsSlotFull(int slot) => GetSequenceLength(slot) >= m_MaxSequenceLength;

    // ─── Per-slot editing (two-player modes) ─────────────────────────────────
    // In local two-player and online play each person types for their own robot at the same
    // time, so the queue is named explicitly instead of going through the active slot.

    /// <summary>Appends an action to one character's queue. False when it is full.</summary>
    public bool AddAction(int slot, ActionTypeEnum action)
    {
        if (slot < 0) return false;
        EnsureSlots(slot + 1);
        if (IsSlotFull(slot))
        {
            m_QueueFullFeel.Play(Vector3.zero);
            return false;
        }
        m_Slots[slot].Add(action);
        m_QueueFeel.Play(Vector3.zero);
        RaiseSlotChanged(slot);
        return true;
    }

    /// <summary>Removes the last action of one character's queue.</summary>
    public bool RemoveLastAction(int slot)
    {
        if (GetSequenceLength(slot) == 0) return false;
        m_Slots[slot].RemoveAt(m_Slots[slot].Count - 1);
        m_QueueFeel.Play(Vector3.zero);
        RaiseSlotChanged(slot);
        return true;
    }

    /// <summary>Clears one character's queue.</summary>
    public bool ClearSequence(int slot)
    {
        if (GetSequenceLength(slot) == 0) return false;
        m_Slots[slot].Clear();
        RaiseSlotChanged(slot);
        return true;
    }

    /// <summary>Replaces one character's queue (online: the partner's queue as it arrives).</summary>
    public void SetSequence(int slot, IReadOnlyList<ActionTypeEnum> actions)
    {
        if (slot < 0) return;
        EnsureSlots(slot + 1);
        List<ActionTypeEnum> list = m_Slots[slot];
        bool same = actions != null && list.Count == actions.Count;
        for (int i = 0; same && i < list.Count; i++) same = list[i] == actions[i];
        if (same || (actions == null && list.Count == 0)) return;

        list.Clear();
        if (actions != null)
            for (int i = 0; i < actions.Count && i < m_MaxSequenceLength; i++) list.Add(actions[i]);
        RaiseSlotChanged(slot);
    }

    private void RaiseSlotChanged(int slot)
    {
        OnSlotChanged?.Invoke(slot);
        if (slot == m_ActiveSlot) OnSequenceChanged?.Invoke();
    }

    // â”€â”€â”€ Properties â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>Maximum allowed number of queued actions.</summary>
    public int MaxLength => m_MaxSequenceLength;

    /// <summary>Overrides the maximum sequence length at runtime (e.g. driven by a level's correct sequence).</summary>
    public void SetMaxLength(int length) { m_MaxSequenceLength = Mathf.Max(1, length); }

    /// <summary>
    /// Registers the correct sequence for this level. When set, <see cref="CanExecute"/> will
    /// return false unless the queued sequence exactly matches. Pass null to disable the check.
    /// </summary>
    public void SetCorrectSequence(ActionTypeEnum[] sequence) { m_CorrectSequence = sequence; }

    /// <summary>
    /// Read-only view of the correct sequence registered for this level, or null when none is set.
    /// Read by <see cref="AutoPlayTester"/> so the solution it plays back does not have to be
    /// authored a second time when the level's correct sequence is already concrete.
    /// </summary>
    public IReadOnlyList<ActionTypeEnum> CorrectSequence => m_CorrectSequence;

    /// <summary>True when the queue has reached its maximum length.</summary>
    public bool IsFull => m_Sequence.Count >= m_MaxSequenceLength;

    /// <summary>True when no actions have been queued.</summary>
    public bool IsEmpty => m_Sequence.Count == 0;

    // Returns true when no correct sequence is registered, or when the current
    // sequence exactly matches the registered correct sequence.
    // Slots set to ActionTypeEnum.Any are wildcards and match any queued action.
    private bool IsSequenceCorrect()
    {
        if (m_CorrectSequence == null || m_CorrectSequence.Length == 0) return true;
        if (m_Sequence.Count != m_CorrectSequence.Length) return false;
        for (int i = 0; i < m_CorrectSequence.Length; i++)
        {
            if (m_CorrectSequence[i] == ActionTypeEnum.Any) continue;  // wildcard
            if (m_Sequence[i] != m_CorrectSequence[i]) return false;
        }
        return true;
    }

    /// <summary>Fired whenever the sequence is modified (add, remove, or clear).</summary>
    public event Action OnSequenceChanged;

    /// <summary>
    /// Fired when a finished turn's sequence has been recorded into
    /// <see cref="PreviousSequence"/>, i.e. once per attempt that actually ran.
    /// </summary>
    public event Action OnPreviousSequenceChanged;

    // â”€â”€â”€ Lifecycle â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        ApplyConfig();
    }

    /// <summary>Copies the sequence settings from the level's config, if one is present.</summary>
    private void ApplyConfig()
    {
        LevelConfig cfg = LevelContext.Instance != null ? LevelContext.Instance.Config : null;
        if (cfg == null) return;

        m_MaxSequenceLength = Mathf.Max(1, cfg.sequence.maxSequenceLength);
        m_RequireFullSequence = cfg.sequence.requireFullSequence;
    }

    private void OnValidate()
    {
        if (m_MaxSequenceLength <= 0) m_MaxSequenceLength = 1;
    }

    // â”€â”€â”€ Public API â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Appends an action to the end of the queue.
    /// Returns false and logs a message if the queue is already full.
    /// </summary>
    public bool AddAction(ActionTypeEnum action)
    {
        if (IsFull)
        {
            Debug.Log($"[SequenceManager] Queue is full ({m_MaxSequenceLength} actions max).");
            m_QueueFullFeel.Play(Vector3.zero);
            return false;
        }

        m_Sequence.Add(action);
        m_QueueFeel.Play(Vector3.zero);
        OnSequenceChanged?.Invoke();
        OnSlotChanged?.Invoke(m_ActiveSlot);
        return true;
    }

    /// <summary>Removes the last added action (undo last key press).</summary>
    public void RemoveLastAction()
    {
        if (IsEmpty) return;
        m_Sequence.RemoveAt(m_Sequence.Count - 1);
        m_QueueFeel.Play(Vector3.zero);
        OnSequenceChanged?.Invoke();
        OnSlotChanged?.Invoke(m_ActiveSlot);
    }

    /// <summary>Clears all queued actions.</summary>
    public void ClearSequence()
    {
        if (IsEmpty) return;
        m_Sequence.Clear();
        OnSequenceChanged?.Invoke();
        OnSlotChanged?.Invoke(m_ActiveSlot);
    }

    /// <summary>
    /// Records the attempt and clears the queue at turn end. Called by
    /// <see cref="GameManager.StopExecution"/>, which every way a turn can finish runs
    /// through — a completed run, a death, a checkpoint, or a trap.
    /// </summary>
    public void OnTurnEnded()
    {
        if (!IsMultiSlot)
        {
            RecordAttempt();
            ClearSequence();
            return;
        }

        // Co-op: the turn belonged to every character, so every queue is recorded and cleared.
        bool recorded = false, cleared = false;
        for (int i = 0; i < m_Slots.Count; i++)
        {
            if (m_Slots[i].Count == 0) continue;
            m_PreviousSlots[i].Clear();
            m_PreviousSlots[i].AddRange(m_Slots[i]);
            m_Slots[i].Clear();
            recorded = cleared = true;
            OnSlotChanged?.Invoke(i);
        }
        if (recorded) OnPreviousSequenceChanged?.Invoke();
        if (cleared) OnSequenceChanged?.Invoke();
    }

    // Snapshots the queue as the player's previous attempt, just before it is cleared.
    //
    // An empty queue is deliberately NOT recorded: it means no attempt ran (the turn was
    // ended by something other than the player submitting a sequence), and blanking the
    // recap in that case would take away the very thing the player is re-reading.
    private void RecordAttempt()
    {
        if (IsEmpty) return;

        m_PreviousSequence.Clear();
        m_PreviousSequence.AddRange(m_Sequence);
        OnPreviousSequenceChanged?.Invoke();
    }

}

