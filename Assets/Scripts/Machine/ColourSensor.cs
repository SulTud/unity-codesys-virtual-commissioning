using UnityEngine;

// Colour sensor looking down at the belt: sends the colour code of the box below it, 0 if none.
// Put it on ColourSensor_Lens. Measurement only, no logic.
public class ColourSensor : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] float range = 0.3f; // m; lens is 4 cm above the box top

    IMachineIO io;
    int lastCode;
    bool wasConnected;

    // Gets the signal source once. Fail fast on a wrong Inspector setup.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
        }
    }

    // Measures every physics step; writes only on change, plus once when the PLC link comes up (as decision 19).
    void FixedUpdate()
    {
        int code = 0;
        if (Physics.Raycast(transform.position, Vector3.down, out RaycastHit hit, range,
                            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) &&
            hit.collider.TryGetComponent(out BoxColour box))
        {
            code = box.Code;
        }

        bool connected = io.IsConnected;
        if (connected && (!wasConnected || code != lastCode))
        {
            io.SetColourCode(code);
            lastCode = code;
        }
        wasConnected = connected;
    }

    // Shows the measuring ray in the Scene view.
    void OnDrawGizmos()
    {
        Gizmos.color = Color.magenta;
        Gizmos.DrawLine(transform.position, transform.position + Vector3.down * range);
    }
}
