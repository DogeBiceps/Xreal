using UnityEngine;

/// <summary>
/// Places a head-locked window (the camera feed) at the right side of the glasses' view,
/// vertically centred. Everything outside the window stays black, which is see-through on
/// XREAL glasses.
///
/// Put this on the world-space Canvas that is a child of the XR Main Camera.
/// The window keeps its aspect ratio; only its position, size and distance are changed.
/// </summary>
public class CornerWindow : MonoBehaviour
{
    [Tooltip("The UI element to place. Defaults to the EyeCameraFeed display.")]
    [SerializeField] private RectTransform window;

    [Tooltip("Window width as a fraction of the glasses' view width")]
    [SerializeField, Range(0.1f, 1f)] private float widthOfView = 0.35f;

    [Tooltip("Distance from the eyes in meters")]
    [SerializeField, Range(0.5f, 5f)] private float distance = 2f;

    [Tooltip("Gap to the right edge of the view, as a fraction of the view size")]
    [SerializeField, Range(0f, 0.2f)] private float margin = 0.04f;

    [Tooltip("Vertical field of view of the glasses in degrees. 0 = read it from the camera.")]
    [SerializeField] private float verticalFovOverride = 0f;

    private Camera cam;
    private readonly Vector3[] corners = new Vector3[4];

    private void Awake()
    {
        if (window == null)
        {
            var feed = GetComponent<EyeCameraFeed>();
            if (feed != null && feed.Display != null) window = feed.Display.rectTransform;
        }

        cam = transform.parent != null ? transform.parent.GetComponent<Camera>() : null;
        if (cam == null)
        {
            cam = Camera.main;
            if (cam != null)
            {
                Debug.LogWarning("[CornerWindow] Canvas is not a child of the camera; moving it under the Main Camera.");
                transform.SetParent(cam.transform, false);
            }
        }
    }

    private void LateUpdate()
    {
        if (cam == null || window == null) return;

        // Window bounds in canvas-local units (unaffected by the canvas' own scale)
        window.GetWorldCorners(corners);
        Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
        for (int i = 0; i < 4; i++)
        {
            Vector3 p = transform.InverseTransformPoint(corners[i]);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        float w = max.x - min.x, h = max.y - min.y;
        if (w <= 0f || h <= 0f) return;
        Vector3 center = (min + max) * 0.5f;

        // Visible area at the chosen distance
        float vfov = verticalFovOverride > 0f ? verticalFovOverride : cam.fieldOfView;
        float halfH = distance * Mathf.Tan(vfov * 0.5f * Mathf.Deg2Rad);
        float halfW = halfH * cam.aspect;

        float scale = widthOfView * 2f * halfW / w;
        float halfWinW = w * scale * 0.5f;
        float x = Mathf.Max(0f, halfW * (1f - 2f * margin) - halfWinW);

        // Right side, vertically centred
        Vector3 target = new Vector3(x, 0f, distance);

        transform.localRotation = Quaternion.identity;
        transform.localScale = Vector3.one * scale;
        transform.localPosition = target - center * scale;
    }
}
