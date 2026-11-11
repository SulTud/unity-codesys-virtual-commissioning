using UnityEngine;

public interface IMachineIO
{
     // Read from PLC (PLC outputs, Unity only reads)
    bool MotorOn { get; }
    bool GreenLamp { get; }
    bool YellowLamp { get; }
    bool RedLamp { get; }
    int State { get; }

    // Sorting station outputs
    bool PusherExtend { get; }
    int CountPassed { get; }
    int CountPushed { get; }
    int FaultCode { get; }                  // E_FaultCode in the PLC: 0 = none, 1..3 = reason; -1 = unknown

    // True while signals can really reach the PLC. Lets the panel send its button positions on connect.
    bool IsConnected { get; }

    // Written to PLC (PLC inputs, Unity presses/releases)
    void SetStartButton(bool pressed);
    void SetStopButton(bool pressed);
    void SetEStop(bool pressed);
    void SetResetButton(bool pressed);

    // Sorting station sensors (written by the plant model)
    void SetPhotoEye(bool blocked);
    void SetColourCode(int code);           // 0 = no box, 1 = red, 2 = green (E_Colour in the PLC)
    void SetPusherExtended(bool reached);   // reed switch, front end position
    void SetPusherRetracted(bool reached);  // reed switch, rear end position
}
