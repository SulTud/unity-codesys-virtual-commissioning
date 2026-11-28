using UnityEngine;

// Switches the ONE scene between the live machine and the replay (decision 66). Runs before every other
// script (DefaultExecutionOrder), so the choice is made before anything connects to the PLC or reads its source.
//   Live   : the replay object stays off; the Recorder forwards to the live source (OpcUaMachineIO) as before.
//   Replay : the live-only parts are switched off (OPC UA, infeed, fault keys, operator input, sensors),
//            the Recorder forwards to ReplayMachineIO with recording off, and the replay object is switched on.
// The 11 scene scripts keep pointing at the Recorder in both modes: one Inspector field per mode, not eleven.
// A Web build always runs the replay: there is no live PLC on the web (IEC 62443, decision 58).
[DefaultExecutionOrder(-1000)]
public class ReplayMode : MonoBehaviour
{
    [SerializeField] bool replay;                       // Editor: tick to watch a recording instead of the PLC
    [SerializeField] RecordingMachineIO recorder;       // the source all scene scripts point at
    [SerializeField] ReplayMachineIO replaySource;      // on the replay object
    [SerializeField] GameObject replayRoot;             // the replay object (controller, IO, box player, operator)
    [SerializeField] GameObject[] liveOnlyObjects;      // whole objects: MachineIO (OPC UA), BoxSpawner, FaultInjector
    [SerializeField] Behaviour[] liveOnlyComponents;    // single components on shared objects: OperatorPanel, PhotoEye, ColourSensor

    public bool IsReplay => replay;

    // Decides the mode and switches the objects. Inactive objects never run Awake, so the OPC UA client
    // never starts in replay mode.
    void Awake()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        replay = true;
#endif
        if (recorder == null || replaySource == null || replayRoot == null)
        {
            Debug.LogError($"{name}: Recorder, Replay Source or Replay Root is not set. Staying in live mode.", this);
            replay = false;
        }

        if (!replay)
        {
            if (replayRoot != null) replayRoot.SetActive(false);
            return;
        }

        foreach (GameObject go in liveOnlyObjects)
            if (go != null) go.SetActive(false);        // null: e.g. a component missing in a Web build
        foreach (Behaviour b in liveOnlyComponents)
            if (b != null) b.enabled = false;

        recorder.ConfigureForReplay(replaySource);      // before the recorder's own Awake (this runs first)
        replayRoot.SetActive(true);                     // replay components start now, still before the HMI
        Debug.Log("[Replay] Replay mode: the scene shows a recording, no PLC connection.");
    }
}
