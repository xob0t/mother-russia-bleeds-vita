// Lights test scene, debugging: Test/Debug Spot's values computed the way Unity's own source does it
// (mul() with the matrices, AutoLight.cginc's declarations), to compare with the translated program.
Shader "Test/Debug Spot Unity"
{
	Properties
	{
		[PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {}
		_Color ("Tint", Color) = (1,1,1,1)
		_Mode ("Mode", Float) = 0
	}
	SubShader
	{
		Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" }
		Cull Off ZWrite Off
		Pass
		{
			Tags { "LightMode"="ForwardBase" }
			Blend One Zero
			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			float4 vert(float4 position : POSITION) : SV_POSITION { return mul(UNITY_MATRIX_MVP, position); }
			float4 frag() : SV_Target { return float4(0, 0, 0, 1); }
			ENDCG
		}
		Pass
		{
			Tags { "LightMode"="ForwardAdd" }
			Blend One One
			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma multi_compile_fwdadd
			#include "UnityCG.cginc"
			#include "AutoLight.cginc"
			#include "UnityLightingCommon.cginc"
			float _Mode;
			float4 _Color;
			sampler2D _MainTex;
			struct v2f {
				float4 pos : SV_POSITION;
				float3 world : TEXCOORD0;
				float3 normal : TEXCOORD1;
				float2 uv : TEXCOORD2;
				float4 color : TEXCOORD3;
			};
			v2f vert(appdata_full v)
			{
				v2f o;
				o.pos = mul(UNITY_MATRIX_MVP, v.vertex);
				o.world = mul(_Object2World, v.vertex).xyz;
				o.normal = UnityObjectToWorldNormal(v.normal);
				o.uv = v.texcoord.xy;
				o.color = v.color * _Color;
				return o;
			}
			float4 frag(v2f i) : SV_Target
			{
			#if defined(SPOT)
				float4 coord = mul(_LightMatrix0, float4(i.world, 1));
				float cookie = tex2D(_LightTexture0, coord.xy / coord.w + 0.5).w;
				float fall = tex2D(_LightTextureB0, dot(coord.xyz, coord.xyz).rr).UNITY_ATTEN_CHANNEL;
				float3 l = normalize(_WorldSpaceLightPos0.xyz - i.world);
				float ndotl = max(dot(normalize(i.normal), l), 0);
				float4 albedo = tex2D(_MainTex, i.uv);
				float4 added = cookie * fall * (coord.z > 0 ? 1 : 0) * _LightColor0 * albedo * i.color * albedo.w * i.color.w * ndotl;
				if (_Mode > 6.5)
					return albedo;
				if (_Mode > 5.5)
					return i.color;
				if (_Mode > 4.5)
					return _LightColor0 * 0.1;
				if (_Mode > 3.5)
					return float4(added.xyz, 1);
				if (_Mode < 0.5)
					return float4(cookie, fall, coord.z > 0 ? 1 : 0, 1);
				if (_Mode < 1.5)
					return float4(frac(coord.xy / coord.w + 0.5), saturate(1 / coord.w * 0.1), 1);
				if (_Mode < 2.5)
					return float4(ndotl, frac(i.world.xy * 0.25), 1);
				return float4(saturate(coord.xyz * 0.1 + 0.5), 1);
			#else
				return float4(0, 0, 0, 1);
			#endif
			}
			ENDCG
		}
	}
}
