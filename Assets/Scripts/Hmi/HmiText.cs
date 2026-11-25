// Display texts for PLC numbers: state names, fault names and operator hints.
// Display only: every number comes from the PLC; this class only turns it into words.
// Shared by HmiView (screen texts) and HmiEventLog (log lines), so both always use the same words.
public static class HmiText
{
    // E_ConveyorState values in the PLC (INT base).
    public const int Stopped = 0, Starting = 1, Running = 2, EStop = 3, Fault = 4;

    // Name of an E_ConveyorState value. -1 (not connected) and unknown values give "UNKNOWN".
    public static string StateName(int state) => state switch
    {
        Stopped => "STOPPED",
        Starting => "STARTING",
        Running => "RUNNING",
        EStop => "ESTOP",
        Fault => "FAULT",
        _ => "UNKNOWN",
    };

    // Name of an E_FaultCode value (INT base). Same names as in the PLC and in tests/plc.py.
    public static string FaultName(int code) => code switch
    {
        1 => "SPACING",
        2 => "BOX_TOO_LONG",
        3 => "FIFO_OVERFLOW",
        4 => "EXTEND_TIMEOUT",
        5 => "RETRACT_TIMEOUT",
        6 => "BOX_MISSING",
        _ => $"code {code}",   // 0 or -1 should not appear in FAULT; show the raw number if it does
    };

    // What the operator should do for each fault: the cause in plain words, then the action.
    // The Reset conditions named here are enforced by the PLC (beam free, rod home); the text only explains them.
    public static string FaultHint(int code) => code switch
    {
        1 => "Boxes too close together. Remove the boxes from the belt, then press RESET.",
        2 => "Photo-eye blocked too long (jam or touching boxes). Clear the photo-eye, then press RESET.",
        3 => "Too many boxes between the sensors. Clear the belt, then press RESET.",
        4 => "Pusher did not reach its front position (jam). Free the pusher; RESET needs the rod back home.",
        5 => "Pusher did not return home (jam). Free the pusher; RESET needs the rod back home.",
        6 => "A box never reached the photo-eye. Check the belt between the sensors, then press RESET.",
        _ => "Unknown fault. Check the machine, then press RESET.",
    };

    // Hint while the PLC is in ESTOP. The HMI cannot see the mushroom button itself (it shows PLC data only),
    // so the text covers both cases: still pushed in, or already released and waiting for RESET.
    public const string EStopHint = "Release the E-stop button on the control box, then press RESET.";

    // Second line under every alarm: Reset never starts the machine (IEC 60204-1), a separate START is needed.
    public const string AfterResetHint = "After RESET the machine stays stopped: press START.";
}
