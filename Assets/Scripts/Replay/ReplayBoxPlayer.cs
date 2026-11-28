using System.Collections.Generic;
using UnityEngine;

// Shows the recorded boxes (decision 59 C): one "ghost" cube per box, posed from the 25 Hz samples at the
// playhead. Ghosts have no Rigidbody and no collider, so physics, the bins (BinSink) and the sensors never
// touch them; they only move where the recording says, so the replay shows what really happened
// (a re-simulation with physics could drift and show a push failure that never happened).
// Stateless per frame: the pose depends only on the playhead, so scrubbing back and forth just works.
[RequireComponent(typeof(ReplayController))]
public class ReplayBoxPlayer : MonoBehaviour
{
    // A real material asset (M_Box, URP Lit). Needed for builds: a build only contains the shaders of materials
    // the scene references; Unity's built-in default material of CreatePrimitive is not one of them (magenta boxes).
    [SerializeField] Material boxMaterial;

    ReplayController controller;
    float holdAfterLast;   // s a box stays visible after its last sample (one sample interval)

    // All samples of one box, in time order, plus its ghost object.
    class GhostBox
    {
        public float[] t;
        public Vector3[] p;
        public Quaternion[] r;
        public float[] s;
        public GameObject go;
    }

    readonly List<GhostBox> ghosts = new();

    // Gets the controller on the same GameObject and waits for the recording.
    void Awake()
    {
        controller = GetComponent<ReplayController>();
        controller.Loaded += BuildGhosts;
        if (boxMaterial == null)
            Debug.LogWarning($"{name}: Box Material is not set: boxes will be magenta in a build.", this);
    }

    void OnDestroy()
    {
        controller.Loaded -= BuildGhosts;
        foreach (GhostBox g in ghosts)
            if (g.go != null) Destroy(g.go);
    }

    // Groups the samples by box id and creates one hidden ghost per box, coloured like the live boxes.
    void BuildGhosts()
    {
        ReplayFile f = controller.File;
        holdAfterLast = f.header.sampleRate > 0f ? 1.5f / f.header.sampleRate : 0.1f;

        var byId = new Dictionary<int, List<BoxSample>>();
        foreach (BoxSample s in f.samples)
        {
            if (!byId.TryGetValue(s.id, out List<BoxSample> list)) byId[s.id] = list = new List<BoxSample>();
            list.Add(s);
        }

        foreach (BoxInfo info in f.boxes)
        {
            if (!byId.TryGetValue(info.id, out List<BoxSample> list) || list.Count == 0) continue;
            var g = new GhostBox
            {
                t = new float[list.Count], p = new Vector3[list.Count],
                r = new Quaternion[list.Count], s = new float[list.Count],
            };
            for (int i = 0; i < list.Count; i++)
            {
                BoxSample s = list[i];
                g.t[i] = s.t;
                g.p[i] = new Vector3(s.px, s.py, s.pz);
                g.r[i] = new Quaternion(s.rx, s.ry, s.rz, s.rw);
                g.s[i] = s.s;
            }
            g.go = CreateGhost(info);
            ghosts.Add(g);
        }
    }

    // Same look as a live box (BoxSpawner): a cube in red or green. The collider is switched off at once and
    // destroyed, so the ghost is never seen by a sensor, a bin trigger or the belt.
    GameObject CreateGhost(BoxInfo info)
    {
        bool red = info.c == BoxColour.Red;
        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = $"Ghost_{(red ? "Red" : "Green")}_{info.id:000}";
        Collider col = go.GetComponent<Collider>();
        col.enabled = false;
        Destroy(col);
        Renderer rend = go.GetComponent<Renderer>();
        if (boxMaterial != null) rend.sharedMaterial = boxMaterial;
        rend.material.color = red ? Color.red : Color.green;   // .material = this box's own copy, so colours do not mix
        go.SetActive(false);   // scene root, like the live boxes: the recorded pose and scale are world values
        return go;
    }

    // Poses every ghost for the current playhead. Runs every frame, also while paused (the viewer may scrub).
    void LateUpdate()
    {
        if (!controller.IsLoaded) return;
        float now = controller.Time;
        foreach (GhostBox g in ghosts) Pose(g, now);
    }

    // Visible from the first sample until shortly after the last one (the box was destroyed then: bin, kill plane,
    // C key). Between two samples position and scale are interpolated linearly, the rotation spherically.
    void Pose(GhostBox g, float now)
    {
        int last = g.t.Length - 1;
        bool visible = now >= g.t[0] && now <= g.t[last] + holdAfterLast;
        if (g.go.activeSelf != visible) g.go.SetActive(visible);
        if (!visible) return;

        int i = System.Array.BinarySearch(g.t, now);
        if (i < 0) i = ~i - 1;   // index of the sample at or before now
        Vector3 pos; Quaternion rot; float scale;
        if (i >= last)
        {
            pos = g.p[last]; rot = g.r[last]; scale = g.s[last];
        }
        else
        {
            float k = Mathf.InverseLerp(g.t[i], g.t[i + 1], now);
            pos = Vector3.Lerp(g.p[i], g.p[i + 1], k);
            rot = Quaternion.Slerp(g.r[i], g.r[i + 1], k);
            scale = Mathf.Lerp(g.s[i], g.s[i + 1], k);
        }
        g.go.transform.SetPositionAndRotation(pos, rot);
        g.go.transform.localScale = Vector3.one * scale;   // the sample holds the box's own scale (0.3 m cube = 0.3)
    }
}
