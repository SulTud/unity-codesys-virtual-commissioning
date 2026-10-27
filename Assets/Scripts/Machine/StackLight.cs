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

    void Awake()
    {
        io = machineIOSource as IMachineIO;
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