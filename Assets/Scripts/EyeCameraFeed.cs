using UnityEngine;
using UnityEngine.UI;
using Unity.XR.XREAL;

/// <summary>
/// Shows the XREAL Eye RGB camera feed on a RawImage.
/// The RawImage must use the YUV material from XREAL's "Camera Features" sample
/// (the camera delivers YUV_420_888 as three textures: Y, U, V).
/// Also exposes the latest YUV textures so other scripts (e.g. EyeHandTracker) can use them.
/// </summary>
public class EyeCameraFeed : MonoBehaviour
{
    [Tooltip("RawImage using the YUV material from the Camera Features sample")]
    [SerializeField] private RawImage display;

    [Tooltip("Width of the display in canvas units; height follows the camera's aspect ratio")]
    [SerializeField] private float displayWidth = 1600f;

    [Tooltip("Enable if the image appears upside down")]
    [SerializeField] private bool flipVertically = false;

    private XREALRGBCameraTexture rgbCamera;
    private Material yuvMaterial;
    private bool sizeSet;

    /// <summary>Latest Y, U, V plane textures (null until the camera delivers frames).</summary>
    public Texture2D[] CurrentYuv { get; private set; }

    /// <summary>Camera resolution (zero until known).</summary>
    public Vector2Int Resolution { get; private set; }

    /// <summary>The RawImage the feed is drawn on.</summary>
    public RawImage Display => display;

    /// <summary>True if the display is drawn upside down via uvRect.</summary>
    public bool FlippedVertically => flipVertically;

    private void Start()
    {
        // Instance the material so the sample's asset isn't modified at runtime
        yuvMaterial = new Material(display.material);
        display.material = yuvMaterial;

        if (flipVertically)
            display.uvRect = new Rect(0, 1, 1, -1);

        rgbCamera = XREALRGBCameraTexture.CreateSingleton();
        rgbCamera.StartCapture();
    }

    // Poll in Update so textures are always assigned on the main thread
    private void Update()
    {
        if (rgbCamera == null) return;

        Texture2D[] yuv = rgbCamera.GetYUVFormatTextures();
        if (yuv == null || yuv.Length < 3 || yuv[0] == null) return;

        CurrentYuv = yuv;
        display.texture = yuv[0];
        yuvMaterial.SetTexture("_UTex", yuv[1]);
        yuvMaterial.SetTexture("_VTex", yuv[2]);

        if (!sizeSet)
        {
            Vector2Int res = rgbCamera.GetResolution();
            if (res.x > 0 && res.y > 0)
            {
                Resolution = res;
                display.rectTransform.sizeDelta =
                    new Vector2(displayWidth, displayWidth * res.y / res.x);
                sizeSet = true;
                Debug.Log($"[EyeCameraFeed] XREAL Eye resolution: {res.x}x{res.y}");
            }
        }
    }

    private void OnApplicationPause(bool paused)
    {
        if (rgbCamera == null) return;
        if (paused) rgbCamera.StopCapture();
        else rgbCamera.StartCapture();
    }

    private void OnDestroy()
    {
        if (rgbCamera != null) rgbCamera.StopCapture();
        if (yuvMaterial != null) Destroy(yuvMaterial);
    }
}
