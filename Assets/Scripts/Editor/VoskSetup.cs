using System;
using System.IO;
using System.IO.Compression;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Networking;
#if UNITY_ANDROID
using UnityEditor.Android;
#endif

/// <summary>
/// Sets up Vosk, the offline speech recognizer used by VoiceCommands:
///  • Model: downloads the small English model (~40 MB) into Assets/StreamingAssets/vosk-model-en
///    and adds the 'uuid' file Vosk needs to copy it out of the app. Asked once when the Editor
///    opens and the model is missing; also under Tools → Voice → Download Vosk Model.
///  • Library: adds the Vosk Android library (+ JNA) to the generated Gradle project, so Gradle
///    downloads it from Maven Central during the build. Nothing to install by hand.
///  • Build check: an Android build stops with a clear message if the model is missing.
/// </summary>
[InitializeOnLoad]
public class VoskSetup : IPreprocessBuildWithReport
#if UNITY_ANDROID
    , IPostGenerateGradleAndroidProject
#endif
{
    public const string ModelName = "vosk-model-small-en-us-0.15";
    public const string ModelUrl = "https://alphacephei.com/vosk/models/" + ModelName + ".zip";
    public const string ModelFolder = "Assets/StreamingAssets/vosk-model-en"; // = VoiceCommands.modelFolder

    private const string VoskDependency = "implementation 'com.alphacephei:vosk-android:0.3.47@aar'";
    private const string JnaDependency = "implementation 'net.java.dev.jna:jna:5.13.0@aar'";
    private const string AskedKey = "VoskSetup.AskedThisSession";

    private static UnityWebRequest download;
    private static string zipPath;

    public int callbackOrder => 0;

    public static bool ModelPresent =>
        File.Exists(Path.Combine(ModelFolder, "uuid")) && Directory.Exists(Path.Combine(ModelFolder, "am"));

    static VoskSetup()
    {
        // Offer the download once per Editor session if the model is missing
        EditorApplication.delayCall += () =>
        {
            if (ModelPresent || SessionState.GetBool(AskedKey, false) || Application.isBatchMode) return;
            SessionState.SetBool(AskedKey, true);
            if (EditorUtility.DisplayDialog("Voice commands: model missing",
                    "VoiceCommands uses Vosk for offline speech recognition and needs its English model " +
                    $"(~40 MB) in {ModelFolder}.\n\nDownload it now?", "Download", "Later"))
                DownloadModel();
        };
    }

    // ---------------------------------------------------------------- model download

    [MenuItem("Tools/Voice/Download Vosk Model")]
    public static void DownloadModel()
    {
        if (download != null)
        {
            Debug.Log("[VoskSetup] Download already running.");
            return;
        }
        Directory.CreateDirectory("Temp");
        zipPath = Path.Combine("Temp", ModelName + ".zip"); // project Temp folder: same drive as Assets, so the move works
        download = new UnityWebRequest(ModelUrl, UnityWebRequest.kHttpVerbGET)
        {
            downloadHandler = new DownloadHandlerFile(zipPath) { removeFileOnAbort = true }
        };
        download.SendWebRequest();
        Debug.Log($"[VoskSetup] Downloading {ModelUrl} …");
        EditorApplication.update += PollDownload;
    }

    private static void PollDownload()
    {
        if (download == null) { EditorApplication.update -= PollDownload; return; }

        if (!download.isDone)
        {
            if (EditorUtility.DisplayCancelableProgressBar("Downloading Vosk model",
                    $"{ModelName}.zip  ({download.downloadedBytes / (1024 * 1024)} MB)", download.downloadProgress))
            {
                download.Abort();
            }
            return;
        }

        EditorApplication.update -= PollDownload;
        EditorUtility.ClearProgressBar();
        var request = download;
        download = null;

        if (request.result != UnityWebRequest.Result.Success)
        {
            Debug.LogError($"[VoskSetup] Model download failed: {request.error}. " +
                           $"Download {ModelUrl} yourself, unzip it, rename the folder to 'vosk-model-en', put it in " +
                           "Assets/StreamingAssets and add a text file called 'uuid' (any text) inside it.");
            request.Dispose();
            return;
        }
        request.Dispose();

        try
        {
            InstallModel(zipPath);
            Debug.Log($"[VoskSetup] Vosk model installed in {ModelFolder}.");
            EditorUtility.DisplayDialog("Voice commands", "Vosk model installed. Build to the phone to use it.", "OK");
        }
        catch (Exception e)
        {
            Debug.LogError("[VoskSetup] Could not unpack the model: " + e);
        }
        finally
        {
            try { File.Delete(zipPath); } catch (Exception) { }
        }
    }

    private static void InstallModel(string zip)
    {
        string temp = Path.Combine("Temp", "vosk-unpack-" + Guid.NewGuid().ToString("N"));
        ZipFile.ExtractToDirectory(zip, temp);

        // The zip holds one folder (vosk-model-small-en-us-0.15); fall back to the zip root
        string source = Path.Combine(temp, ModelName);
        if (!Directory.Exists(source))
        {
            var dirs = Directory.GetDirectories(temp);
            source = dirs.Length == 1 ? dirs[0] : temp;
        }

        if (Directory.Exists(ModelFolder)) FileUtil.DeleteFileOrDirectory(ModelFolder);
        if (File.Exists(ModelFolder + ".meta")) FileUtil.DeleteFileOrDirectory(ModelFolder + ".meta");
        Directory.CreateDirectory(Path.GetDirectoryName(ModelFolder));
        FileUtil.MoveFileOrDirectory(source, ModelFolder);
        try { Directory.Delete(temp, true); } catch (Exception) { }

        // Vosk's StorageService copies the model out of the APK only when this id changes
        File.WriteAllText(Path.Combine(ModelFolder, "uuid"), ModelName + "\n");
        AssetDatabase.Refresh();
    }

    // ---------------------------------------------------------------- build

    public void OnPreprocessBuild(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.Android) return;
        if (!ModelPresent)
            throw new BuildFailedException(
                $"[VoskSetup] The Vosk model is missing ({ModelFolder}). Run Tools → Voice → Download Vosk Model, then build again.");
    }

#if UNITY_ANDROID
    // Adds the Vosk library to unityLibrary/build.gradle (Gradle fetches it from Maven Central)
    // and keeps its classes from being removed by minification (they're only used via JNI).
    public void OnPostGenerateGradleAndroidProject(string path)
    {
        string gradle = Path.Combine(path, "build.gradle");
        if (File.Exists(gradle))
        {
            string text = File.ReadAllText(gradle);
            if (!text.Contains("com.alphacephei:vosk-android"))
            {
                int deps = text.IndexOf("dependencies {", StringComparison.Ordinal);
                if (deps >= 0)
                {
                    int insertAt = deps + "dependencies {".Length;
                    text = text.Insert(insertAt, "\n    " + VoskDependency + "\n    " + JnaDependency);
                    File.WriteAllText(gradle, text);
                }
                else
                {
                    File.AppendAllText(gradle, "\ndependencies {\n    " + VoskDependency + "\n    " + JnaDependency + "\n}\n");
                }
            }
        }
        else
        {
            Debug.LogError($"[VoskSetup] {gradle} not found; the Vosk library wasn't added.");
        }

        const string keep = "\n-keep class org.vosk.** { *; }\n-keep class com.sun.jna.** { *; }\n-dontwarn java.awt.**\n";
        string proguard = Path.Combine(path, "proguard-unity.txt");
        if (File.Exists(proguard))
        {
            if (!File.ReadAllText(proguard).Contains("org.vosk")) File.AppendAllText(proguard, keep);
        }
    }
#endif
}
