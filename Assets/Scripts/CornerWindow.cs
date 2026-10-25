using System;
using System.Reflection;
using UnityEngine;
using Unity.XR.XREAL;

/// <summary>
/// Places a head-locked window (the Eye camera feed) in a corner of the glasses' view,
/// like the glasses' own corner mode. Everything outside the window stays black,
/// which is see-through on XREAL glasses.
///
/// Put this on the world-space Canvas that is a child of the XR Main Camera.
/// The window keeps its aspect ratio; only its position, size and distance are changed.
/// </summary>
public class CornerWindow : MonoBehaviour
{
    public enum Placement { Center, TopLeft, TopRight, BottomLeft, BottomRight, Left, Right }

    // Order used by NextPlacement()
    private static readonly Placement[] Cycle =
        { Placement.TopRight, Placement.BottomRight, Placement.BottomLeft, Placement.TopLeft, Placement.Center };

    [Tooltip("The UI element to place. Defaults to the EyeCameraFeed display.")]
    [SerializeField] private RectTransform window;

    [Tooltip("Where in the view the window sits")]
    [SerializeField] private Placement placement = Placement.TopRight;

    [Tooltip("Window width as a fraction of the glasses' view width")]
    [SerializeField, Range(0.1f, 1f)] private float widthOfView = 0.35f;

    [Tooltip("Distance from the eyes in meters")]
    [SerializeField, Range(0.5f, 5f)] private float distance = 2f;

    [Tooltip("Gap to the edge of the view, as a fraction of the view size")]
    [SerializeField, Range(0f, 0.2f)] private float margin = 0.04f;

    [Tooltip("Vertical field of view of the glasses in degrees. 0 = read it from the camera.")]
    [SerializeField] private float verticalFovOverride = 0f;

    [Header("Switch corner with a pinch (optional)")]
    [SerializeField] private EyeHandTracker pinchSource;
    [SerializeField] private bool cyclePlacementOnPinch = false;

    [Header("Switch corner with the glasses' buttons")]
    [Tooltip("The glasses' own placement button is blocked while an SDK app runs, so the app handles it instead.")]
    [SerializeField] private bool useGlassesButton = true;
    [SerializeField] private XREALKeyType glassesKey = XREALKeyType.MULTI_KEY;
    [SerializeField] private XREALClickType glassesClick = XREALClickType.DOUBLE_CLICK;
    [Tooltip("Also react to the glasses' 'switch space mode' event, if the glasses send it")]
    [SerializeField] private bool useSpaceModeButton = true;
    [Tooltip("Log every glasses button press to Logcat, to find out which buttons reach the app")]
    [SerializeField] private bool logGlassesButtons = true;

    private Camera cam;
    private XREALGlassesEventCallback spaceModeHandler;
    private EventInfo glassesEventExt;
    private readonly Vector3[] corners = new Vector3[4];

    public Placement CurrentPlacement
    {
        get => placement;
        set => placement = value;
    }

    /// <summary>For UI buttons: 0 Center, 1 TopLeft, 2 TopRight, 3 BottomLeft, 4 BottomRight, 5 Left, 6 Right.</summary>
    public void SetPlacement(int index) => placement = (Placement)Mathf.Clamp(index, 0, 6);

    /// <summary>Move to the next corner (TopRight -> BottomRight -> BottomLeft -> TopLeft -> Center).</summary>
    public void NextPlacement()
    {
        int i = System.Array.IndexOf(Cycle, placement);
        placement = Cycle[(i + 1) % Cycle.Length];
    }

    private void Awake()
    {
        if (window == null)
        {
            var feed = GetComponent<EyeCameraFeed>();
            if (feed != null && feed.Display != null) window = feed.Display.rectTransform;
        }
        if (pinchSource == null) pinchSource = GetComponent<EyeHandTracker>();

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

    private void OnEnable()
    {
        if (cyclePlacementOnPinch && pinchSource != null) pinchSource.onPinchStart.AddListener(NextPlacement);

        XREALCallbackHandler.OnXREALGlassesKeyClick += OnGlassesKeyClick;

        // The space-mode event is internal in the SDK, so subscribe through reflection
        if (useSpaceModeButton)
        {
            try
            {
                glassesEventExt = typeof(XREALCallbackHandler).GetEvent("OnGlassesEventExt",
                    BindingFlags.NonPublic | BindingFlags.Static);
                spaceModeHandler = OnGlassesEventExt;
                glassesEventExt?.GetAddMethod(true)?.Invoke(null, new object[] { spaceModeHandler });
            }
            catch (Exception e)
            {
                glassesEventExt = null;
                Debug.LogWarning($"[CornerWindow] Could not listen for the space-mode button: {e.Message}");
            }
        }
    }

    private void OnDisable()
    {
        if (pinchSource != null) pinchSource.onPinchStart.RemoveListener(NextPlacement);

        XREALCallbackHandler.OnXREALGlassesKeyClick -= OnGlassesKeyClick;

        if (glassesEventExt != null && spaceModeHandler != null)
        {
            try { glassesEventExt.GetRemoveMethod(true)?.Invoke(null, new object[] { spaceModeHandler }); }
            catch (Exception) { }
        }
        glassesEventExt = null;
    }

    private void OnGlassesKeyClick(XREALClickType click, XREALKeyType key)
    {
        if (logGlassesButtons) Debug.Log($"[CornerWindow] Glasses button: {key} {click}");
        if (useGlassesButton && key == glassesKey && click == glassesClick) NextPlacement();
    }

    private void OnGlassesEventExt(GlassesEventData data)
    {
        if (logGlassesButtons) Debug.Log($"[CornerWindow] Glasses event: {data.actionType} ({data.para})");
        if (data.actionType == XREALActionType.ACTION_TYPE_TRIGGER_SWITCH_SPACE_MODE) NextPlacement();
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
        float halfWinW = w * scale * 0.5f, halfWinH = h * scale * 0.5f;
        float x = Mathf.Max(0f, halfW * (1f - 2f * margin) - halfWinW);
        float y = Mathf.Max(0f, halfH * (1f - 2f * margin) - halfWinH);

        Vector2 dir = Direction(placement);
        Vector3 target = new Vector3(dir.x * x, dir.y * y, distance);

        transform.localRotation = Quaternion.identity;
        transform.localScale = Vector3.one * scale;
        transform.localPosition = target - center * scale;
    }

    private static Vector2 Direction(Placement p)
    {
        switch (p)
        {
            case Placement.TopLeft: return new Vector2(-1, 1);
            case Placement.TopRight: return new Vector2(1, 1);
            case Placement.BottomLeft: return new Vector2(-1, -1);
            case Placement.BottomRight: return new Vector2(1, -1);
            case Placement.Left: return new Vector2(-1, 0);
            case Placement.Right: return new Vector2(1, 0);
            default: return Vector2.zero;
        }
    }
}
