// Unlit neon shader for the obstacle cubes: a body texture tinted with the cube colour, plus a glow
// texture (bright edge lines) whose colour is set from script.
//
// - No keywords and no scene lighting, so nothing can be stripped from a phone build and it is cheap on mobile.
// - A small fixed "light" in the cube's own space shades the faces differently (top brightest),
//   so the cubes still read as 3D even though they are unlit.
// - Written with the classic CG syntax, which works in the built-in pipeline and in URP.
//
// Setup: put this file anywhere in your Assets folder and assign it to "Obstacle Shader" on the Obstacle Spawner.
// (Assigning it in the inspector is what guarantees it ends up in the build.)

Shader "Custom/ObstacleGlow"
{
    Properties
    {
        _MainTex ("Body texture", 2D) = "white" {}
        _GlowTex ("Glow texture (grey = edge brightness)", 2D) = "black" {}
        _Color ("Body colour", Color) = (1, 1, 1, 1)
        _GlowColor ("Glow colour (HDR)", Color) = (1, 1, 1, 1)
        _ShadeAmount ("Face shading", Range(0, 1)) = 0.35
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }

        Cull Back
        ZWrite On

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _GlowTex;
            half4 _Color;
            half4 _GlowColor;
            half _ShadeAmount;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half shade : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);

                // fixed light in the cube's own space: top faces brightest, the face you fly toward fairly bright
                half3 lightDir = normalize(half3(0.35, 0.8, -0.5));
                half ndl = dot(normalize(v.normal), lightDir) * 0.5 + 0.5;
                o.shade = lerp(1.0 - _ShadeAmount, 1.0, ndl);
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                half3 body = tex2D(_MainTex, i.uv).rgb * _Color.rgb * i.shade;
                half3 glow = tex2D(_GlowTex, i.uv).rgb * _GlowColor.rgb;
                return half4(body + glow, 1);
            }
            ENDCG
        }
    }

    Fallback Off
}
