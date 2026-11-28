using UnityEngine;

// Upstream feeder: drops red or green boxes onto the belt at a fixed spacing.
// Part of the plant model, not the machine: the PLC does not control it.
// Modelled as an infeed coupled to the main belt motor: it only advances while motorOn is TRUE,
// so box spacing stays constant when the PLC holds the belt (finding #7). A real line would
// let the PLC run the infeed with its own output; that is a later option.
public class BoxSpawner : MonoBehaviour
{
    [SerializeField] MonoBehaviour machineIOSource;  // read-only use: MotorOn (same as ConveyorBelt)
    [SerializeField] bool spawning = true;
    [SerializeField] float interval = 3f;           // s of BELT RUNNING time; at 0.5 m/s gives 1.5 m spacing
    [SerializeField] [Range(0f, 1f)] float redChance = 0.5f;
    [SerializeField] float boxSize = 0.3f;
    [SerializeField] Material boxMaterial;          // M_Box (URP Lit): a real asset, so a build contains its shader (same as ReplayBoxPlayer)
    // No lifetime: a timed Destroy also removed boxes still on the belt and desynced the PLC FIFO.
    // Boxes are removed by BinSink when they reach a bin.

    IMachineIO io;
    float timer;
    int spawned;

    // Lets a test harness (FaultInjector) change the spacing during Play.
    // The running countdown is shortened too, so a shorter interval acts at once, not after the old one.
    public float Interval
    {
        get => interval;
        set
        {
            interval = Mathf.Max(0.1f, value);  // guard: 0 would spawn on every frame
            timer = Mathf.Min(timer, interval);
        }
    }

    // Gets the signal source. Fail fast: without it the spawner cannot know when the belt moves.
    void Awake()
    {
        io = machineIOSource as IMachineIO;
        if (io == null)
        {
            Debug.LogError($"{name}: Machine IO Source is empty or is not an IMachineIO. Component disabled.", this);
            enabled = false;
        }
    }

    // Counts down only while the belt runs and spawns when the interval has passed.
    // Counting real time instead let boxes pile up behind every push (~2 s belt hold each).
    void Update()
    {
        if (!spawning) return;
        if (!io.MotorOn) return;   // infeed stands still with the main belt (also on comms loss: MotorOn = false)

        timer -= Time.deltaTime;
        if (timer > 0f) return;
        timer = interval;
        TrySpawn();
    }

    // Spawns only if the spot is free: when the belt is stopped, boxes would overlap and fly apart.
    void TrySpawn()
    {
        Vector3 halfExtents = Vector3.one * (boxSize / 2f);
        if (Physics.CheckBox(transform.position, halfExtents, Quaternion.identity,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return;

        bool red = Random.value < redChance;
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube); // comes with a BoxCollider
        box.name = $"Box_{(red ? "Red" : "Green")}_{++spawned:000}";
        box.transform.SetPositionAndRotation(transform.position, Quaternion.identity);
        box.transform.localScale = Vector3.one * boxSize;
        Renderer rend = box.GetComponent<Renderer>();
        if (boxMaterial != null) rend.sharedMaterial = boxMaterial;   // empty: Unity's default material (fine in the Editor only)
        rend.material.color = red ? Color.red : Color.green;          // .material = this box's own copy
        box.AddComponent<Rigidbody>();
        box.AddComponent<BoxColour>().Code = red ? BoxColour.Red : BoxColour.Green;
    }

    // Shows the spawn spot in the Scene view.
    void OnDrawGizmos()
    {
        Gizmos.color = Color.cyan;
        Gizmos.DrawWireCube(transform.position, Vector3.one * boxSize);
    }
}
