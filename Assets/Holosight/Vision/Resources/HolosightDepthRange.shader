Shader "Hidden/Holosight/DepthRange"
{
    Properties
    {
        _MainTex ("Depth Texture", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float4 _CustomZParams; // z, w such that eyeZ = 1.0 / (z * raw + w)
            float2 _TanHalfFov;    // (tanHalfH, tanHalfV)
            float _FarLimit;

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
                o.uv = v.uv;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float2 uv = i.uv;
                float raw = tex2D(_MainTex, uv).r;
                float denom = _CustomZParams.z * raw + _CustomZParams.w;
                if (denom <= 1e-6)
                {
                    return fixed4(1.0, 1.0, 0.0, 1.0);
                }

                float eyeZ = 1.0 / denom;
                if (eyeZ <= 0.0 || eyeZ >= _FarLimit)
                {
                    return fixed4(1.0, 1.0, 0.0, 1.0);
                }

                float2 ndc = uv * 2.0 - 1.0;
                float rangeM = eyeZ * sqrt(1.0 + ndc.x * ndc.x * _TanHalfFov.x * _TanHalfFov.x + ndc.y * ndc.y * _TanHalfFov.y * _TanHalfFov.y);
                if (rangeM <= 0.0 || rangeM >= 6.5534)
                {
                    return fixed4(1.0, 1.0, 0.0, 1.0);
                }

                uint mm10 = (uint)clamp(round(rangeM * 10000.0), 0.0, 65534.0);
                float hi = (float)(mm10 >> 8) / 255.0;
                float lo = (float)(mm10 & 255u) / 255.0;
                return fixed4(hi, lo, 0.0, 1.0);
            }
            ENDCG
        }
    }
}
