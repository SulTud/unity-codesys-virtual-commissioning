using UnityEngine;

// Moves the 3D E-stop mushroom into the control box while it is pushed in (latched), and back out when released.
// Plant model only: it shows the button's physical position, taken from OperatorPanel (the device that owns it).
// It does not read the PLC: the PLC's ESTOP state is shown by the stack light and the HMI.
public class EStopVisual : MonoBehaviour
{
    [SerializeField] OperatorPanel panel;
    [SerializeField] Transform mushroom;                       // ControlBox_EStop
    // The mushroom's OWN axis that points INTO the box (select it, gizmo set to Local: the arrow pointing
    // out of the box face, with the sign flipped). Its own axis, so the value does not depend on how the
    // station is turned in the scene.
    [SerializeField] Vector3 pushAxisLocal = Vector3.back;
    [SerializeField] float travel = 0.01f;                     // m the mushroom moves in

    Vector3 releasedLocalPos;   // where the mushroom sits when released (its position in the model)
    Vector3 pushedOffsetLocal;  // the travel expressed in the parent's space (so localPosition can be used)
    ReplayMachineIO replaySource;   // replay: the recorded button position replaces OperatorPanel (which is off)

    // Replay (decision 66): follow the recorded E-stop button instead of the operator panel.
    public void UseReplaySource(ReplayMachineIO source) => replaySource = source;

    // Remembers the released position and converts the travel into the parent's space once.
    // Fail fast on a wrong Inspector setup.
    void Awake()
    {
        if (panel == null || mushroom == null)
        {
            Debug.LogError($"{name}: Panel or Mushroom is not set. Component disabled.", this);
            enabled = false;
            return;
        }
        releasedLocalPos = mushroom.localPosition;
        Vector3 worldOffset = mushroom.TransformDirection(pushAxisLocal.normalized) * travel;   // metres in the world
        pushedOffsetLocal = mushroom.parent != null
            ? mushroom.parent.InverseTransformVector(worldOffset)   // handles a scaled parent (FBX import scale)
            : worldOffset;
    }

    // Places the mushroom every frame from the button's position (two fixed positions, no animation).
    void Update()
    {
        bool pushedIn = replaySource != null ? replaySource.EStopPushedIn : panel.EStopPushedIn;
        mushroom.localPosition = releasedLocalPos + (pushedIn ? pushedOffsetLocal : Vector3.zero);
    }
}
