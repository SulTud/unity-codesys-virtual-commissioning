using UnityEngine;
using UnityEngine.InputSystem;

// Operator panel: turns keys into PLC button signals through IMachineIO.
// Contains NO machine logic. It only models how the physical buttons behave (decision 18):
//   S = Start, X = Stop, R = Reset : momentary, pressed only while the key is held
//   E = E-stop                     : latching, press once to push in, press again to release
// It also draws a small HUD (OnGUI) with the connection, the PLC state and the button signals.
public class OperatorPanel : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;

    IMachineIO io;

    // Physical position of the mushroom button (pushed in or not). Not machine state:
    // whether the machine is in ESTOP is decided by the PLC.
    bool eStopPushedIn;

    // IsConnected in the previous frame, to catch the moment the connection comes up.
    bool wasConnected;

    [Header("On-screen panel (HUD)")]
    [SerializeField] bool showHud = true;
    [SerializeField] string connectionLabel = "CODESYS soft-PLC over OPC UA (Basic256Sha256, Sign & Encrypt)";
    [SerializeField] int hudFontSize = 22;

    GUIStyle hudStyle;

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

    // Draws the HUD in the Game view: connection, PLC state and the four button signals,
    // so a viewer of the video sees which button was pressed and what the PLC did.
    // Display only. Unity may call OnGUI several times per frame, so it must not change any state.
    // Not called while the component is disabled, so io is never null here.
    void OnGUI()
    {
        if (!showHud) return;
        var kb = Keyboard.current;
        if (kb == null) return;

        // GUI.skin is only available inside OnGUI, so the style is created here, once.
        if (hudStyle == null)
            hudStyle = new GUIStyle(GUI.skin.label) { fontSize = hudFontSize, richText = true };

        string link = io.IsConnected ? Colored("CONNECTED", "#4CAF50") : Colored("NOT CONNECTED", "#F44336");
        string text =
            $"PLC link: {link}\n" +
            $"<size={hudFontSize - 6}>{connectionLabel}</size>\n" +
            $"PLC state: <b>{StateName(io.State)}</b>{FaultSuffix(io.State, io.FaultCode)}\n" +
            $"Sorted: {io.CountPassed} to good bin · {io.CountPushed} rejected\n" +   // PLC counters, Unity counts nothing
            "\n" +
            $"[S] startButton = {Signal(kb.sKey.isPressed)}\n" +
            $"[X] stopButton = {Signal(kb.xKey.isPressed)}\n" +
            $"[E] eStop = {Signal(eStopPushedIn)}{(eStopPushedIn ? "  (latched)" : "")}\n" +
            $"[R] resetButton = {Signal(kb.rKey.isPressed)}";

        Vector2 size = hudStyle.CalcSize(new GUIContent(text));
        GUI.Box(new Rect(10, 10, size.x + 30, size.y + 20), GUIContent.none);
        GUI.Label(new Rect(25, 20, size.x + 10, size.y), text, hudStyle);
    }

    // Names of E_ConveyorState in the PLC (INT base). Display only: the number itself comes from the PLC.
    static string StateName(int state) => state switch
    {
        0 => "STOPPED",
        1 => "STARTING",
        2 => "RUNNING",
        3 => "ESTOP",
        4 => "FAULT",
        _ => "UNKNOWN", // -1: no connection
    };

    // Shows the fault reason next to FAULT, so the viewer sees WHY the machine stopped.
    // Only in FAULT: after an E-stop the PLC may still hold the code until Reset, which would confuse.
    static string FaultSuffix(int state, int faultCode) =>
        state == 4 ? Colored($"  ({FaultName(faultCode)})", "#FFC107") : "";

    // Names of E_FaultCode in the PLC (INT base). Display only.
    static string FaultName(int code) => code switch
    {
        1 => "SPACING",
        2 => "BOX_TOO_LONG",
        3 => "FIFO_OVERFLOW",
        4 => "EXTEND_TIMEOUT",   // pusher did not reach the front reed switch in time (jam)
        5 => "RETRACT_TIMEOUT",  // pusher did not return to the rear reed switch in time (jam)
        6 => "BOX_MISSING",      // a box seen by the colour sensor never reached the photo-eye (removed between the sensors)
        _ => $"code {code}",   // 0 or -1 should not appear in FAULT; show the raw number if it does
    };

    // TRUE is highlighted so a press is easy to see in the video.
    static string Signal(bool value) => value ? Colored("TRUE", "#FFC107") : "FALSE";

    static string Colored(string text, string hex) => $"<color={hex}>{text}</color>";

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
