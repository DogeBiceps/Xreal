using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Keeps Assets/Resources/VoiceLinesLibrary.asset in sync with the clips in Assets/Audio:
/// when the Editor loads, when files in Assets/Audio change, and before every build.
/// Can also be run by hand: Tools → Refresh Voice Lines.
/// </summary>
[InitializeOnLoad]
public class VoiceLinesLibraryBuilder : AssetPostprocessor, IPreprocessBuildWithReport
{
    private const string AudioFolder = "Assets/Audio";
    private const string LibraryPath = "Assets/Resources/VoiceLinesLibrary.asset";

    static VoiceLinesLibraryBuilder()
    {
        EditorApplication.delayCall += Refresh;
    }

    public int callbackOrder => 0;

    public void OnPreprocessBuild(BuildReport report) => Refresh();

    private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
    {
        if (imported.Concat(deleted).Concat(moved).Concat(movedFrom).Any(p => p.StartsWith(AudioFolder + "/")))
            EditorApplication.delayCall += Refresh;
    }

    [MenuItem("Tools/Refresh Voice Lines")]
    public static void Refresh()
    {
        if (!AssetDatabase.IsValidFolder(AudioFolder)) return;

        var clips = AssetDatabase.FindAssets("t:AudioClip", new[] { AudioFolder })
            .Select(g => AssetDatabase.LoadAssetAtPath<AudioClip>(AssetDatabase.GUIDToAssetPath(g)))
            .Where(c => c != null)
            .OrderBy(c => c.name)
            .ToArray();

        var library = AssetDatabase.LoadAssetAtPath<VoiceLinesLibrary>(LibraryPath);
        if (library == null)
        {
            if (!AssetDatabase.IsValidFolder("Assets/Resources")) AssetDatabase.CreateFolder("Assets", "Resources");
            library = ScriptableObject.CreateInstance<VoiceLinesLibrary>();
            library.clips = clips;
            AssetDatabase.CreateAsset(library, LibraryPath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[VoiceLines] Created {LibraryPath} with {clips.Length} clips.");
            return;
        }

        if (library.clips != null && library.clips.SequenceEqual(clips)) return;
        library.clips = clips;
        EditorUtility.SetDirty(library);
        AssetDatabase.SaveAssets();
        Debug.Log($"[VoiceLines] Updated {LibraryPath}: {clips.Length} clips.");
    }
}
