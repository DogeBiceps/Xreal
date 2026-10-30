using System.Collections;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

/// Listens for "up" / "down" via Vosk and flashes a visible indicator.
/// Put on the same GameObject as VoskSpeechToText (KeyPhrases: up, down, [unk]).
public class VoiceCommandIndicator : MonoBehaviour
{
    [SerializeField] VoskSpeechToText vosk;
    [SerializeField] TMP_Text indicator;          // world-space text in front of the XR camera
    [SerializeField] Color idleColor = new Color(1f, 1f, 1f, 0.35f);
    [SerializeField] Color hitColor = new Color(0.2f, 1f, 0.4f, 1f);
    [SerializeField] float fadeSeconds = 1.0f;

    // Matches the first "text": "up|down" in Vosk's JSON (works with and without alternatives)
    static readonly Regex CommandRegex =
        new Regex("\"text\"\\s*:\\s*\"(up|down)\"", RegexOptions.IgnoreCase);

    Coroutine flash;

    IEnumerator Start()
    {
        if (!vosk) vosk = GetComponent<VoskSpeechToText>();
        SetIndicator("listening…", idleColor);

#if UNITY_ANDROID
        if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
        {
            Permission.RequestUserPermission(Permission.Microphone);
            yield return new WaitUntil(() =>
                Permission.HasUserAuthorizedPermission(Permission.Microphone));
        }
#endif
        vosk.OnTranscriptionResult += HandleResult;
        vosk.StartVoskStt(startMicrophone: true);
        yield break;
    }

    void OnDestroy()
    {
        if (vosk) vosk.OnTranscriptionResult -= HandleResult;
    }

    void HandleResult(string json)
    {
        var match = CommandRegex.Match(json);
        if (!match.Success) return;   // [unk] or empty result

        string command = match.Groups[1].Value.ToLowerInvariant();
        Debug.Log($"[Voice] command: {command}");
        OnCommand(command);
    }

    void OnCommand(string command)
    {
        string label = command == "up" ? "▲ UP" : "▼ DOWN";
        if (flash != null) StopCoroutine(flash);
        flash = StartCoroutine(Flash(label));
        // Later: forward `command` to the same pipeline as the MediaPipe gestures.
    }

    IEnumerator Flash(string label)
    {
        SetIndicator(label, hitColor);
        yield return new WaitForSeconds(0.4f);
        for (float t = 0; t < fadeSeconds; t += Time.deltaTime)
        {
            indicator.color = Color.Lerp(hitColor, idleColor, t / fadeSeconds);
            yield return null;
        }
        SetIndicator("listening…", idleColor);
    }

    void SetIndicator(string text, Color color)
    {
        indicator.text = text;
        indicator.color = color;
    }
}
