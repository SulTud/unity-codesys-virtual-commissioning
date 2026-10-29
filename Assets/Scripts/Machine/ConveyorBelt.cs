using UnityEngine;

// Moves objects lying on the belt while the PLC says Running.
[RequireComponent(typeof(Rigidbody))]
public class ConveyorBelt : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] float speed = 0.5f;// m/s

    IMachineIO io;
    Rigidbody rb;

    // Gets the signal source and makes the belt kinematic (it is moved by code, not by physics).
    // Fail fast: a wrong Inspector setup gives one clear error instead of an exception every frame.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
            return;
        }

        rb = GetComponent<Rigidbody>();
        rb.isKinematic = true;
    }

    void FixedUpdate()
    {
        if (!io.MotorOn) return;

        Vector3 step = transform.right * speed * Time.fixedDeltaTime;
        rb.position -= step;
        rb.MovePosition(rb.position + step);
    }
}
