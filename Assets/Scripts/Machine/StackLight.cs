using UnityEngine;

// Shows the PLC lamp outputs on the stack light. Display only, no logic.
public class StackLight : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] Renderer redLamp;
    [SerializeField] Renderer yellowLamp;
    [SerializeField] Renderer greenLamp;
    [SerializeField] float intensity = 3f;

    IMachineIO io;

    // Gets the signal source once.
    // Fail fast: a wrong Inspector setup gives one clear error instead of an exception every frame.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
        }
    }

    void Update()
    {
        SetLamp(redLamp, io.RedLamp);
        SetLamp(yellowLamp, io.YellowLamp);
        SetLamp(greenLamp, io.GreenLamp);
    }

    void SetLamp(Renderer lamp, bool on)
    {
        lamp.material.EnableKeyword("_EMISSION");
        Color glow = on ? lamp.material.color * intensity : Color.black;
        lamp.material.SetColor("_EmissionColor", glow);
    }
}