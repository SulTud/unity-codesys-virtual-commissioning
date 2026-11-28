using UnityEngine;

// Pneumatic cylinder physics: the rod moves toward the end the PLC valve output asks for,
// and two reed switches report the end positions back. Put it on Pusher_Rod.
// No logic: WHEN to push is decided by the PLC; this only models the hardware.
[RequireComponent(typeof(Rigidbody))]
public class PusherActuator : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] float stroke = 1.0f;                  // m, same as STROKE in the Blender model
    [SerializeField] float speed = 1.0f;                   // m/s, typical pneumatic speed
    [SerializeField] Vector3 strokeAxis = Vector3.up;      // in the parent's space: Blender +Y = push direction
    [SerializeField] float switchTolerance = 0.005f;       // m; reed switch triggers this close to the end
    [SerializeField] [Range(0.1f, 0.9f)] float jamFraction = 0.3f;  // part of the stroke where an armed jam stops the rod
    [SerializeField] float strainAmplitude = 0.005f;       // m; visual shudder of a jammed rod while the valve still pushes
    [SerializeField] float strainFrequency = 15f;          // Hz

    IMachineIO io;
    Rigidbody rb;
    Vector3 restLocal;  // retracted position, taken from the model
    float travel;       // 0 = retracted, stroke = extended
    bool lastExtended, lastRetracted, wasConnected;

    // Plant-model fault for the demo (FaultInjector, key J): something blocks the rod on its way out.
    // Armed = the next outward stroke will stick; Jammed = the rod is stuck now and moves in neither direction
    // (a closed valve and the spring cannot free a blocked rod). The PLC is not told: it must notice the missing
    // reed switch by itself (EXTEND_TIMEOUT, decision 46). Same pattern as the dense infeed (decision 38).
    public bool JamArmed { get; private set; }
    public bool IsJammed { get; private set; }

    // Arms the jam: the rod sticks the next time it passes jamFraction on its way out.
    // Armed instead of "jam now" because the rod moves for only ~1 s, too short to hit a key at the right moment.
    public void ArmJam() => JamArmed = true;

    // Removes the jam ("maintenance freed the rod"); the rod then follows the valve again.
    public void ClearJam()
    {
        JamArmed = false;
        IsJammed = false;
    }

    // Replay only (ReplayOperator, after the viewer jumped in time): the rod cannot "travel" through a jump,
    // so it is put where it must be at the new time. jamState: 0 none, 1 armed, 2 jammed (from the plant events).
    // Jammed = stuck at jamFraction (where the live jam struck); otherwise at the end the valve asks for.
    public void SnapForReplay(int jamState)
    {
        if (io == null) return;
        JamArmed = jamState == 1;
        IsJammed = jamState == 2;
        travel = IsJammed ? stroke * jamFraction : (io.PusherExtend ? stroke : 0f);
    }

    // Gets the signal source, remembers the rest position and makes the rod kinematic.
    // Kinematic + MovePosition: the plate pushes boxes, but boxes cannot push the rod back.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null || transform.parent == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or the rod has no parent. Component disabled.", this);
            enabled = false;
            return;
        }

        rb = GetComponent<Rigidbody>();
        rb.isKinematic = true;
        restLocal = transform.localPosition;
    }

    // Moves the rod at a constant speed toward the commanded end, then reports the reed switches.
    // A jammed rod keeps its position: both reed switches stay FALSE, exactly what the PLC would see on a real jam.
    void FixedUpdate()
    {
        float target = io.PusherExtend ? stroke : 0f;

        // An armed jam strikes only while the rod moves OUT and has passed jamFraction of the stroke.
        if (JamArmed && target > travel && travel >= stroke * jamFraction)
        {
            JamArmed = false;
            IsJammed = true;
        }

        if (!IsJammed)
            travel = Mathf.MoveTowards(travel, target, speed * Time.fixedDeltaTime);

        // Visual cue only (decision 63): a jammed rod shudders while the valve still pushes it against the block.
        // It stops as soon as the PLC closes the valve (pusherExtend FALSE after EXTEND_TIMEOUT), so the viewer
        // sees the PLC's reaction. Stylised: a real cylinder barely moves. Not added to `travel`, so the reed
        // switches below never see it.
        float shake = 0f;
        if (IsJammed && io.PusherExtend)
            shake = Mathf.Sin(Time.time * 2f * Mathf.PI * strainFrequency) * strainAmplitude;

        rb.MovePosition(transform.parent.TransformPoint(restLocal + strokeAxis.normalized * (travel + shake)));

        bool extended = travel >= stroke - switchTolerance;
        bool retracted = travel <= switchTolerance;

        // Write only on change, plus once when the PLC link comes up (as decision 19).
        bool connected = io.IsConnected;
        if (connected && (!wasConnected || extended != lastExtended))
        {
            io.SetPusherExtended(extended);
            lastExtended = extended;
        }
        if (connected && (!wasConnected || retracted != lastRetracted))
        {
            io.SetPusherRetracted(retracted);
            lastRetracted = retracted;
        }
        wasConnected = connected;
    }
}
