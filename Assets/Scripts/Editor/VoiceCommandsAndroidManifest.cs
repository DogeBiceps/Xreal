#if UNITY_ANDROID
using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

/// <summary>
/// Adds what Android's SpeechRecognizer needs to the generated manifest:
/// the RECORD_AUDIO permission, and a &lt;queries&gt; entry so the app can see the
/// speech recognition service (required on Android 11+, otherwise the recognizer fails to bind).
/// </summary>
public class VoiceCommandsAndroidManifest : IPostGenerateGradleAndroidProject
{
    private const string AndroidNs = "http://schemas.android.com/apk/res/android";

    public int callbackOrder => 100;

    public void OnPostGenerateGradleAndroidProject(string path)
    {
        string manifestPath = Path.Combine(path, "src", "main", "AndroidManifest.xml");
        if (!File.Exists(manifestPath))
        {
            Debug.LogWarning($"[VoiceCommands] Manifest not found at {manifestPath}");
            return;
        }

        var doc = new XmlDocument();
        doc.Load(manifestPath);
        var manifest = doc.DocumentElement;
        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("android", AndroidNs);

        // <uses-permission android:name="android.permission.RECORD_AUDIO"/>
        if (manifest.SelectSingleNode(
                "uses-permission[@android:name='android.permission.RECORD_AUDIO']", ns) == null)
        {
            var perm = doc.CreateElement("uses-permission");
            perm.SetAttribute("name", AndroidNs, "android.permission.RECORD_AUDIO");
            manifest.PrependChild(perm);
        }

        // <queries><intent><action android:name="android.speech.RecognitionService"/></intent></queries>
        if (manifest.SelectSingleNode(
                "queries/intent/action[@android:name='android.speech.RecognitionService']", ns) == null)
        {
            var queries = doc.CreateElement("queries");
            var intent = doc.CreateElement("intent");
            var action = doc.CreateElement("action");
            action.SetAttribute("name", AndroidNs, "android.speech.RecognitionService");
            intent.AppendChild(action);
            queries.AppendChild(intent);
            manifest.AppendChild(queries);
        }

        doc.Save(manifestPath);
    }
}
#endif
