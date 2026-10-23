// Converts the XREAL Eye YUV_420_888 planes (Y, U, V as alpha textures) into an RGB image
// for MediaPipe. Same math and channel order as XREAL's YUVTransRGB sample shader, but
// without the gamma->linear step, so the bytes written are plain sRGB values.
// Lives in a Resources folder so it is always included in builds (found via Shader.Find).
Shader "Hidden/EyeYuvToRgb"
{
    Properties
    {
        _MainTex ("Y", 2D) = "black" {}
        _UTex ("U", 2D) = "black" {}
        _VTex ("V", 2D) = "black" {}
        _FlipY ("Flip Y", Float) = 1
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            sampler2D _UTex;
            sampler2D _VTex;
            float _FlipY;

            float4 frag (v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                if (_FlipY > 0.5) uv.y = 1.0 - uv.y;

                float y = tex2D(_MainTex, uv).a;
                float u = tex2D(_UTex, uv).a;
                float v = tex2D(_VTex, uv).a;

                float r = y + 1.4022 * v - 0.7011;
                float g = y - 0.3456 * u - 0.7145 * v + 0.53005;
                float b = y + 1.771 * u - 0.8855;

                // Channel order matches XREAL's sample shader (which displays correctly)
                return saturate(float4(b, g, r, 1));
            }
            ENDCG
        }
    }
}
