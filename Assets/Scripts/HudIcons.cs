using System;
using UnityEngine;

/// <summary>
/// White icons for the HUD, drawn in code at startup (no image assets needed).
/// Each icon is a signed distance shape in a [-1, 1] box, rendered with a soft edge so it stays smooth.
/// Tint them with RawImage.color.
/// </summary>
public static class HudIcons
{
    // Battery geometry, shared with XrealHud so the fill bar lines up with the outline.
    // Units: half the texture height = 1. The texture is twice as wide as it is high.
    public const float BatteryBodyCenterX = -0.15f;
    public const float BatteryInnerHalfWidth = 1.42f;
    public const float BatteryInnerHalfHeight = 0.56f;
    private const float BatteryBodyHalfWidth = 1.65f;
    private const float BatteryBodyHalfHeight = 0.78f;

    private static Texture2D speaker, mic, hand, camera, slash, dot, battery;

    public static Texture2D Speaker => speaker ? speaker : speaker = Make("Speaker", 128, 128, SpeakerShape);
    public static Texture2D Mic => mic ? mic : mic = Make("Mic", 128, 128, MicShape);
    public static Texture2D Hand => hand ? hand : hand = Make("Hand", 128, 128, HandShape);
    public static Texture2D Camera => camera ? camera : camera = Make("Camera", 128, 128, CameraShape);
    public static Texture2D Slash => slash ? slash : slash = Make("Slash", 128, 128, SlashShape);
    public static Texture2D Dot => dot ? dot : dot = Make("Dot", 64, 64, p => p.magnitude - 0.8f);
    public static Texture2D Battery => battery ? battery : battery = Make("Battery", 256, 128, BatteryShape);

    // ---------------------------------------------------------------- shapes

    private static float SpeakerShape(Vector2 p)
    {
        p.x -= 0.11f; // center the drawing
        float body = Box(p, new Vector2(-0.58f, 0f), new Vector2(0.14f, 0.2f), 0.04f);

        // Cone: widens from the body (half height 0.2) to the front (half height 0.5)
        const float k = 0.3f / 0.36f;
        float cone = Mathf.Max(Mathf.Max(-0.48f - p.x, p.x + 0.12f),
            (Mathf.Abs(p.y) - 0.2f - k * (p.x + 0.48f)) / Mathf.Sqrt(1f + k * k)) - 0.02f;

        // Two sound waves, cut to a wedge in front of the cone
        var c = new Vector2(-0.12f, 0f);
        float wedge = (Mathf.Abs(p.y) - 0.85f * (p.x - c.x)) / Mathf.Sqrt(1f + 0.85f * 0.85f);
        float wave1 = Mathf.Max(Ring(p, c, 0.32f, 0.09f), wedge);
        float wave2 = Mathf.Max(Ring(p, c, 0.58f, 0.09f), wedge);

        return Mathf.Min(Mathf.Min(body, cone), Mathf.Min(wave1, wave2));
    }

    private static float MicShape(Vector2 p)
    {
        p.y += 0.06f;
        float head = Segment(p, new Vector2(0f, 0.18f), new Vector2(0f, 0.5f), 0.22f);
        float cradle = Mathf.Max(Ring(p, new Vector2(0f, 0.25f), 0.38f, 0.09f), p.y - 0.25f); // lower half only
        float stem = Segment(p, new Vector2(0f, -0.13f), new Vector2(0f, -0.5f), 0.045f);
        float stand = Segment(p, new Vector2(-0.24f, -0.55f), new Vector2(0.24f, -0.55f), 0.045f);
        return Mathf.Min(Mathf.Min(head, cradle), Mathf.Min(stem, stand));
    }

    private static float HandShape(Vector2 p)
    {
        p.x -= 0.16f;
        p.y += 0.035f;
        float d = Box(p, new Vector2(0.02f, -0.3f), new Vector2(0.36f, 0.34f), 0.16f); // palm

        float[] fingerX = { -0.25f, -0.08f, 0.09f, 0.26f };
        float[] fingerTip = { 0.48f, 0.64f, 0.6f, 0.44f };
        for (int i = 0; i < 4; i++)
            d = Mathf.Min(d, Segment(p, new Vector2(fingerX[i], -0.1f), new Vector2(fingerX[i], fingerTip[i]), 0.068f));

        float thumb = Segment(p, new Vector2(-0.3f, -0.35f), new Vector2(-0.62f, 0.02f), 0.085f);
        return Mathf.Min(d, thumb);
    }

    private static float CameraShape(Vector2 p)
    {
        p.y += 0.04f;
        float body = Box(p, new Vector2(0f, -0.08f), new Vector2(0.72f, 0.45f), 0.12f);
        float bump = Box(p, new Vector2(-0.25f, 0.42f), new Vector2(0.22f, 0.1f), 0.05f); // viewfinder
        float lensDistance = (p - new Vector2(0f, -0.08f)).magnitude;
        float withHole = Mathf.Max(Mathf.Min(body, bump), -(lensDistance - 0.3f)); // ring around the lens
        return Mathf.Min(withHole, lensDistance - 0.17f);                           // the lens itself
    }

    private static float SlashShape(Vector2 p) =>
        Segment(p, new Vector2(-0.75f, 0.75f), new Vector2(0.75f, -0.75f), 0.07f);

    private static float BatteryShape(Vector2 p)
    {
        float body = Box(p, new Vector2(BatteryBodyCenterX, 0f),
            new Vector2(BatteryBodyHalfWidth, BatteryBodyHalfHeight), 0.18f);
        float outline = Mathf.Abs(body) - 0.05f;
        float nub = Box(p, new Vector2(1.67f, 0f), new Vector2(0.13f, 0.3f), 0.06f);
        return Mathf.Min(outline, nub);
    }

    // ---------------------------------------------------------------- distance functions

    private static float Box(Vector2 p, Vector2 center, Vector2 half, float radius)
    {
        float qx = Mathf.Abs(p.x - center.x) - half.x + radius;
        float qy = Mathf.Abs(p.y - center.y) - half.y + radius;
        return new Vector2(Mathf.Max(qx, 0f), Mathf.Max(qy, 0f)).magnitude + Mathf.Min(Mathf.Max(qx, qy), 0f) - radius;
    }

    private static float Segment(Vector2 p, Vector2 a, Vector2 b, float radius)
    {
        Vector2 pa = p - a, ba = b - a;
        float h = Mathf.Clamp01(Vector2.Dot(pa, ba) / Vector2.Dot(ba, ba));
        return (pa - ba * h).magnitude - radius;
    }

    private static float Ring(Vector2 p, Vector2 center, float radius, float width) =>
        Mathf.Abs((p - center).magnitude - radius) - width * 0.5f;

    // ---------------------------------------------------------------- rendering

    private static Texture2D Make(string name, int width, int height, Func<Vector2, float> shape)
    {
        var pixels = new Color32[width * height];
        float pixel = 2f / height;
        float halfWidth = (float)width / height;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var p = new Vector2((x + 0.5f) * pixel - halfWidth, (y + 0.5f) * pixel - 1f);
                float alpha = Mathf.Clamp01(0.5f - shape(p) / pixel);
                pixels[y * width + x] = new Color32(255, 255, 255, (byte)(alpha * 255f));
            }
        }

        var tex = new Texture2D(width, height, TextureFormat.RGBA32, true)
        {
            name = "HudIcon " + name,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Trilinear,
        };
        tex.SetPixels32(pixels);
        tex.Apply(true, true);
        return tex;
    }
}
