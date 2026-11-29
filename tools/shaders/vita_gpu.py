"""The overdraw counting SubShader, the merged Berserk pass and the merged Delirium pass (docs/gpu.md, docs/perf.md),
added to the game's translated Sprites/Default, Hidden/Colorful/LensDistortionBlur and Hidden/Colorful/Wiggle.

The game's own SubShader gets `LOD 300` and stays first, so by default nothing changes. After it, at LOD 100, one
pass that draws every fragment additively with 8/255 in each channel, with no depth test and no culling, tagged
"MrbOverdraw"="1". MrbCompat's PerfGpuOverdraw (-mrb-gpu-overdraw) lowers this shader's maximumLOD to 100 and gives
every renderer a material of it, so a pixel's grey level / 8 counts the draws that covered it. Only the game's copy
(resources.assets path 525, asset Sprites-Default) gets it: a shader the build always holds (the game's materials use
it), so the view needs no new asset and no pipeline change.
"""

import re

NAME, ASSET = 'Sprites/Default', 'Sprites-Default'
GAME_LOD, COUNT_LOD = 300, 100  # COUNT_LOD is PerfGpuOverdraw.CountLod

COUNTING = f'''SubShader {{
 LOD {COUNT_LOD}
 Tags {{ "Queue"="Transparent" "IgnoreProjector"="true" "RenderType"="Transparent" "MrbOverdraw"="1" }}
 Pass {{
  Name "MRB_OVERDRAW"
  ZWrite Off
  ZTest Always
  Cull Off
  Blend One One
  CGPROGRAM
  #pragma vertex mrb_vert
  #pragma fragment mrb_frag
  #pragma target 2.0
  #include "UnityCG.cginc"
  float4 mrb_vert(float4 vertex : POSITION) : SV_POSITION
  {{
      return mul(UNITY_MATRIX_MVP, vertex);
  }}
  float4 mrb_frag() : SV_Target
  {{
      return float4(8.0 / 255.0, 8.0 / 255.0, 8.0 / 255.0, 8.0 / 255.0);
  }}
  ENDCG
 }}
}}
'''


# Berserk's three camera effects as one pass (MrbCompat PerfGpuBerserk, -mrb-gpu-berserk), a SubShader of the game's
# Hidden/Colorful/LensDistortionBlur at LOD 100, chosen with Shader.maximumLOD for the renders it takes over:
# - LensDistortionBlur: the game averages N taps (N = 8, Medium) at uv_k = lerp(0.5, uv, w_k), w_k = (1 + r^2 * k * (D/N
#   + C/N * r)) * Scale, k = 0..N-1; here 3 taps at k = 0, (N-1)/2 and N-1 (MRB_BERSERK_LITE: the middle tap only);
# - GlitchEffect: its displacement map is unset in every scene ("bump": no displacement), so what is left is red and
#   blue from a tap shifted in x, times 1.2, while its filterRadius is positive (_MrbGlitch: x offset, gain, on);
# - ColorCorrectionRamp: each channel through the ramp texture (FxColorRamp), last, as one texture read per channel.
# The game applies glitch, then ramp, then the blur; here the blur's average comes first, then the shift and the ramp.
BERSERK_NAME, BERSERK_ASSET = 'Hidden/Colorful/LensDistortionBlur', 'LensDistortionBlur'
BERSERK_LOD = 100  # PerfGpuBerserk.MergedLod
BERSERK_PROPERTIES = ' _MrbRamp ("", 2D) = "grayscaleRamp" { }' + chr(10) + ' _MrbGlitch ("", Vector) = (0,1,0,0)' + chr(10)

BERSERK = f'''SubShader {{
 LOD {BERSERK_LOD}
 Tags {{ "MrbBerserk"="1" }}
 Pass {{
  Name "MRB_BERSERK"
  ZTest Always
  ZWrite Off
  Cull Off
  CGPROGRAM
  #pragma vertex vert_img
  #pragma fragment mrb_frag
  #pragma target 3.0
  #pragma multi_compile __ MRB_BERSERK_LITE
  #include "UnityCG.cginc"
  sampler2D _MainTex;
  sampler2D _MrbRamp;
  float4 _Params;  // samples, distortion / samples, cubic / samples, scale (LensDistortionBlur's)
  float4 _MrbGlitch;  // x offset, red and blue gain, on (0 or 1)
  half4 mrb_frag(v2f_img i) : SV_Target
  {{
      float2 d = i.uv - 0.5;
      float r2 = dot(d, d);
      float per = _Params.y + _Params.z * sqrt(r2);
      float last = _Params.x - 1.0;
  #if defined(MRB_BERSERK_LITE)
      float wm = (1.0 + r2 * per * (0.5 * last)) * _Params.w;
      float2 um = 0.5 + d * wm;
      half4 c = tex2D(_MainTex, um);
  #else
      float3 w = (1.0 + r2 * per * float3(0.0, 0.5 * last, last)) * _Params.w;
      float2 um = 0.5 + d * w.y;
      half4 c = (tex2D(_MainTex, 0.5 + d * w.x) + tex2D(_MainTex, um) + tex2D(_MainTex, 0.5 + d * w.z)) * (1.0 / 3.0);
  #endif
      half4 s = tex2D(_MainTex, um + float2(_MrbGlitch.x, 0.0));
      c.rb = lerp(c.rb, s.rb * _MrbGlitch.y, _MrbGlitch.z);
      c.r = tex2D(_MrbRamp, c.rr).r;
      c.g = tex2D(_MrbRamp, c.gg).g;
      c.b = tex2D(_MrbRamp, c.bb).b;
      return c;
  }}
  ENDCG
 }}
}}
'''


# Delirium's two camera effects (Levels 5-3 and 8-2) as one pass (MrbCompat PerfGpuDelirium, -mrb-gpu-delirium): a
# third Pass in the game's own SubShader of Hidden/Colorful/Wiggle (the game uses passes 0 and 1, by Wiggle.Mode),
# which PerfGpuDelirium draws with Material.SetPass(2):
# - Wiggle: each pixel samples the frame at uv + a wave offset. The game's Complex mode (pass 1) costs 142 cycles a
#   pixel on the PS Vita (psp2shaderperf): eight sines and cosines, then a dependent texture read. The offset is a
#   smooth function of uv (about two waves across the screen at Frequency 12), so here it is computed at the vertices
#   of a grid that PerfGpuDelirium draws over the screen, and the fragment reads the interpolated uv: one plain texture
#   read. MRB_DELIRIUM_PIXEL computes it per pixel instead, as the game does (for comparing). MRB_WIGGLE_SIMPLE is the
#   game's Simple mode (pass 0). The formulas are the game's passes, read from their assembly.
# - Grayscale: the luminance dot product, mixed in by Amount (0 when the effect is off). Alpha stays, as in the game.
# - BrightnessContrastGamma (MRB_DELIRIUM_BCG), when the GAMMA option isn't 100: it comes after the other two on every
#   camera, so it is applied last, as the game's pass computes it (alpha included).
# Moving pixels commutes with changing each pixel's colour, so the wiggle's place among them doesn't matter.
# MRB_DELIRIUM_VERTEX takes everything from the vertices instead of the material: the grid's texture coordinates are
# already moved by the wave (computed on the CPU), the colour holds the grayscale weights and amount, and texture
# coordinates 1 and 2 hold BrightnessContrastGamma's settings.
DELIRIUM_NAME, DELIRIUM_ASSET = 'Hidden/Colorful/Wiggle', 'Wiggle'
DELIRIUM_PASS = 2  # PerfGpuDelirium.Pass
DELIRIUM_PROPERTIES = (' _MrbGray ("", Vector) = (0.299,0.587,0.114,0)' + chr(10) + ' _MrbBCG ("", Vector) = (1,1,1,0)' + chr(10) +
                       ' _MrbCoeffs ("", Vector) = (0.5,0.5,0.5,0)' + chr(10))

DELIRIUM = ''' Pass {
  Name "MRB_DELIRIUM"
  ZTest Always
  ZWrite Off
  Cull Off
  CGPROGRAM
  #pragma vertex mrb_vert
  #pragma fragment mrb_frag
  #pragma target 3.0
  #pragma multi_compile __ MRB_WIGGLE_SIMPLE
  #pragma multi_compile __ MRB_DELIRIUM_PIXEL MRB_DELIRIUM_VERTEX
  #pragma multi_compile __ MRB_DELIRIUM_BCG
  #include "UnityCG.cginc"
  sampler2D _MainTex;
  float4 _Params;  // Wiggle's: frequency, amplitude, timer (times 0.1 in Complex mode)
  float4 _MrbGray;  // Grayscale's luminance weights (rgb) and amount (a; 0 while it is off)
  float4 _MrbBCG;  // BrightnessContrastGamma's _BCG: (brightness + 100) / 100, (contrast + 100) / 100, 1 / gamma
  float4 _MrbCoeffs;  // and its _Coeffs (ContrastCoeff)
  struct mrb_appdata
  {
      float4 vertex : POSITION;
      float2 texcoord : TEXCOORD0;
      float4 color : COLOR;
      float3 bcg : TEXCOORD1;
      float3 coeffs : TEXCOORD2;
  };
  struct mrb_v2f
  {
      float4 pos : SV_POSITION;
      float2 uv : TEXCOORD0;
      half4 gray : TEXCOORD1;
      half3 bcg : TEXCOORD2;
      half3 coeffs : TEXCOORD3;
  };
  float2 mrb_wiggle(float2 uv)
  {
      float f = _Params.x;
      float a = _Params.y;
      float t = _Params.z;
  #if defined(MRB_WIGGLE_SIMPLE)
      return float2(uv.x + sin(uv.x * f + t) * a, uv.y + cos(uv.y * f + t) * a - a);
  #else
      float2 p = uv + t;
      float2 g = p * f;
      float2 w1 = cos(float2(cos(g.y) * cos(f * p.x - g.y), sin(g.y) * sin(g.y + g.x)));
      float2 q = p + 1.0;
      float2 h = q * f;
      float2 w2 = cos(float2(cos(h.y) * cos(f * q.x - h.y), sin(h.y) * sin(h.y + h.x)));
      return uv + a * (w1 - w2);
  #endif
  }
  mrb_v2f mrb_vert(mrb_appdata v)
  {
      mrb_v2f o;
      o.pos = mul(UNITY_MATRIX_MVP, v.vertex);
  #if defined(MRB_DELIRIUM_VERTEX)
      o.uv = v.texcoord;
      o.gray = v.color;
      o.bcg = v.bcg;
      o.coeffs = v.coeffs;
  #else
  #if defined(MRB_DELIRIUM_PIXEL)
      o.uv = v.texcoord;
  #else
      o.uv = mrb_wiggle(v.texcoord);
  #endif
      o.gray = _MrbGray;
      o.bcg = _MrbBCG.xyz;
      o.coeffs = _MrbCoeffs.xyz;
  #endif
      return o;
  }
  half4 mrb_frag(mrb_v2f i) : SV_Target
  {
  #if defined(MRB_DELIRIUM_PIXEL)
      half4 c = tex2D(_MainTex, mrb_wiggle(i.uv));
  #else
      half4 c = tex2D(_MainTex, i.uv);
  #endif
      half l = dot(c.rgb, i.gray.rgb);
      c.rgb = lerp(c.rgb, half3(l, l, l), i.gray.a);
  #if defined(MRB_DELIRIUM_BCG)
      half4 b = c * i.bcg.x - half4(i.coeffs, c.a);
      c.a = saturate(b.a * i.bcg.y + c.a);
      c.rgb = saturate(b.rgb * i.bcg.y + i.coeffs);
      c = pow(c, i.bcg.z);
  #endif
      return c;
  }
  ENDCG
 }
'''


def add_subshaders(name, asset, source):
    """source with the counting SubShader (the game's Sprites/Default), the Berserk SubShader (LensDistortionBlur) or
    the Delirium SubShader (Wiggle); otherwise source unchanged."""
    if name == BERSERK_NAME and asset == BERSERK_ASSET:
        return add_after_game(name, source, BERSERK, properties=BERSERK_PROPERTIES)
    if name == DELIRIUM_NAME and asset == DELIRIUM_ASSET:
        return add_pass_to_game(name, source, DELIRIUM, properties=DELIRIUM_PROPERTIES)
    if name != NAME or asset != ASSET:
        return source
    return add_after_game(name, source, COUNTING)


def add_after_game(name, source, extra, properties=''):
    """The game's single SubShader pinned at LOD 300, extra after it, and extra properties (if any) added."""
    if properties:
        at = source.index('Properties {\n') + len('Properties {\n')
        source = source[:at] + properties + source[at:]
    first = re.search(r'^SubShader \{ *\n', source, re.M)
    if not first or source.count('\nSubShader {') != 1:
        raise ValueError(f'{name}: expected one SubShader')
    source = source[: first.end()] + f' LOD {GAME_LOD}\n' + source[first.end() :]
    fallback = source.rfind('\nFallback ')
    end = fallback if fallback >= 0 else source.rstrip().rindex('}')
    if fallback >= 0:
        return source[: end + 1] + extra + source[end + 1 :]
    return source[:end] + extra + source[end:]


def add_pass_to_game(name, source, extra, properties=''):
    """extra (a Pass) added at the end of the game's single SubShader, after its own passes, and extra properties (if
    any) added."""
    if properties:
        at = source.index('Properties {\n') + len('Properties {\n')
        source = source[:at] + properties + source[at:]
    if source.count('\nSubShader {') != 1:
        raise ValueError(f'{name}: expected one SubShader')
    fallback = source.rfind('\nFallback ')
    # The SubShader's closing brace: the last line "}" before the Fallback (or before the shader's own closing brace).
    end = source.rindex('\n}', 0, fallback if fallback >= 0 else source.rstrip().rindex('\n}'))
    return source[: end + 1] + extra + source[end + 1 :]


