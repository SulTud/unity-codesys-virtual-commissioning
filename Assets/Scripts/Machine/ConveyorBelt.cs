using UnityEngine;

// Moves objects lying on the belt while the PLC says Running.
[RequireComponent(typeof(Rigidbody))]
public class ConveyorBelt : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] float speed = 0.5f;// m/s

    IMachineIO io;
    Rigidbody rb;

    void Awake()
    {
        io = machineIOSource as IMachineIO;
        rb = GetComponent<Rigidbody>();
        rb.isKinematic = true;
    }

    void FixedUpdate()
    {
        if (!io.Running) return;

        Vector3 step = transform.right * speed * Time.fixedDeltaTime;
        rb.position -= step;
        rb.MovePosition(rb.position + step);
    }
}
