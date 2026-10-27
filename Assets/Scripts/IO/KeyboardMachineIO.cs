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

    void Update()
    {
        var kb = Keyboard.current;
        if (kb == null) return;

        if (kb.rKey.wasPressedThisFrame) MotorOn = !MotorOn;
        if (kb.digit1Key.wasPressedThisFrame) RedLamp = !RedLamp;
        if (kb.digit2Key.wasPressedThisFrame) YellowLamp = !YellowLamp;
        if (kb.digit3Key.wasPressedThisFrame) GreenLamp = !GreenLamp;
    }

    // Buttons do nothing here: "start makes it run" is logic, and logic lives in the PLC.
    public void SetStartButton(bool pressed) => Debug.Log($"StartButton = {pressed}");
    public void SetStopButton(bool pressed) => Debug.Log($"StopButton = {pressed}");
    public void SetResetButton(bool pressed) => Debug.Log($"ResetButton = {pressed}");
    public void SetEStop(bool pressed) => Debug.Log($"EStop = {pressed}");
}
