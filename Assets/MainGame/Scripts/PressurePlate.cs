using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// A floor plate that is ACTIVE ONLY WHILE SOMETHING IS STANDING ON IT.
///
/// THE RULE. The plate is one solid ground cell. It is pressed while the player or a
/// <see cref="PushBrick"/> rests in the cell directly above it, and released the moment that
/// cell is empty again. There is no latch: step off and whatever it drives goes straight back.
/// To keep it held while the player walks away, push a brick onto it.
///
/// "Rests in the cell" is the same cell test the spikes use, not a collider touch: the body's
/// centre must be within <see cref="k_RestTolerance"/> of the cell's centre. So a body that is
/// standing (or walking across) on the plate presses it, while a jump arc that passes over it
/// does not. A brick destroyed by a laser is deactivated and stops pressing on its own.
///
/// What it drives:
///   • <see cref="m_TargetSpikes"/> — each one FLIPS when the plate goes down and flips back
///     when it comes up. Mixing on- and off-starting spikes lets one plate swap which cells
///     are safe, the same convention <see cref="SpikeToggleSwitch"/> uses.
///   • <see cref="m_OnPressed"/> / <see cref="m_OnReleased"/> — for anything else.
///
/// Reset. On <see cref="GameManager.OnFullReset"/> the plate pops up silently; the spikes snap
/// back to their own start states by themselves, and the plate re-reads what is on it on the
/// next frame (so a brick that starts on the plate presses it again).
///
/// LAYOUT. The root sits on the centre of the plate's cell — an integer pair on the grid (see
/// <see cref="GridWorld"/>) — on the Ground layer, with a 1x1 collider, exactly like a floor
/// tile. Art comes from the Figma file "RE RE RE", section "Pressure Plate"; build the prefab
/// with Tools > Pressure Plate > Build Prefab.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(BoxCollider2D))]
public class PressurePlate : MonoBehaviour
{
    // How far a body's centre may sit from the centre of the cell above the plate and still
    // count as resting on it. Below half a cell, so a body is only ever on one plate.
    private const float k_RestTolerance = 0.3f;

    // The art is authored at 72 px per cell.
    private const float k_PixelsPerUnit = 72f;

    [Header("What Presses It")]
    [Tooltip("The player standing on the plate presses it.")]
    [SerializeField] private bool m_PlayerPresses = true;

    [Tooltip("A push brick resting on the plate presses it — the way to keep it held down.")]
    [SerializeField] private bool m_BricksPress = true;

    [Tooltip("Tag used to identify the player.")]
    [SerializeField] private string m_PlayerTag = "Player";

    [Header("Targets")]
    [Tooltip("Spikes flipped while the plate is held down, and flipped back when it is released.")]
    [SerializeField] private ToggleSpike[] m_TargetSpikes;

    [Tooltip("Raised when the plate goes down.")]
    [SerializeField] private UnityEvent m_OnPressed = new UnityEvent();

    [Tooltip("Raised when the plate comes back up (also on a level reset, if it was down).")]
    [SerializeField] private UnityEvent m_OnReleased = new UnityEvent();

    [Header("Visuals")]
    [Tooltip("The pad — moved down by Pad Travel while pressed.")]
    [SerializeField] private SpriteRenderer m_Pad;

    [Tooltip("Pad art while up (amber).")]
    [SerializeField] private Sprite m_PadIdleSprite;

    [Tooltip("Pad art while held down (green).")]
    [SerializeField] private Sprite m_PadPressedSprite;

    [Tooltip("Lamp glow on the plate's face, shown only while pressed.")]
    [SerializeField] private GameObject m_LampOn;

    [Tooltip("How far the pad sinks when pressed, in art pixels (72 px = one cell). " +
             "11 puts the pad's top flush with the floor.")]
    [SerializeField] private float m_PadTravelPixels = 11f;

    [Tooltip("Seconds the pad takes to sink.")]
    [SerializeField, Min(0f)] private float m_PressTime = 0.05f;

    [Tooltip("Seconds the pad takes to rise back up.")]
    [SerializeField, Min(0f)] private float m_ReleaseTime = 0.12f;

    /// <summary>True while something is resting on the plate.</summary>
    public bool IsPressed { get; private set; }

    // How far down the pad is: 0 = up, 1 = fully pressed.
    private float m_PadDepth;
    private Vector3 m_PadRestPosition;

    // Reused so the per-frame check allocates no garbage.
    private readonly List<Collider2D> m_OverlapResults = new List<Collider2D>();
    private ContactFilter2D m_NoFilter;

    // --- Lifecycle --------------------------------------------------------------

    private void Awake()
    {
        m_NoFilter = ContactFilter2D.noFilter;
        if (m_Pad != null) m_PadRestPosition = m_Pad.transform.localPosition;
        ApplyVisual(true);
    }

    private void OnEnable() => GameManager.OnFullReset += OnFullReset;

    private void OnDisable()
    {
        GameManager.OnFullReset -= OnFullReset;

        // A plate that is switched off is nothing to stand on — let go of what it holds.
        if (IsPressed) SetPressed(false, playSound: false);
    }

    // Polled rather than trigger-driven: the player is a kinematic body and bricks are moved
    // by script, the same reason SpikeToggleSwitch polls.
    private void Update()
    {
        bool occupied = IsOccupied();
        if (occupied != IsPressed) SetPressed(occupied, playSound: true);

        AnimatePad();
    }

    // --- Pressing ---------------------------------------------------------------

    private bool IsOccupied()
    {
        Vector2 cell = GridWorld.SnapToCell((Vector2)transform.position) + Vector2.up * GridWorld.CellSize;

        int count = Physics2D.OverlapBox(cell, Vector2.one * (GridWorld.CellSize * 0.9f), 0f,
                                         m_NoFilter, m_OverlapResults);
        for (int i = 0; i < count; i++)
        {
            Collider2D hit = m_OverlapResults[i];
            if (hit == null || hit.isTrigger || !hit.enabled) continue;

            Transform body = PressingBody(hit);
            if (body == null) continue;

            Vector2 offset = (Vector2)body.position - cell;
            if (Mathf.Abs(offset.x) <= k_RestTolerance && Mathf.Abs(offset.y) <= k_RestTolerance)
                return true;
        }

        return false;
    }

    // The transform whose position decides whether this collider's owner rests on the plate,
    // or null when it is not something that presses plates.
    private Transform PressingBody(Collider2D hit)
    {
        if (m_PlayerPresses && hit.CompareTag(m_PlayerTag)) return hit.transform;

        if (m_BricksPress)
        {
            PushBrick brick = hit.GetComponentInParent<PushBrick>();
            if (brick != null) return brick.transform;
        }

        return null;
    }

    private void SetPressed(bool pressed, bool playSound)
    {
        IsPressed = pressed;

        if (m_TargetSpikes != null)
            foreach (ToggleSpike spike in m_TargetSpikes)
                if (spike != null) spike.Toggle();

        if (pressed) m_OnPressed?.Invoke();
        else m_OnReleased?.Invoke();

        if (playSound)
        {
            if (pressed) AudioManager.Instance?.PlayControlEnter();
            else AudioManager.Instance?.PlayControlExit();
        }

        ApplyVisual(false);
    }

    // The spikes snap back to their own start states on this same event, so the plate must
    // NOT flip them — it only forgets it was down. Whatever rests on it after the reset
    // (a brick that starts there) presses it again on the next Update.
    private void OnFullReset()
    {
        bool wasPressed = IsPressed;
        IsPressed = false;
        m_PadDepth = 0f;
        ApplyVisual(true);

        if (wasPressed) m_OnReleased?.Invoke();
    }

    // --- Visuals ----------------------------------------------------------------

    private void AnimatePad()
    {
        float target = IsPressed ? 1f : 0f;
        if (Mathf.Approximately(m_PadDepth, target)) return;

        float duration = IsPressed ? m_PressTime : m_ReleaseTime;
        m_PadDepth = duration <= 0f
            ? target
            : Mathf.MoveTowards(m_PadDepth, target, Time.deltaTime / duration);

        ApplyPadPosition();
    }

    private void ApplyVisual(bool snap)
    {
        if (snap) m_PadDepth = IsPressed ? 1f : 0f;

        if (m_Pad != null)
        {
            Sprite sprite = IsPressed ? m_PadPressedSprite : m_PadIdleSprite;
            if (sprite != null) m_Pad.sprite = sprite;
        }

        if (m_LampOn != null) m_LampOn.SetActive(IsPressed);

        ApplyPadPosition();
    }

    private void ApplyPadPosition()
    {
        if (m_Pad == null) return;
        float drop = m_PadTravelPixels / k_PixelsPerUnit * m_PadDepth;
        m_Pad.transform.localPosition = m_PadRestPosition + Vector3.down * drop;
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        Vector3 cell = GridWorld.SnapToCell(transform.position) + Vector3.up * GridWorld.CellSize;
        Gizmos.color = new Color(0.63f, 0.89f, 0.01f, 0.6f);
        Gizmos.DrawWireCube(cell, Vector3.one * (k_RestTolerance * 2f));

        if (m_TargetSpikes == null) return;
        foreach (ToggleSpike spike in m_TargetSpikes)
            if (spike != null) Gizmos.DrawLine(transform.position, spike.transform.position);
    }
#endif
}
