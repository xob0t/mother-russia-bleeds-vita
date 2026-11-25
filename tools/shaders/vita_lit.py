"""The PS Vita's cheaper lit-sprite SubShaders (docs/lighting.md), added to the translated lit sprite shaders.

The game's own SubShader (the translation) gets `LOD 300` and stays first, so by default nothing changes. After it:
- LOD 250, Pixel-Tint - Diffuse only: the same passes as a Unity 5.3 surface shader, with a cheaper colour
  replacement (vita/TintSurface.cginc). MrbCompat's PerfLights picks it with -mrb-lit tint.
- LOD 200: one pass, LightMode Vertex, up to 4 point or spot lights per pixel and the rest per vertex
  (vita/MrbLit.cginc). -mrb-lit onepass picks it; -mrb-lit vertex too, with the global keyword MRB_LIT_PIXEL0
  (every light per vertex).
PerfLights sets Shader.maximumLOD on these shaders to choose. The include files are inlined, so each .shader
stands alone (the pipeline copies only .shader files).
"""

import re
from pathlib import Path

HERE = Path(__file__).resolve().parent / 'vita'
TAGS = (
    'Tags { "Queue"="Transparent" "IgnoreProjector"="true" "RenderType"="Transparent" "PreviewType"="Plane" '
    '"CanUseSpriteAtlas"="true" }'
)
# shader name -> defines for its one-pass program. NegativeShader is an asset named Sprites/Diffuse whose albedo
# is 1 - texture * tint; it is matched by asset name.
SHADERS = {'Sprites/Diffuse': [], 'Sprites/Pixel-Tint - Diffuse': ['MRB_TINT']}
NEGATIVE_ASSET = 'NegativeShader'
GAME_LOD, TINT_LOD, ONEPASS_LOD = 300, 250, 200


def inline(name):
    return (HERE / name).read_text(encoding='utf-8').rstrip('\n')


def onepass(defines):
    lines = [
        'SubShader {',
        f' LOD {ONEPASS_LOD}',
        f' {TAGS}',
        ' Pass {',
        '  Name "MRB_ONEPASS"',
        '  Tags { "LightMode"="Vertex" }',
        '  ZWrite Off',
        '  Cull Off',
        '  Blend One OneMinusSrcAlpha',
        '  CGPROGRAM',
        '  #pragma vertex mrb_vert',
        '  #pragma fragment mrb_frag',
        '  #pragma target 3.0',
        # Ten varyings and a colour: more than Direct3D 9's ps_3_0 takes. Only the PS Vita uses this SubShader.
        '  #pragma exclude_renderers d3d9',
        '  #pragma multi_compile __ PIXELSNAP_ON',
        '  #pragma multi_compile __ MRB_LIT_PIXEL0 MRB_LIT_LIST MRB_LIT_LIST8',
        *[f'  #define {d} 1' for d in defines],
        '  #include "UnityCG.cginc"',
        inline('MrbLit.cginc'),
        '  ENDCG',
        ' }',
        '}',
    ]
    return '\n'.join(lines) + '\n'


def tint_surface():
    lines = [
        'SubShader {',
        f' LOD {TINT_LOD}',
        f' {TAGS}',
        ' Cull Off',
        ' Lighting Off',
        ' ZWrite Off',
        ' Blend One OneMinusSrcAlpha',
        ' CGPROGRAM',
        ' #pragma surface surf Lambert vertex:vert nofog keepalpha noshadow nolightmap nodynlightmap nodirlightmap '
        'exclude_path:deferred exclude_path:prepass',
        ' #pragma target 3.0',
        ' #pragma multi_compile __ PIXELSNAP_ON',
        inline('TintSurface.cginc'),
        ' ENDCG',
        '}',
    ]
    return '\n'.join(lines) + '\n'


def add_subshaders(name, asset, source):
    """source with the Vita SubShaders, if the shader is a lit sprite shader; otherwise source unchanged."""
    if name not in SHADERS:
        return source
    defines = SHADERS[name] + (['MRB_NEGATIVE'] if asset == NEGATIVE_ASSET else [])
    first = re.search(r'^SubShader \{ *\n', source, re.M)
    if not first or source.count('\nSubShader {') != 1:
        raise ValueError(f'{name}: expected one SubShader')
    extra = (tint_surface() if 'MRB_TINT' in defines else '') + onepass(defines)
    source = source[: first.end()] + f' LOD {GAME_LOD}\n' + source[first.end() :]
    fallback = source.rindex('\nFallback ')
    return source[: fallback + 1] + extra + source[fallback + 1 :]
