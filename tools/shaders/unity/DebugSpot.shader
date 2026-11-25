// Lights test scene, debugging: the translated Sprites/Diffuse ForwardAdd SPOT program (resources.assets
// 449, no keywords), with its intermediate values written out as colour instead of the light. _Mode picks:
//   0: R cookie (_LightTexture0.w), G falloff (_LightTextureB0.x), B light-space z > 0
//   1: R, G the cookie coordinate (xy / w + 0.5), B 1 / w * 0.1
//   2: R N.L, G, B the world position (frac of x / 4, y / 4)
//   3: R, G, B _LightMatrix0 rows 0-2 . worldPos, scaled by 0.1 + 0.5
//   4: the program's own result (the light it adds)
//   5: _LightColor0 * 0.1
//   6: the vertex colour times _Color (TEXCOORD3)
//   7: _MainTex
Shader "Test/Debug Spot"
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
			#pragma multi_compile DIRECTIONAL DIRECTIONAL_COOKIE POINT POINT_COOKIE SPOT
			float4 _Color;
			float4 _LightColor0;
			float4x4 _LightMatrix0;
			sampler2D _LightTextureB0;
			sampler2D _MainTex;
			float4 _MainTex_ST;
			float _Mode;
			#if defined(SPOT)
			sampler2D _LightTexture0;
			#endif
			struct mrb_appdata {
				float4 color0 : COLOR;
				float4 normal0 : NORMAL;
				float4 position : POSITION;
				float4 texcoord0 : TEXCOORD0;
			};
			struct mrb_v2f {
				float4 position : SV_POSITION;
				float4 texcoord0 : TEXCOORD0;
				float4 texcoord1 : TEXCOORD1;
				float4 texcoord2 : TEXCOORD2;
				float4 texcoord3 : TEXCOORD3;
			};
			mrb_v2f vert(mrb_appdata i)
			{
				mrb_v2f o;
				o.position = 0; o.texcoord0 = 0; o.texcoord1 = 0; o.texcoord2 = 0; o.texcoord3 = 0;
				float4 c10 = _Color;
				float4x4 m0 = glstate_matrix_mvp;
				float4 c11 = _MainTex_ST;
				float4x4 m1 = _Object2World;
				float4x4 m2 = _World2Object;
				float4 r0 = 0;
				o.texcoord3 = i.color0 * c10;
				o.position.x = dot(m0[0], i.position);
				o.position.y = dot(m0[1], i.position);
				o.position.z = dot(m0[2], i.position);
				o.position.w = dot(m0[3], i.position);
				o.texcoord0.xy = i.texcoord0.xy * c11.xy + c11.zw;
				o.texcoord2.x = dot(m1[0], i.position);
				o.texcoord2.y = dot(m1[1], i.position);
				o.texcoord2.z = dot(m1[2], i.position);
				r0.xyz = i.normal0.yyy * m2[1].xyz;
				r0.xyz = m2[0].xyz * i.normal0.xxx + r0.xyz;
				r0.xyz = m2[2].xyz * i.normal0.zzz + r0.xyz;
				r0.w = dot(r0.xyz, r0.xyz);
				r0.w = rsqrt(abs(r0.w));
				o.texcoord1.xyz = r0.www * r0.xyz;
				return o;
			}
			float4 frag(mrb_v2f i) : SV_Target
			{
			#if defined(SPOT)
				const float4 c6 = float4(1.0, 0.5, 0.0, 0.0);
				float4x4 m0 = _LightMatrix0;
				float4 r0 = 0, r1 = 0, r2 = 0, r3 = 0;
				r0.xyz = i.texcoord2.xyz;
				r0.w = c6.x;
				r1.x = dot(m0[0], r0);
				r1.y = dot(m0[1], r0);
				r1.z = dot(m0[2], r0);
				r1.w = dot(m0[3], r0);
				float4 coord = r1;
				r1.w = 1.0 / r1.w;
				r0.xy = r1.xy * r1.ww + c6.yy;
				float2 cookieUV = r0.xy;
				r1.xy = (dot(r1.xyz, r1.xyz)).xx;
				r0 = tex2D(_LightTexture0, r0.xy);
				r2 = tex2D(_LightTextureB0, r1.xy);
				r3.xyz = -i.texcoord2.xyz + _WorldSpaceLightPos0.xyz;
				r3.xyz = r3.xyz * rsqrt(dot(r3.xyz, r3.xyz));
				float ndotl = max(dot(i.texcoord1.xyz, r3.xyz), 0.0);
				float4 albedo = tex2D(_MainTex, i.texcoord0.xy);
				float4 added = r0.wwww * r2.xxxx * _LightColor0 * (coord.z > 0 ? 1 : 0) * albedo * i.texcoord3 * albedo.w * i.texcoord3.w * ndotl;
				if (_Mode > 6.5)
					return albedo;
				if (_Mode > 5.5)
					return i.texcoord3;
				if (_Mode > 4.5)
					return _LightColor0 * 0.1;
				if (_Mode > 3.5)
					return float4(added.xyz, 1);
				if (_Mode < 0.5)
					return float4(r0.w, r2.x, coord.z > 0 ? 1 : 0, 1);
				if (_Mode < 1.5)
					return float4(frac(cookieUV), saturate(r1.w * 0.1), 1);
				if (_Mode < 2.5)
					return float4(ndotl, frac(i.texcoord2.xy * 0.25), 1);
				return float4(saturate(coord.xyz * 0.1 + 0.5), 1);
			#else
				return float4(0, 0, 0, 1);
			#endif
			}
			ENDCG
		}
	}
}
