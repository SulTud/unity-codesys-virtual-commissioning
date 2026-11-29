using System;
using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;

// Replay clock (M4 part 2, decisions 58-59, 66): loads one recording from StreamingAssets/Replays and owns the
// playhead, the time in the recording that the whole scene shows right now. Every replay component reads
// Time (seconds since the recording started) from here; nothing else advances the replay.
// Speed and pause use Unity's Time.timeScale, so the plant model (pusher stroke, physics, PLC lamp timing
// from the file) runs at the same speed as the playhead: 2x means everything twice as fast, pause stops all.
// Keyboard shortcuts (desktop): Space = play / pause, Left / Right = 5 s back / forward.
public class ReplayController : MonoBehaviour
{
    [SerializeField] string fileName = "run_20261126_222318.json";   // in StreamingAssets/Replays/
    [SerializeField] bool playOnLoad = true;
    [SerializeField] float skipSeconds = 5f;                          // Left / Right keys

    public const int SupportedFormat = 1;   // ReplayHeader.formatVersion this code can read (decision 60)

    float speed = 1f;

    // The loaded recording; null until loading has finished (or if it failed).
    public ReplayFile File { get; private set; }
    public bool IsLoaded => File != null;

    // Optional caption overrides from "<recording>.captions.json" next to the recording; null if there is none.
    // Set before Loaded is raised, so the UI can apply it when it builds the markers.
    public CaptionFile Captions { get; private set; }

    // Playhead: seconds since the recording started. 0 while not loaded.
    public float Time { get; private set; }

    // Length of the recording (time of its last entry).
    public float Duration { get; private set; }

    public bool Playing { get; private set; }
    public float Speed => speed;

    // Raised once when the recording is ready (the replay components build their lookup tables then).
    public event Action Loaded;

    // Raised after every jump of the playhead (Seek, Left / Right): components that keep state
    // (pusher position, HMI event log) must re-align with the new time instead of continuing smoothly.
    public event Action Seeked;

    // Starts loading. A coroutine, because in a Web build StreamingAssets is a URL and can only be read
    // asynchronously (UnityWebRequest); the same code also reads the local file in the Editor.
    void Start() => StartCoroutine(Load());

    IEnumerator Load()
    {
        string path = System.IO.Path.Combine(Application.streamingAssetsPath, "Replays", fileName);
        if (!path.Contains("://")) path = "file://" + path;   // Editor / desktop: a file path; Web build: already a URL

        using UnityWebRequest request = UnityWebRequest.Get(path);
        yield return request.SendWebRequest();
        if (request.result != UnityWebRequest.Result.Success)
        {
            Debug.LogError($"[Replay] Could not load Replays/{fileName}: {request.error}", this);
            yield break;
        }

        ReplayFile file;
        try
        {
            file = JsonUtility.FromJson<ReplayFile>(request.downloadHandler.text);
        }
        catch (Exception e)
        {
            Debug.LogError($"[Replay] Replays/{fileName} is not a valid recording: {e.Message}", this);
            yield break;
        }
        // Fail closed: a file of another format version would be misread silently.
        if (file?.header == null || file.header.formatVersion != SupportedFormat)
        {
            Debug.LogError($"[Replay] Replays/{fileName}: format version {file?.header?.formatVersion} is not {SupportedFormat}.", this);
            yield break;
        }

        yield return LoadCaptions(path);

        File = file;
        Duration = LastTime(file);
        Time = 0f;
        Debug.Log($"[Replay] Loaded {fileName}: {Duration:F1} s, {file.boxes.Count} boxes, recorded {file.header.recordedAt}, " +
                  $"commit {file.header.repoCommit}{(file.header.plcUncommitted ? " (PLC uncommitted)" : "")}");
        Loaded?.Invoke();
        if (playOnLoad) Play();
    }

    // Reads the optional caption file next to the recording (same folder, ".captions.json" instead of ".json").
    // Missing file = normal (automatic captions only), so it is an info line, not an error. A broken file is an
    // error but does not stop the replay: the automatic captions still work.
    IEnumerator LoadCaptions(string recordingUrl)
    {
        Captions = null;
        string url = System.IO.Path.ChangeExtension(recordingUrl, ".captions.json");      // also works on a Web URL
        string shortName = System.IO.Path.ChangeExtension(fileName, ".captions.json");

        using UnityWebRequest request = UnityWebRequest.Get(url);
        yield return request.SendWebRequest();
        if (request.result != UnityWebRequest.Result.Success)
        {
            Debug.Log($"[Replay] No caption file ({shortName}): automatic captions only.");
            yield break;
        }
        try
        {
            Captions = JsonUtility.FromJson<CaptionFile>(request.downloadHandler.text);
            Debug.Log($"[Replay] Caption file {shortName}: {Captions?.captions?.Count ?? 0} entries.");
        }
        catch (Exception e)
        {
            Debug.LogError($"[Replay] {shortName} is not valid JSON, ignored: {e.Message}", this);
        }
    }

    // Time of the last entry in any of the lists = length of the recording.
    static float LastTime(ReplayFile f)
    {
        float last = 0f;
        if (f.signals.Count > 0) last = Mathf.Max(last, f.signals[^1].t);
        if (f.samples.Count > 0) last = Mathf.Max(last, f.samples[^1].t);
        if (f.plantEvents.Count > 0) last = Mathf.Max(last, f.plantEvents[^1].t);
        return last;
    }

    // Advances the playhead with the scaled frame time and handles the keyboard shortcuts.
    void Update()
    {
        if (!IsLoaded) return;

        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb.spaceKey.wasPressedThisFrame) TogglePlay();
            if (kb.leftArrowKey.wasPressedThisFrame) Seek(Time - skipSeconds);
            if (kb.rightArrowKey.wasPressedThisFrame) Seek(Time + skipSeconds);
        }

        if (!Playing) return;
        Time += UnityEngine.Time.deltaTime;   // scaled: already multiplied by the replay speed
        if (Time >= Duration)
        {
            Time = Duration;
            Pause();   // stop at the end; the viewer can scrub back or press Play again
        }
    }

    // Plays from the current time; at the very end it starts again from 0.
    public void Play()
    {
        if (!IsLoaded) return;
        if (Time >= Duration) Seek(0f);
        Playing = true;
        UnityEngine.Time.timeScale = speed;
    }

    // Freezes the whole scene (timeScale 0): the playhead, the pusher and physics all stop.
    public void Pause()
    {
        Playing = false;
        UnityEngine.Time.timeScale = 0f;
    }

    public void TogglePlay()
    {
        if (Playing) Pause(); else Play();
    }

    // Replay speed (e.g. 1, 2, 4). Takes effect at once while playing.
    public void SetSpeed(float value)
    {
        speed = Mathf.Clamp(value, 0.25f, 8f);
        if (Playing) UnityEngine.Time.timeScale = speed;
    }

    // Jumps to a time in the recording (clamped to 0..Duration) and tells the stateful components.
    public void Seek(float time)
    {
        if (!IsLoaded) return;
        Time = Mathf.Clamp(time, 0f, Duration);
        Seeked?.Invoke();
    }

    // Leaves Unity's global time scale as it was: a paused replay must not freeze the next Play session
    // in the Editor or another scene.
    void OnDisable() => UnityEngine.Time.timeScale = 1f;
}
