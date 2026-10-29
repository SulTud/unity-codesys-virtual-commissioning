using UnityEngine;
using UnityEngine.InputSystem;

// Operator panel: turns keys into PLC button signals through IMachineIO.
// Contains NO machine logic. It only models how the physical buttons behave (decision 18):
//   S = Start, X = Stop, R = Reset : momentary, pressed only while the key is held
//   E = E-stop                     : latching, press once to push in, press again to release
public class OperatorPanel : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;

    IMachineIO io;

    // Physical position of the mushroom button (pushed in or not). Not machine state:
    // whether the machine is in ESTOP is decided by the PLC.
    bool eStopPushedIn;

    // IsConnected in the previous frame, to catch the moment the connection comes up.
    bool wasConnected;

    // Gets the signal source once. Same pattern as StackLight: the Inspector cannot show
    // interface fields, so we store a MonoBehaviour and cast it.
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

    // Writes a signal only when a key changes (pressed or released this frame), never every frame.
    // Every Set... call is a network message to the PLC; repeating the same value 60 times a second is useless traffic.
    void Update()
    {
        var kb = Keyboard.current;
        if (kb == null) return;

        // Edge false -> true: the connection just came up.
        bool connected = io.IsConnected;
        if (connected && !wasConnected) SendAllButtonPositions(kb);
        wasConnected = connected;

        if (kb.sKey.wasPressedThisFrame) io.SetStartButton(true);
        if (kb.sKey.wasReleasedThisFrame) io.SetStartButton(false);

        if (kb.xKey.wasPressedThisFrame) io.SetStopButton(true);
        if (kb.xKey.wasReleasedThisFrame) io.SetStopButton(false);

        if (kb.rKey.wasPressedThisFrame) io.SetResetButton(true);
        if (kb.rKey.wasReleasedThisFrame) io.SetResetButton(false);

        // Latching: only the press flips the button; releasing the key does nothing.
        if (kb.eKey.wasPressedThisFrame)
        {
            eStopPushedIn = !eStopPushedIn;
            io.SetEStop(eStopPushedIn);
        }
    }

    // A real button is wired to the PLC, so the PLC always sees its true position.
    // We only send on key changes, so without this the PLC could keep an old value
    // (e.g. eStop = TRUE left from CODESYS Write Values) while the panel shows "released".
    // Called once when the connection comes up: the panel tells the PLC where every button is.
    // It must wait for the connection: a write before that is dropped with "Not connected".
    void SendAllButtonPositions(Keyboard kb)
    {
        io.SetStartButton(kb.sKey.isPressed);
        io.SetStopButton(kb.xKey.isPressed);
        io.SetResetButton(kb.rKey.isPressed);
        io.SetEStop(eStopPushedIn);
    }

    // Unity calls this when the component is disabled or the object is destroyed
    // (also right after Awake disabled it because of a bad setup; then io is null and we skip).
    // If a key is held at that moment, its release is never seen, and the PLC would keep
    // that button "pressed" forever. So the momentary buttons are released here.
    // E-stop is NOT touched: a latched E-stop stays pushed in until someone releases it on purpose.
    // Best effort: when Play stops, OpcUaMachineIO may already be closing, so this write can be lost.
    void OnDisable()
    {
        if (io == null) return;

        io.SetStartButton(false);
        io.SetStopButton(false);
        io.SetResetButton(false);
    }
}
