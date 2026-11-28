using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

// The three operator buttons of the HMI. E-stop is NOT here: it is a hardwired button, never a screen button
// (IEC 60204-1 / ISO 13850, decision 52).
public enum HmiButton { Start, Stop, Reset }

// One HMI view: fills a UI Toolkit document (Hmi.uxml) with the PLC values read through IMachineIO.
// The same component is used twice (decision 50):
//   interactive = true  : the "HMI view" overlay on the right of the Game view; START / STOP / RESET can be clicked
//   interactive = false : the mirror on the 3D control box screen (rendered into a RenderTexture); nothing reacts
// Display only, no machine logic: it never decides whether a button is "allowed" (the PLC decides), and it never
// writes a PLC signal. A click is only reported through ButtonChanged; OperatorPanel is the one writer (decision 53).
[RequireComponent(typeof(UIDocument))]
public class HmiView : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;
    [SerializeField] HmiEventLog eventLog;
    [SerializeField] bool interactive = true;

    // Raised when an HMI button is pressed (true) or released (false) with the mouse.
    public event Action<HmiButton, bool> ButtonChanged;

    IMachineIO io;
    VisualElement root, alarm;
    Label linkValue, stateValue, alarmTitle, alarmHint, alarmHint2;
    Label motorValue, pusherValue, passedValue, pushedValue;
    readonly List<VisualElement> buttons = new();                          // buttons connected to the mouse (live overlay only)
    readonly Dictionary<HmiButton, VisualElement> buttonElements = new();  // all three, in every view (for the replay look)
    readonly List<Label> logRows = new();
    bool replayLocked;   // replay: the overlay keeps its layout but its buttons do not react (ReplayOperator)
    int shownLogVersion = -1;   // eventLog.Version currently on screen; -1 = draw on the next frame

    // Gets the signal source and the event log once.
    // Fail fast: a wrong Inspector setup gives one clear error instead of an exception every frame.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null || eventLog == null)
        {
            Debug.LogError($"{name}: Machine IO Source or Event Log is not set. Component disabled.", this);
            enabled = false;
        }
    }

    // Finds the named elements of the layout and connects the buttons.
    // OnEnable, not Awake: UIDocument builds its element tree when it is enabled, and the tree is
    // rebuilt if the object is switched off and on again, so the lookups must be repeated then.
    void OnEnable()
    {
        root = GetComponent<UIDocument>().rootVisualElement;
        root.EnableInClassList("hmi--overlay", interactive);   // layout mode, used by Hmi.uss
        root.EnableInClassList("hmi--screen", !interactive);
        root.EnableInClassList("hmi--replay", replayLocked);   // replay: the overlay moves up above the timeline bar

        alarm = Find<VisualElement>("alarm");
        linkValue = Find<Label>("link-value");
        stateValue = Find<Label>("state-value");
        alarmTitle = Find<Label>("alarm-title");
        alarmHint = Find<Label>("alarm-hint");
        alarmHint2 = Find<Label>("alarm-hint-2");
        motorValue = Find<Label>("motor-value");
        pusherValue = Find<Label>("pusher-value");
        passedValue = Find<Label>("passed-value");
        pushedValue = Find<Label>("pushed-value");
        VisualElement logList = Find<VisualElement>("log-list");
        if (!enabled) return;   // Find disabled the component: the layout does not match this script

        // The log rows are created here, so the number of rows follows the event log's size.
        logList.Clear();
        logRows.Clear();
        for (int i = 0; i < eventLog.MaxEntries; i++)
        {
            var row = new Label { pickingMode = PickingMode.Ignore };
            row.AddToClassList("log-row");
            logList.Add(row);
            logRows.Add(row);
        }
        shownLogVersion = -1;

        buttonElements.Clear();
        buttonElements[HmiButton.Start] = root.Q("start-button");
        buttonElements[HmiButton.Stop] = root.Q("stop-button");
        buttonElements[HmiButton.Reset] = root.Q("reset-button");

        buttons.Clear();
        if (interactive && !replayLocked)
        {
            SetupButton("start-button", HmiButton.Start);
            SetupButton("stop-button", HmiButton.Stop);
            SetupButton("reset-button", HmiButton.Reset);
        }
        else
        {
            // Mirror: no element may catch the mouse (its panel draws into a texture, screen clicks mean nothing there).
            root.Query<VisualElement>().ForEach(e => e.pickingMode = PickingMode.Ignore);
        }
    }

    // Replay (decision 66): called by ReplayOperator before this view starts. The overlay keeps its place and
    // look, but its buttons are not connected to the mouse: the viewer watches a recording and presses nothing.
    public void LockForReplay() => replayLocked = true;

    // Replay: shows a recorded button position (lit while the recorded operator held it). Look only:
    // no ButtonChanged event and no log line (the log lines come from the recording, ReplayOperator).
    public void ShowRecordedPress(HmiButton button, bool pressed)
    {
        if (buttonElements.TryGetValue(button, out VisualElement b) && b != null && b.ClassListContains("pressed") != pressed)
            b.EnableInClassList("pressed", pressed);
    }

    // Releases any button still held and disconnects the callbacks.
    // Without the release, switching the view off while the mouse holds START would leave START "pressed"
    // for OperatorPanel (it only writes on changes).
    void OnDisable()
    {
        foreach (VisualElement b in buttons)
        {
            SetPressed(b, false);
            b.UnregisterCallback<PointerDownEvent>(OnPointerDown);
            b.UnregisterCallback<PointerUpEvent>(OnPointerUp);
            b.UnregisterCallback<PointerCaptureOutEvent>(OnPointerCaptureOut);
        }
        buttons.Clear();
    }

    // Copies the PLC values into the layout every frame. Texts are only replaced when they changed.
    void Update()
    {
        bool connected = io.IsConnected;
        root.EnableInClassList("offline", !connected);   // Hmi.uss greys everything and shows the banner
        SetText(linkValue, connected ? "PLC LINK OK" : "NO PLC LINK");

        int state = connected ? io.State : -1;
        SetText(stateValue, HmiText.StateName(state));

        // Alarm box: shown only in FAULT or ESTOP. Colour only for abnormal states (ISA-101).
        bool fault = state == HmiText.Fault;
        bool eStop = state == HmiText.EStop;
        alarm.EnableInClassList("hidden", !fault && !eStop);
        alarm.EnableInClassList("alarm--fault", fault);
        alarm.EnableInClassList("alarm--estop", eStop);
        stateValue.EnableInClassList("state--fault", fault);
        stateValue.EnableInClassList("state--estop", eStop);
        if (fault)
        {
            int code = io.FaultCode;
            // For a moment the state can arrive before the code (two separate OPC UA values): no "code 0" flash.
            SetText(alarmTitle, code > 0 ? $"FAULT: {HmiText.FaultName(code)}" : "FAULT");
            SetText(alarmHint, code > 0 ? HmiText.FaultHint(code) : "");
        }
        else if (eStop)
        {
            SetText(alarmTitle, "EMERGENCY STOP");
            SetText(alarmHint, HmiText.EStopHint);
        }
        SetText(alarmHint2, HmiText.AfterResetHint);

        // Plant status and counters. "-" while not connected: an old value must not look valid.
        SetText(motorValue, connected ? (io.MotorOn ? "ON" : "OFF") : "-");
        SetText(pusherValue, connected ? (io.PusherExtend ? "EXTEND" : "RETRACT") : "-");
        SetText(passedValue, connected ? io.CountPassed.ToString() : "-");
        SetText(pushedValue, connected ? io.CountPushed.ToString() : "-");

        // Event log: redrawn only when a line was added.
        if (eventLog.Version != shownLogVersion)
        {
            shownLogVersion = eventLog.Version;
            for (int i = 0; i < logRows.Count; i++)
                SetText(logRows[i], i < eventLog.Entries.Count ? eventLog.Entries[i] : "");
        }
    }

    // Connects one layout element as a momentary button: pressed while the left mouse button holds it.
    void SetupButton(string elementName, HmiButton button)
    {
        VisualElement b = root.Q(elementName);
        if (b == null) { FailLayout(elementName); return; }
        b.userData = button;   // which signal this element stands for, read back in the callbacks
        b.RegisterCallback<PointerDownEvent>(OnPointerDown);
        b.RegisterCallback<PointerUpEvent>(OnPointerUp);
        b.RegisterCallback<PointerCaptureOutEvent>(OnPointerCaptureOut);
        buttons.Add(b);
    }

    // Mouse down on a button: press it and capture the pointer, so the release is seen even
    // if the mouse is moved off the button before it is let go.
    void OnPointerDown(PointerDownEvent evt)
    {
        if (evt.button != 0) return;   // left button only
        var b = (VisualElement)evt.currentTarget;
        b.CapturePointer(evt.pointerId);
        SetPressed(b, true);
    }

    // Mouse up (delivered to the capturing button wherever the mouse is): release the button.
    void OnPointerUp(PointerUpEvent evt)
    {
        var b = (VisualElement)evt.currentTarget;
        if (evt.button != 0 || !b.HasPointerCapture(evt.pointerId)) return;
        b.ReleasePointer(evt.pointerId);
        SetPressed(b, false);
    }

    // Capture lost without a mouse up (e.g. the window lost focus): treat it as a release,
    // otherwise the PLC would keep seeing the button pressed. Does nothing if already released.
    void OnPointerCaptureOut(PointerCaptureOutEvent evt) => SetPressed((VisualElement)evt.currentTarget, false);

    // Changes the look of the button and reports the change once. Repeated calls with the same value do nothing,
    // so OperatorPanel gets exactly one "pressed" and one "released" per click.
    void SetPressed(VisualElement b, bool pressed)
    {
        if (b.ClassListContains("pressed") == pressed) return;
        b.EnableInClassList("pressed", pressed);
        var button = (HmiButton)b.userData;
        if (pressed) eventLog.AddOperatorAction($"{button.ToString().ToUpperInvariant()} pressed");   // only the press, not the release
        ButtonChanged?.Invoke(button, pressed);
    }

    // Finds a named element in the layout. A missing name means Hmi.uxml and this script disagree:
    // one clear error and the component switches off.
    T Find<T>(string elementName) where T : VisualElement
    {
        T e = root.Q<T>(elementName);
        if (e == null) FailLayout(elementName);
        return e;
    }

    void FailLayout(string elementName)
    {
        Debug.LogError($"{name}: element '{elementName}' not found in the HMI layout (Hmi.uxml). Component disabled.", this);
        enabled = false;
    }

    // Sets a text only when it changed (a new text makes UI Toolkit lay out the element again).
    static void SetText(Label label, string text)
    {
        if (label.text != text) label.text = text;
    }
}
