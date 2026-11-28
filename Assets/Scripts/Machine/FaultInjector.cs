using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;

// Fault injector (test harness): injects disturbances into the PLANT MODEL so the PLC's fault handling can be shown.
// It writes no PLC signal and does not use IMachineIO: how the machine reacts is decided by the PLC alone.
//   D = dense infeed on/off: boxes too close to be tracked one by one (the PLC should go to FAULT SPACING;
//       since the chatter filter it often gives BOX_TOO_LONG, open finding 2026-11-26)
//   C = clear the belt: every box rises, shrinks and is removed (the "operator" clears the machine); also ends dense infeed
//   J = pusher jam: arm (the rod sticks on its next outward stroke) / clear (maintenance frees the rod).
//       The PLC should go to FAULT EXTEND_TIMEOUT and refuse Reset until the rod is home (decision 46).
// Kept apart from OperatorPanel on purpose: the panel models the real operator buttons; this does not exist on a real machine.
public class FaultInjector : MonoBehaviour
{
    [SerializeField] BoxSpawner spawner;
    [SerializeField] PusherActuator pusher;  // Pusher_Rod; only used by key J
    // Dense infeed = "spawn as soon as the spot is free": the spawner retries every 0.1 s (5 cm of belt travel), so boxes
    // arrive nearly touching (double feed) and the next box reaches the eye while a red one still travels to the plate -> SPACING.
    // A tuned interval (0.5 s, 0.62 s) did not work: when a try found the spot still occupied (a new box slips briefly
    // before it reaches belt speed), the spawner waited a whole interval more and the spacing doubled.
    // A constant, not an Inspector field: it is a physical limit, not a setting (and Inspector values hide code changes).
    const float DenseInterval = 0.1f;
    [SerializeField] float clearDuration = 1f;    // s for a box to rise and shrink away
    [SerializeField] float clearRise = 1f;        // m
    [SerializeField] int labelFontSize = 20;

    bool dense;
    float savedInterval;   // the spawner's interval before dense infeed was switched on

    // Read-only for the recorder (plant event "denseOn" / "denseOff"); only the D and C keys change it.
    public bool IsDense => dense;

    // How often the belt was cleared (key C). Read-only for the recorder (plant event "beltCleared"): a counter
    // instead of a flag, so two presses within one frame of the recorder are not lost.
    public int ClearCount { get; private set; }
    GUIStyle labelStyle;

    // Fail fast: a missing reference would make a demo key silently do nothing.
    void Awake()
    {
        if (spawner == null || pusher == null)
        {
            Debug.LogError($"{name}: Spawner or Pusher is not set. Component disabled.", this);
            enabled = false;
        }
    }

    // Reads the demo keys; acts only on the press, never every frame.
    void Update()
    {
        var kb = Keyboard.current;
        if (kb == null) return;

        if (kb.dKey.wasPressedThisFrame) SetDense(!dense);
        if (kb.cKey.wasPressedThisFrame) ClearBoxes();
        if (kb.jKey.wasPressedThisFrame) ToggleJam();
    }

    // J: arms a jam if none is armed or active, otherwise clears it (one key, two states).
    void ToggleJam()
    {
        if (pusher.JamArmed || pusher.IsJammed) pusher.ClearJam();
        else pusher.ArmJam();
    }

    // Switches dense infeed on (remembering the normal interval) or off (restoring it).
    void SetDense(bool on)
    {
        if (on == dense) return;
        if (on)
        {
            savedInterval = spawner.Interval;
            spawner.Interval = DenseInterval;
        }
        else
        {
            spawner.Interval = savedInterval;
        }
        dense = on;
    }

    // Ends dense infeed and removes every box in the scene with a short rise-and-shrink animation.
    void ClearBoxes()
    {
        SetDense(false);  // otherwise the belt would fill up again right after Reset + Start
        ClearCount++;
        foreach (BoxColour box in FindObjectsByType<BoxColour>(FindObjectsSortMode.None))
            StartCoroutine(RiseAndVanish(box));
    }

    // Animates one box upwards while shrinking it, then destroys it.
    // The collider is switched off at once: the beam and the colour sensor see a free belt immediately,
    // so the PLC accepts the Reset without waiting for the animation.
    IEnumerator RiseAndVanish(BoxColour box)
    {
        GameObject go = box.gameObject;
        Destroy(box);  // no longer a "box": a second C press, the sensors and BinSink ignore it from now on
        if (go.TryGetComponent(out Rigidbody rb)) rb.isKinematic = true;  // physics off: the animation moves it
        if (go.TryGetComponent(out Collider col)) col.enabled = false;     // out of the beam at once

        Vector3 startPos = go.transform.position;
        Vector3 startScale = go.transform.localScale;
        for (float t = 0f; t < clearDuration; t += Time.deltaTime)
        {
            if (go == null) yield break;  // already removed (e.g. a BinSink timer fired)
            float k = t / clearDuration;
            go.transform.position = startPos + Vector3.up * (clearRise * k);
            go.transform.localScale = startScale * (1f - k);
            yield return null;
        }
        if (go != null) Destroy(go);
    }

    // Small label top-left while an injected fault is active, so a viewer knows the disturbance is deliberate.
    // Top-left since M3 (his choice 2026-11-25): the old operator HUD left that place free, and the bottom was crowded.
    // Not part of the HMI on purpose: a real HMI cannot know that a fault was injected; this note is for the viewer.
    // Display only: OnGUI may run several times per frame and must not change state.
    void OnGUI()
    {
        string text = LabelText();
        if (text == null) return;  // nothing injected: no label
        if (labelStyle == null)
            labelStyle = new GUIStyle(GUI.skin.label) { fontSize = labelFontSize, richText = true };

        Vector2 size = labelStyle.CalcSize(new GUIContent(text));
        GUI.Box(new Rect(10, 10, size.x + 30, size.y + 20), GUIContent.none);
        GUI.Label(new Rect(25, 20, size.x + 10, size.y), text, labelStyle);
    }

    // Builds one line per active injection (dense infeed, jam armed / jammed); null when nothing is injected.
    string LabelText()
    {
        string text = null;
        if (dense)
            text = "<color=#FFC107>Fault injection: dense infeed</color>  [D] off, [C] clear belt";
        if (pusher.JamArmed || pusher.IsJammed)
        {
            string jam = pusher.IsJammed
                ? "<color=#FFC107>Fault injection: PUSHER JAMMED</color>  [J] free the rod"
                : "<color=#FFC107>Fault injection: pusher jam armed</color> (next push sticks)  [J] cancel";
            text = text == null ? jam : text + "\n" + jam;
        }
        return text;
    }
}
