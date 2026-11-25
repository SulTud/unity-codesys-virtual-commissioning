using UnityEngine;
using UnityEngine.InputSystem;

// Operator panel: the ONE writer of the four operator signals (decision 53). Contains NO machine logic;
// it only models how the operator devices behave:
//   START / STOP / RESET : momentary buttons on the HMI screen, pressed while the mouse holds them (via HmiView)
//   E-stop               : hardwired mushroom button on the control box, key E, latching (press once = pushed in,
//                          press again = released; decision 18). Never a screen button (IEC 60204-1 / ISO 13850).
// Whether the machine starts, stops or resets is decided by the PLC alone.
public class OperatorPanel : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] HmiView hmi;   // the clickable HMI overlay (interactive = true)

    IMachineIO io;

    // Physical position of the mushroom button (pushed in or not). Not machine state:
    // whether the machine is in ESTOP is decided by the PLC.
    bool eStopPushedIn;

    // Current positions of the three HMI buttons, as last reported by the HMI.
    bool startPressed, stopPressed, resetPressed;

    // IsConnected in the previous frame, to catch the moment the connection comes up.
    bool wasConnected;

    // Read by EStopVisual to move the 3D mushroom. The button's own position, not the PLC's eStop input.
    public bool EStopPushedIn => eStopPushedIn;

    // Gets the signal source once. The Inspector cannot show interface fields, so we store a MonoBehaviour and cast it.
    // Fail fast: a wrong Inspector setup gives one clear error instead of an exception every frame.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null || hmi == null)
        {
            Debug.LogError($"{name}: Machine IO Source or HMI is not set (or not an IMachineIO). Component disabled.", this);
            enabled = false;
        }
    }

    // Starts listening to the HMI buttons. OnEnable/OnDisable pair, so the subscription never outlives the component.
    void OnEnable() => hmi.ButtonChanged += OnHmiButton;

    // Called by the HMI on every press and release of START / STOP / RESET: remember the position and write it.
    // The HMI reports each change once, so this writes only on changes, never every frame
    // (every Set... call is a network message to the PLC).
    void OnHmiButton(HmiButton button, bool pressed)
    {
        switch (button)
        {
            case HmiButton.Start: startPressed = pressed; io.SetStartButton(pressed); break;
            case HmiButton.Stop: stopPressed = pressed; io.SetStopButton(pressed); break;
            case HmiButton.Reset: resetPressed = pressed; io.SetResetButton(pressed); break;
        }
    }

    // Sends all positions when the connection comes up, and toggles the E-stop on key E.
    void Update()
    {
        // Edge false -> true: the connection just came up.
        bool connected = io.IsConnected;
        if (connected && !wasConnected) SendAllButtonPositions();
        wasConnected = connected;

        // Latching: only the key press flips the button; releasing the key does nothing.
        var kb = Keyboard.current;
        if (kb != null && kb.eKey.wasPressedThisFrame)
        {
            eStopPushedIn = !eStopPushedIn;
            io.SetEStop(eStopPushedIn);
        }
    }

    // A real button is wired to the PLC, so the PLC always sees its true position (decision 19).
    // We only send on changes, so without this the PLC could keep an old value
    // (e.g. eStop = TRUE left from CODESYS Write Values) while the button is released.
    // Called once when the connection comes up: a write before that is dropped with "Not connected".
    void SendAllButtonPositions()
    {
        io.SetStartButton(startPressed);
        io.SetStopButton(stopPressed);
        io.SetResetButton(resetPressed);
        io.SetEStop(eStopPushedIn);
    }

    // Unity calls this when the component is disabled or the object is destroyed (also right after Awake
    // disabled it because of a bad setup; then io or hmi is null and we skip).
    // If an HMI button is held at that moment, its release would never be written, and the PLC would keep
    // that button "pressed" forever. So the momentary buttons are released here.
    // E-stop is NOT touched: a latched E-stop stays pushed in until someone releases it on purpose.
    // Best effort: when Play stops, OpcUaMachineIO may already be closing, so this write can be lost.
    void OnDisable()
    {
        if (io == null || hmi == null) return;
        hmi.ButtonChanged -= OnHmiButton;

        startPressed = stopPressed = resetPressed = false;
        io.SetStartButton(false);
        io.SetStopButton(false);
        io.SetResetButton(false);
    }
}
