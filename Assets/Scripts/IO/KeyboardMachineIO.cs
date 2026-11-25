using UnityEngine;
using UnityEngine.InputSystem;

// Manual test source: sets PLC outputs by keyboard.
// Contains NO machine logic. It only forces values, like Write Values in CODESYS.
public class KeyboardMachineIO : MonoBehaviour, IMachineIO
{
    public bool MotorOn { get; private set; }
    public bool GreenLamp { get; private set; }
    public bool YellowLamp { get; private set; }
    public bool RedLamp { get; private set; }
    public int State => 0; // not used in keyboard mode
    public bool PusherExtend { get; private set; }
    public int CountPassed => 0; // counting is PLC logic
    public int CountPushed => 0;
    public int FaultCode => 0; // fault detection is PLC logic
    public bool IsConnected => true; // nothing to connect to: always "ready"

    void Update()
    {
        var kb = Keyboard.current;
        if (kb == null) return;

        if (kb.mKey.wasPressedThisFrame) MotorOn = !MotorOn; // M = motor on/off (was moved off R when R was Reset; since decision 53 Reset is an HMI button)
        if (kb.digit1Key.wasPressedThisFrame) RedLamp = !RedLamp;
        if (kb.digit2Key.wasPressedThisFrame) YellowLamp = !YellowLamp;
        if (kb.digit3Key.wasPressedThisFrame) GreenLamp = !GreenLamp;
        if (kb.pKey.wasPressedThisFrame) PusherExtend = !PusherExtend;
    }

    // Buttons do nothing here: "start makes it run" is logic, and logic lives in the PLC.
    public void SetStartButton(bool pressed) => Debug.Log($"StartButton = {pressed}");
    public void SetStopButton(bool pressed) => Debug.Log($"StopButton = {pressed}");
    public void SetResetButton(bool pressed) => Debug.Log($"ResetButton = {pressed}");
    public void SetEStop(bool pressed) => Debug.Log($"EStop = {pressed}");

    // Sensors are only logged: deciding what a box colour means is PLC logic.
    public void SetPhotoEye(bool blocked) => Debug.Log($"PhotoEye = {blocked}");
    public void SetColourCode(int code) => Debug.Log($"ColourCode = {code}");
    public void SetPusherExtended(bool reached) => Debug.Log($"PusherExtended = {reached}");
    public void SetPusherRetracted(bool reached) => Debug.Log($"PusherRetracted = {reached}");
}
