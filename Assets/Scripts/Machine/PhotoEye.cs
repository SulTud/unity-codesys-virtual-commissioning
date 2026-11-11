using UnityEngine;

// Retro-reflective photo-eye: TRUE while anything blocks the beam between lens and reflector.
// Put it on PhotoEye_Lens. Measurement only, no logic.
public class PhotoEye : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] Transform reflector; // PhotoEye_Reflector: the beam is aimed at it

    IMachineIO io;
    bool lastBlocked;
    bool wasConnected;

    // Gets the signal source and checks the reflector. Fail fast on a wrong Inspector setup.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null || reflector == null)
        {
            Debug.LogError($"{name}: Machine IO Source or Reflector is not set. Component disabled.", this);
            enabled = false;
        }
    }

    // Measures every physics step; writes only on change, plus once when the PLC link comes up (as decision 19).
    void FixedUpdate()
    {
        bool blocked = IsBlocked();

        bool connected = io.IsConnected;
        if (connected && (!wasConnected || blocked != lastBlocked))
        {
            io.SetPhotoEye(blocked);
            lastBlocked = blocked;
        }
        wasConnected = connected;
    }

    // A real beam is cut by any solid object, not only by boxes, so any collider counts.
    // Triggers are ignored: they are invisible helper volumes (BinSink), not physical objects.
    bool IsBlocked()
    {
        Vector3 toReflector = reflector.position - transform.position;
        return Physics.Raycast(transform.position, toReflector.normalized, toReflector.magnitude,
                               Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
    }

    // Beam in the Scene view: red = blocked, green = clear (colour only correct in Play mode).
    void OnDrawGizmos()
    {
        if (reflector == null) return;
        Gizmos.color = lastBlocked ? Color.red : Color.green;
        Gizmos.DrawLine(transform.position, reflector.position);
    }
}
