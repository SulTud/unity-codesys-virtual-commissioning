using UnityEngine;

// Commissioning instrument for finding #8 (the pusher hits red boxes past their centre).
// It only MEASURES and logs; it never writes a signal (like a scope clamped onto the machine).
// Per push it logs: time from beam cut to the pusherExtend command, the box offset from the
// plate centre along the belt, the box speed, and the offset again once the box has stopped (slide).
// Disable or remove it after commissioning.
public class SortDiagnostics : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;  // OpcUaMachineIO
    [SerializeField] Transform beamStart;            // PhotoEye_Lens
    [SerializeField] Transform beamEnd;              // PhotoEye_Reflector
    [SerializeField] Renderer plate;                 // Pusher_Plate: its mesh bounds give the real plate centre
    [SerializeField] Transform belt;                 // Conveyor_Belt: its right axis is the belt axis (as in ConveyorBelt)
    [SerializeField] float stoppedSpeed = 0.01f;     // m/s; below this the tracked box counts as stopped
    [SerializeField] float trackTimeout = 3f;        // s; stop tracking a box after this

    IMachineIO io;
    Vector3 downstream;          // unit vector along the belt, in the direction the boxes travel
    bool lastBlocked, lastExtend;
    float beamCutTime = -1f;     // fixed time of the last beam cut; -1 = none seen yet
    Rigidbody trackedBox;        // box being followed until it stops (slide measurement)
    float trackStart;
    float offsetAtCommand;
    int pushNo;

    // Checks the Inspector setup (fail fast), finds the travel direction and logs the geometry once
    // (hypothesis 1: is the beam -> plate centre distance really the 40 cm the PLC assumes?).
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null || beamStart == null || beamEnd == null || plate == null || belt == null)
        {
            Debug.LogError($"{name}: a reference is not set. Component disabled.", this);
            enabled = false;
            return;
        }

        Vector3 axis = belt.right;
        Vector3 beamMid = (beamStart.position + beamEnd.position) * 0.5f;
        float beamToPlate = Vector3.Dot(plate.bounds.center - beamMid, axis);
        downstream = beamToPlate >= 0f ? axis : -axis;  // the plate is downstream of the eye

        float beamSkew = Vector3.Dot(beamEnd.position - beamStart.position, axis);                // beam not square to the belt?
        float pivotShift = Vector3.Dot(plate.bounds.center - plate.transform.position, downstream); // pivot vs real centre
        Debug.Log($"[Diag] Beam -> plate centre along the belt: {Mathf.Abs(beamToPlate) * 100f:F1} cm " +
                  $"(PLC positionDelay 800 ms x 0.5 m/s assumes 40.0 cm). Beam skew: {beamSkew * 100f:F1} cm. " +
                  $"Plate pivot vs mesh centre: {pivotShift * 100f:F1} cm.");
    }

    // Every physics step (the same clock the plant scripts use): watches the beam and the
    // pusherExtend command, and follows the pushed box until it stops.
    void FixedUpdate()
    {
        bool blocked = IsBlocked();
        if (blocked && !lastBlocked) beamCutTime = Time.time;  // rising edge = a box front reaches the beam
        lastBlocked = blocked;

        bool extend = io.PusherExtend;
        if (extend && !lastExtend) OnExtendCommand();          // rising edge = the PLC command reached Unity
        lastExtend = extend;

        if (trackedBox != null) TrackSlide();                   // Unity's null check is also true for a destroyed box
    }

    // Logs where the box is at the moment the plate starts to move (hypotheses 1 + 2 together).
    void OnExtendCommand()
    {
        pushNo++;
        float sinceCutMs = beamCutTime < 0f ? -1f : (Time.time - beamCutTime) * 1000f;

        Rigidbody box = NearestBox(out float offset);
        if (box == null)
        {
            Debug.Log($"[Diag] Push {pushNo}: command {sinceCutMs:F0} ms after beam cut, no box found.");
            return;
        }

        float speed = Vector3.Dot(box.linearVelocity, downstream);
        Debug.Log($"[Diag] Push {pushNo}: command {sinceCutMs:F0} ms after beam cut (box centre reaches the plate at 800 ms). " +
                  $"Box {offset * 100f:+0.0;-0.0} cm from plate centre (+ = past the centre), speed {speed:F2} m/s.");

        trackedBox = box;
        trackStart = Time.time;
        offsetAtCommand = offset;
    }

    // Logs the final offset once the tracked box has stopped moving along the belt (hypothesis 3: slide).
    void TrackSlide()
    {
        float speed = Mathf.Abs(Vector3.Dot(trackedBox.linearVelocity, downstream));
        bool timedOut = Time.time - trackStart > trackTimeout;
        if (speed > stoppedSpeed && !timedOut) return;

        float offset = AlongBelt(trackedBox);
        string reason = timedOut ? "timeout" : "stopped";
        Debug.Log($"[Diag] Push {pushNo}: box {reason} at {offset * 100f:+0.0;-0.0} cm from plate centre " +
                  $"(slide after the command: {(offset - offsetAtCommand) * 100f:+0.0;-0.0} cm).");
        trackedBox = null;
    }

    // The box closest to the plate along the belt. Boxes are found by their BoxColour component.
    Rigidbody NearestBox(out float offset)
    {
        Rigidbody best = null;
        offset = 0f;
        float bestAbs = float.MaxValue;
        foreach (BoxColour b in FindObjectsByType<BoxColour>(FindObjectsSortMode.None))
        {
            Rigidbody rb = b.GetComponent<Rigidbody>();
            if (rb == null) continue;
            float o = AlongBelt(rb);
            if (Mathf.Abs(o) < bestAbs) { bestAbs = Mathf.Abs(o); best = rb; offset = o; }
        }
        return best;
    }

    // Signed distance along the belt from the plate centre to the box centre (collider bounds, not pivot).
    float AlongBelt(Rigidbody box)
    {
        Collider c = box.GetComponent<Collider>();
        Vector3 centre = c != null ? c.bounds.center : box.position;
        return Vector3.Dot(centre - plate.bounds.center, downstream);
    }

    // Same beam as PhotoEye, measured independently so the instrument does not depend on the plant script.
    bool IsBlocked()
    {
        Vector3 toEnd = beamEnd.position - beamStart.position;
        return Physics.Raycast(beamStart.position, toEnd.normalized, toEnd.magnitude,
                               Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
    }
}
