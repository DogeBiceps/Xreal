using UnityEngine;

/// <summary>
/// List of the voice-line clips in Assets/Audio, so VoiceLines can find them at runtime.
/// Kept at Assets/Resources/VoiceLinesLibrary.asset and updated automatically by the Editor
/// (VoiceLinesLibraryBuilder) whenever files in Assets/Audio change and before every build.
/// </summary>
public class VoiceLinesLibrary : ScriptableObject
{
    public AudioClip[] clips = new AudioClip[0];
}
