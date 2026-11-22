using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Head-locked HUD in the glasses.
///
/// Left side: icons for app sound, microphone (voice commands), hand gestures and the camera window. White = on,
/// red with a slash = off.
/// Top centre: Heracles' battery percent, the Bluetooth connection, and what Heracles is doing
/// (sitting, standing up, standing, sitting down).
///
/// Created automatically if not in the scene. It builds a world-space canvas under the Main Camera
/// and sizes it to the glasses' view every frame, so it stays at the edges of the view.
/// </summary>
public class XrealHud : MonoBehaviour
{
    [Header("Placement")]
    [Tooltip("Distance from the eyes in meters")]
    [SerializeField, Range(0.5f, 5f)] private float distance = 2f;

    [Tooltip("Gap between the left icons and the left edge of the view, as a fraction of the view width. Smaller = wider HUD.")]
    [SerializeField, Range(0f, 0.25f)] private float sideMargin = 0.035f;

    [Tooltip("Gap between the robot status row and the top edge of the view, as a fraction of the view height. Smaller = higher.")]
    [SerializeField, Range(0f, 0.25f)] private float topMargin = 0.035f;

    [Tooltip("Moves the left icons up (positive) or down (negative), as a fraction of the view height")]
    [SerializeField, Range(-0.4f, 0.4f)] private float iconsRaise = 0.05f;

    [Tooltip("Size of the whole HUD (icons and text). 1 = normal")]
    [SerializeField, Range(0.5f, 2f)] private float hudScale = 1f;

    [Tooltip("Vertical field of view of the glasses in degrees. 0 = read it from the camera.")]
    [SerializeField] private float verticalFovOverride = 0f;

    [Header("Look (sizes in millimeters as seen at 2 m)")]
    [SerializeField] private float iconSize = 64f;
    [SerializeField] private float fontSize = 34f;
    [SerializeField] private Color onColor = Color.white;
    [SerializeField] private Color offColor = new Color(1f, 0.35f, 0.35f, 0.75f);
    [SerializeField] private Color dimColor = new Color(1f, 1f, 1f, 0.45f);
    [SerializeField] private Color goodColor = new Color(0.3f, 1f, 0.45f);
    [SerializeField] private Color warnColor = new Color(1f, 0.85f, 0.25f);
    [SerializeField] private Color badColor = new Color(1f, 0.3f, 0.3f);

    [Header("Sources (found automatically when empty)")]
    [SerializeField] private VoiceCommands voice;
    [SerializeField] private HeraclesBluetooth robot;
    [SerializeField] private EyeHandTracker hands;
    [SerializeField] private EyeCameraFeed cameraFeed;

    /// <summary>App sound: on unless the AudioListener is paused or muted.</summary>
    public bool SoundOn => !AudioListener.pause && AudioListener.volume > 0.001f;

    /// <summary>Turns all app sound on or off. For UI buttons / commands.</summary>
    public void SetSound(bool on)
    {
        AudioListener.pause = !on;
        if (on && AudioListener.volume <= 0.001f) AudioListener.volume = 1f;
    }

    public void ToggleSound() => SetSound(!SoundOn);

    private Camera cam;
    private RectTransform canvasRect, leftColumn, topRow, batteryFill;
    private RawImage soundIcon, micIcon, handIcon, cameraIcon, soundSlash, micSlash, handSlash, cameraSlash, linkDot;
    private TMP_Text batteryText, linkText, activityText;
    private float batteryUnit; // UI units per battery-texture unit (half the battery icon's height)

    // ---------------------------------------------------------------- setup

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (FindAnyObjectByType<XrealHud>() != null) return;
        new GameObject("XrealHud").AddComponent<XrealHud>();
    }

    private void Start()
    {
        cam = Camera.main;
        if (cam == null)
        {
            Debug.LogWarning("[XrealHud] No Main Camera; HUD not shown.");
            enabled = false;
            return;
        }
        if (voice == null) voice = FindAnyObjectByType<VoiceCommands>();
        if (robot == null) robot = FindAnyObjectByType<HeraclesBluetooth>();
        if (hands == null) hands = FindAnyObjectByType<EyeHandTracker>();
        if (cameraFeed == null) cameraFeed = FindAnyObjectByType<EyeCameraFeed>();
        Build();
    }

    private void Build()
    {
        var canvasGo = new GameObject("HUD Canvas", typeof(RectTransform), typeof(Canvas)) { layer = 5 }; // UI layer
        canvasRect = (RectTransform)canvasGo.transform;
        canvasRect.SetParent(cam.transform, false);
        var canvas = canvasGo.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = cam;
        canvasRect.localRotation = Quaternion.identity;

        // Left: status icons, stacked vertically
        leftColumn = NewRect("Status icons", canvasRect);
        leftColumn.anchorMin = leftColumn.anchorMax = leftColumn.pivot = new Vector2(0f, 0.5f);
        var column = leftColumn.gameObject.AddComponent<VerticalLayoutGroup>();
        column.spacing = iconSize * 0.4f;
        column.childAlignment = TextAnchor.MiddleLeft;
        column.childControlWidth = column.childControlHeight = false;
        column.childForceExpandWidth = column.childForceExpandHeight = false;
        FitToContent(leftColumn);

        soundIcon = Icon("Sound", leftColumn, HudIcons.Speaker, out soundSlash);
        micIcon = Icon("Mic", leftColumn, HudIcons.Mic, out micSlash);
        handIcon = Icon("Hand gestures", leftColumn, HudIcons.Hand, out handSlash);
        cameraIcon = Icon("Camera", leftColumn, HudIcons.Camera, out cameraSlash);

        // Top centre: battery, connection, activity in one row
        topRow = NewRect("Robot status", canvasRect);
        topRow.anchorMin = topRow.anchorMax = topRow.pivot = new Vector2(0.5f, 1f);
        var row = topRow.gameObject.AddComponent<HorizontalLayoutGroup>();
        row.spacing = fontSize * 0.5f;
        row.childAlignment = TextAnchor.MiddleCenter;
        row.childControlWidth = row.childControlHeight = true;
        row.childForceExpandWidth = row.childForceExpandHeight = false;
        FitToContent(topRow);

        // Battery icon with a fill bar inside
        float batteryHeight = fontSize * 1.1f;
        batteryUnit = batteryHeight * 0.5f;
        var batteryIcon = NewRect("Battery", topRow);
        Fixed(batteryIcon, batteryHeight * 2f, batteryHeight);
        batteryIcon.gameObject.AddComponent<RawImage>().texture = HudIcons.Battery;
        batteryFill = NewRect("Fill", batteryIcon);
        batteryFill.anchorMin = batteryFill.anchorMax = new Vector2(0.5f, 0.5f);
        batteryFill.pivot = new Vector2(0f, 0.5f);
        batteryFill.anchoredPosition = new Vector2(
            (HudIcons.BatteryBodyCenterX - HudIcons.BatteryInnerHalfWidth) * batteryUnit, 0f);
        batteryFill.gameObject.AddComponent<RawImage>().texture = Texture2D.whiteTexture;

        batteryText = Text("Battery %", topRow, "-- %");
        Spacer(topRow);

        var dot = NewRect("Bluetooth dot", topRow);
        Fixed(dot, fontSize * 0.5f, fontSize * 0.5f);
        linkDot = dot.gameObject.AddComponent<RawImage>();
        linkDot.texture = HudIcons.Dot;
        linkText = Text("Bluetooth", topRow, "Not connected");
        Spacer(topRow);

        activityText = Text("Activity", topRow, "–");
    }

    // ---------------------------------------------------------------- update

    private void LateUpdate()
    {
        if (canvasRect == null) return;
        FitToView();

        // Left icons
        SetIcon(soundIcon, soundSlash, SoundOn);
        SetIcon(micIcon, micSlash, voice != null && voice.IsListening && voice.CommandsEnabled);
        SetIcon(handIcon, handSlash, hands != null && hands.IsRunning);
        // On only while the camera window is actually visible (so it starts off: at startup the window
        // is set to the glasses' camera, which stays hidden outside testing mode)
        SetIcon(cameraIcon, cameraSlash, cameraFeed != null && cameraFeed.IsWindowVisible);

        // Robot status
        var state = robot != null ? robot.State : HeraclesBluetooth.LinkState.NotConnected;
        bool connected = state == HeraclesBluetooth.LinkState.Connected;

        int pct = connected ? robot.BatteryPercent : -1;
        SetText(batteryText, pct >= 0 ? pct + " %" : "-- %");
        batteryText.color = pct >= 0 ? onColor : dimColor;
        var fillColor = pct > 50 ? goodColor : pct > 20 ? warnColor : badColor;
        batteryFill.GetComponent<RawImage>().color = fillColor;
        batteryFill.sizeDelta = new Vector2(
            HudIcons.BatteryInnerHalfWidth * 2f * batteryUnit * Mathf.Clamp01(pct / 100f),
            HudIcons.BatteryInnerHalfHeight * 2f * batteryUnit);

        switch (state)
        {
            case HeraclesBluetooth.LinkState.Connected:
                linkDot.color = goodColor;
                SetText(linkText, "Connected");
                break;
            case HeraclesBluetooth.LinkState.Connecting:
                linkDot.color = warnColor;
                SetText(linkText, "Connecting…");
                break;
            default:
                linkDot.color = badColor;
                SetText(linkText, "Not connected");
                break;
        }
        linkText.color = connected ? onColor : dimColor;

        var activity = connected ? robot.Activity : HeraclesBluetooth.RobotActivity.Unknown;
        SetText(activityText, ActivityText(activity));
        activityText.color = activity == HeraclesBluetooth.RobotActivity.Unknown ? dimColor : onColor;
    }

    private static string ActivityText(HeraclesBluetooth.RobotActivity activity)
    {
        switch (activity)
        {
            case HeraclesBluetooth.RobotActivity.Sitting: return "Sitting";
            case HeraclesBluetooth.RobotActivity.StandingUp: return "Standing up…";
            case HeraclesBluetooth.RobotActivity.Standing: return "Standing";
            case HeraclesBluetooth.RobotActivity.SittingDown: return "Sitting down…";
            case HeraclesBluetooth.RobotActivity.Walking: return "Walking";
            default: return "–";
        }
    }

    /// <summary>Sizes the canvas to the visible area at the chosen distance and keeps the groups at its edges.</summary>
    private void FitToView()
    {
        float scale = distance / 2000f; // 1 canvas unit = 1 mm as seen at 2 m
        float vfov = verticalFovOverride > 0f ? verticalFovOverride : cam.fieldOfView;
        float halfH = distance * Mathf.Tan(vfov * 0.5f * Mathf.Deg2Rad);
        float halfW = halfH * cam.aspect;
        var size = new Vector2(2f * halfW / scale, 2f * halfH / scale);

        canvasRect.localPosition = new Vector3(0f, 0f, distance);
        canvasRect.localScale = Vector3.one * scale;
        if (canvasRect.sizeDelta != size) canvasRect.sizeDelta = size;

        // Placement and size are applied every frame, so they can be tuned live in the Inspector
        leftColumn.anchoredPosition = new Vector2(size.x * sideMargin, size.y * iconsRaise);
        topRow.anchoredPosition = new Vector2(0f, -size.y * topMargin);
        leftColumn.localScale = topRow.localScale = Vector3.one * hudScale;
    }

    // ---------------------------------------------------------------- helpers

    private void SetIcon(RawImage icon, RawImage slash, bool on)
    {
        icon.color = on ? onColor : offColor;
        slash.enabled = !on;
        slash.color = offColor;
    }

    private static void SetText(TMP_Text text, string value)
    {
        if (text.text != value) text.text = value;
    }

    private static RectTransform NewRect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform)) { layer = 5 };
        var rect = (RectTransform)go.transform;
        rect.SetParent(parent, false);
        return rect;
    }

    private static void FitToContent(RectTransform rect)
    {
        var fitter = rect.gameObject.AddComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    private static void Fixed(RectTransform rect, float width, float height)
    {
        rect.sizeDelta = new Vector2(width, height);
        var element = rect.gameObject.AddComponent<LayoutElement>();
        element.minWidth = element.preferredWidth = width;
        element.minHeight = element.preferredHeight = height;
    }

    private RawImage Icon(string name, RectTransform parent, Texture2D texture, out RawImage slash)
    {
        var rect = NewRect(name, parent);
        rect.sizeDelta = new Vector2(iconSize, iconSize);
        var icon = rect.gameObject.AddComponent<RawImage>();
        icon.texture = texture;

        var slashRect = NewRect("Off", rect);
        slashRect.anchorMin = Vector2.zero;
        slashRect.anchorMax = Vector2.one;
        slashRect.offsetMin = slashRect.offsetMax = Vector2.zero;
        slash = slashRect.gameObject.AddComponent<RawImage>();
        slash.texture = HudIcons.Slash;
        return icon;
    }

    private TMP_Text Text(string name, RectTransform parent, string value)
    {
        var rect = NewRect(name, parent);
        var text = rect.gameObject.AddComponent<TextMeshProUGUI>();
        text.text = value;
        text.fontSize = fontSize;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.textWrappingMode = TextWrappingModes.NoWrap;
        text.raycastTarget = false;
        return text;
    }

    private void Spacer(RectTransform parent)
    {
        var rect = NewRect("Spacer", parent);
        Fixed(rect, fontSize * 0.6f, 1f);
    }
}
