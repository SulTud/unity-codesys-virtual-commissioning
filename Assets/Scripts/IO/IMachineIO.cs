using UnityEngine;

public interface IMachineIO
{
     // Read from PLC (PLC outputs, Unity only reads)
    bool MotorOn { get; }
    bool GreenLamp { get; }
    bool YellowLamp { get; }
    bool RedLamp { get; }
    int State { get; }

    // True while signals can really reach the PLC. Lets the panel send its button positions on connect.
    bool IsConnected { get; }

    // Written to PLC (PLC inputs, Unity presses/releases)
    void SetStartButton(bool pressed);
    void SetStopButton(bool pressed);
    void SetEStop(bool pressed);
    void SetResetButton(bool pressed);
}
