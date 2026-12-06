// Unlit, double-sided shader for the tunnel: a dark plate texture plus a glow texture
// whose colour is set from script (this is what makes the grid change colour).
//
// - No keywords and no lighting, so nothing can be stripped from a phone build and it is cheap on mobile.
// - Cull Off = both sides of the walls are drawn.
// - Written with the classic CG syntax, which works in the built-in pipeline and in URP.
//
// Setup: put this file anywhere in your Assets folder and assign it to "Grid Shader" on the Tunnel Generator.
// (Assigning it in the inspector is what guarantees it ends up in the build.)

Shader "Custom/TunnelGrid"
{
    Properties
    {
        _MainTex ("Plate texture", 2D) = "black" {}
        _GlowTex ("Glow texture (grey = line brightness)", 2D) = "black" {}
        _GlowColor ("Glow colour (HDR)", Color) = (0, 0.9, 1, 1)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }

        Cull Off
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
            half4 _GlowColor;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                half3 plate = tex2D(_MainTex, i.uv).rgb;
                half3 glow = tex2D(_GlowTex, i.uv).rgb * _GlowColor.rgb;
                return half4(plate + glow, 1);
            }
            ENDCG
        }
    }

    Fallback Off
}
