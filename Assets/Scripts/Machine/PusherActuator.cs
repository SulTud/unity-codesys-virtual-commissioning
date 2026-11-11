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

    IMachineIO io;
    Rigidbody rb;
    Vector3 restLocal;  // retracted position, taken from the model
    float travel;       // 0 = retracted, stroke = extended
    bool lastExtended, lastRetracted, wasConnected;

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
    void FixedUpdate()
    {
        float target = io.PusherExtend ? stroke : 0f;
        travel = Mathf.MoveTowards(travel, target, speed * Time.fixedDeltaTime);
        rb.MovePosition(transform.parent.TransformPoint(restLocal + strokeAxis.normalized * travel));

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
