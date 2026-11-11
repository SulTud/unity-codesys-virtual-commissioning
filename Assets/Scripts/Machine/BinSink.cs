using UnityEngine;

// Removes boxes that reach a bin (or fall out of the world), so they do not pile up.
// Part of the plant model only: in a real plant the bins are emptied by people.
// Needs a Collider with Is Trigger = ON on the same GameObject; boxes have a Rigidbody,
// which Unity requires for trigger events.
public class BinSink : MonoBehaviour
{
    [SerializeField] float delay = 2f;        // s; long enough to see the box land in the bin
    [SerializeField] bool reportAsLost;       // ON for the kill plane: a box there is a finding, not normal flow

    // Fail fast: without a trigger collider this script would silently never fire.
    // The object may also carry a solid collider (e.g. the bin walls), so check ALL colliders:
    // GetComponent<Collider>() returns only the first one, which may be the solid one.
    void Awake()
    {
        foreach (Collider col in GetComponents<Collider>())
            if (col.isTrigger) return; // at least one trigger volume: OK

        Debug.LogError($"[BinSink] {name} needs a Collider with Is Trigger = ON.", this);
        enabled = false;
    }

    // Called by Unity when a collider enters the trigger; only boxes (BoxColour) are removed.
    void OnTriggerEnter(Collider other)
    {
        if (!enabled) return; // trigger callbacks still run on a disabled script
        if (other.GetComponent<BoxColour>() == null) return;

        if (reportAsLost)
            Debug.LogWarning($"[BinSink] {other.name} left the machine outside a bin (lost box).", other);

        Destroy(other.gameObject, delay);
    }
}
