using UnityEngine;

// Upstream feeder: drops red or green boxes onto the belt at a fixed interval.
// Part of the plant model, not the machine: the PLC does not control it.
public class BoxSpawner : MonoBehaviour
{
    [SerializeField] bool spawning = true;
    [SerializeField] float interval = 3f;           // s; at 0.5 m/s gives 1.5 m spacing
    [SerializeField] [Range(0f, 1f)] float redChance = 0.5f;
    [SerializeField] float boxSize = 0.3f;
    // No lifetime: a timed Destroy also removed boxes still on the belt and desynced the PLC FIFO.
    // Boxes are removed by BinSink when they reach a bin.

    float timer;
    int spawned;

    // Counts down and spawns when the interval has passed.
    void Update()
    {
        if (!spawning) return;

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
        box.GetComponent<Renderer>().material.color = red ? Color.red : Color.green;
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
