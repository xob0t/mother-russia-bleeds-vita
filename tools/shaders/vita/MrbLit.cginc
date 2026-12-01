// MRB one-pass lit sprites (docs/lighting.md). translate.py inlines this file into the Vita SubShaders of
// Sprites/Diffuse and Sprites/Pixel-Tint - Diffuse, so the project needs no include file.
//
// The pass is a LightMode "Vertex" pass. Forward rendering draws a shader without forward passes with its
// Vertex pass, once, and gives it up to 8 of the lights that reach the object (Unity's per-object choice:
// range, culling mask, importance order), Important ones included, in view space, spots with their
// direction and cone (unity_LightPosition, unity_LightColor, unity_LightAtten, unity_SpotDirection,
// unity_VertexLightParams.x = how many). Point and spot lights among the first MRB_PIXEL_LIGHTS are evaluated
// per pixel, the rest per vertex (directional lights are exact per vertex on a flat sprite). One draw per
// sprite, no add passes.
//
// Each light follows Unity's per-pixel forward lights rather than its vertex lights:
//   distance: the attenuation texture's curve, 1 / (1 + 25 d^2/r^2), faded to 0 between 0.8 r and r;
//   spot cone: a fit to Unity's default spot cookie (mrb_cone_constants);
//   Lambert N.L, colour * intensity as _LightColor0.
// Ambient: UNITY_LIGHTMODEL_AMBIENT (flat ambient in this game's scenes).
//
// Cost on the PS Vita: psp2cgc runs float math one lane at a time but half math four lanes at once, and it
// doesn't hoist conditional uniform work out of the pixel program. So the vertex shader prepares everything
// per light, one light per lane of half4 varyings, and the pixel shader only does 4-wide half math on them
// (tools/shaders/vita_perf.py measures it). Per lane:
//   d     the vector to the light, in a frame whose third axis is the normal (so N.d is its third component),
//         scaled by 5 / range: |d|^2 is then 25 d^2 / range^2, what the distance curve takes, and N.L and the
//         cone's cosine are ratios, which the scale leaves alone. Linear in position, so exact when interpolated
//         over a flat sprite (the normal is constant over it);
//   axis  the spot axis . d, scaled by sqrt(cone scale) (mrb_cone_constants), with the cone's offset.
// Lane i is Unity's light i (most important first); the colours come from unity_LightColor. A lane whose light
// is directional or missing has d = 0, so it adds nothing. (Moving the four most important point and spot
// lights into the lanes, with their colours as three more varyings, rendered wrong in Vita3K: past seven
// TEXCOORDs it dropped or mixed varyings. docs/lighting.md.)

// MRB_LIT_LIST / MRB_LIT_LIST8 (-mrb-lit list, list8): the point and spot lights come from MrbCompat
// (PerfLightList.cs) instead of Unity's per-object choice: for each visible lit sprite, every frame, the 4 (8)
// lights that reach its bounds most, ranked with their range, cone, intensity and culling mask, in a
// MaterialPropertyBlock already laid out one light per lane in view space, with the cone and distance constants
// precomputed. The pixel shader reads them as they are (no gathering). The sprite's directional lights (up to 2)
// come from there too, per vertex: Unity's Vertex pass holds 8 lights per object, and with 8 Important point
// lights around a sprite the directional world light wasn't among them. Unity gives only the ambient.
#if defined(MRB_LIT_LIST) || defined(MRB_LIT_LIST8)
#define MRB_LIST 1
#define MRB_PIXEL_LIGHTS 0
#elif defined(MRB_LIT_PIXEL0)
#define MRB_PIXEL_LIGHTS 0
#else
#define MRB_PIXEL_LIGHTS 4
#define MRB_LANES half4
#endif

int4 unity_VertexLightParams;
// -mrb-lit-far (PerfLights.cs): onepass evaluates point and spot lights whose 25 / range^2 is under this per vertex
// instead of per pixel (lights reaching far change little across a sprite). 0 (unset): every one per pixel.
float _MrbFarK;
sampler2D _MainTex;
float4 _MainTex_ST;
fixed4 _Color;

struct mrb_appdata {
    float4 vertex : POSITION;
    float3 normal : NORMAL;
    float4 color : COLOR;
    float2 texcoord : TEXCOORD0;
};

struct mrb_v2f {
    float4 pos : SV_POSITION;
    half4 color : COLOR;
    float2 uv : TEXCOORD0;
    half4 light : TEXCOORD1;  // rgb: ambient, directional lights and the per-vertex lights; a: per-pixel lights
#if MRB_PIXEL_LIGHTS > 0
    MRB_LANES dx : TEXCOORD2;  // d (see above), one light per lane; a lane without a light has d = (0, 0, 1)
    MRB_LANES dy : TEXCOORD3;
    MRB_LANES dn : TEXCOORD4;  // the normal's component
    MRB_LANES axis : TEXCOORD5;
    MRB_LANES cone_offset : TEXCOORD6;
#endif
#if defined(MRB_LIST)
    float3 viewpos : TEXCOORD2;
    half3 viewnormal : TEXCOORD3;
#endif
};

// Unity's default spot cookie ("Soft", 128x128 in unity default resources) by its tan-space radius r (r = 1 at
// the cone's edge): 1 out to about r = 0.65, then down to 0 at r = 1. Here a smoothstep over cos^2 of the angle
// to the axis, t = saturate(cos^2 * scale + offset), from the edge (cos^2 = c^2, c = cos(spot angle / 2) =
// atten.x) to an inner radius r_in = 0.6 + 0.0007 * angle (cos^2 = c^2 / (c^2 + r_in^2 (1 - c^2))). Fitted to the
// cookie's radial profile: within 0.05 for 20-120 degree spots, 0.08 at 170. Lights that aren't spots
// (atten.x = -1): scale 0, offset 1, so the cone is 1.
float2 mrb_cone_constants(float c)
{
    float edge = c * c;
    float r_in = 0.6 + 0.0007 * 114.59156 * acos(saturate(c));
    float inner = edge / (edge + r_in * r_in * (1.0 - edge));
    float scale = 1.0 / max(inner - edge, 1e-4);
    // No vector ?: here: Vita3K got those wrong (docs/shaders.md); a blend by a 0/1 factor instead.
    float spot = step(1e-6, c);
    return float2(scale * spot, 1.0 - spot * (1.0 + edge * scale));
}

float mrb_cone(float cos2, float2 constants)
{
    float t = saturate(cos2 * constants.x + constants.y);
    return t * t * (3.0 - 2.0 * t);
}

// Unity's attenuation texture's curve, by k = 25 d^2 / range^2.
float mrb_distance(float k)
{
    return saturate(2.7777778 - k * 0.11111111) / (1.0 + k);
}

// One light's diffuse contribution at a view-space point, in the vertex shader.
float3 mrb_light(int i, float3 viewpos, float3 n)
{
    float4 position = unity_LightPosition[i];
    float4 atten = unity_LightAtten[i];
    float3 toLight = position.xyz - viewpos * position.w;
    float lengthSq = max(dot(toLight, toLight), 1e-6);
    float inverse = rsqrt(lengthSq);
    float rho = max(dot(toLight, unity_SpotDirection[i].xyz), 0.0) * inverse;
    float diffuse = max(0.0, dot(n, toLight) * inverse);
    return unity_LightColor[i].rgb * (diffuse * mrb_distance(lengthSq * atten.z) * mrb_cone(rho * rho, mrb_cone_constants(atten.x)));
}

#if defined(MRB_LIST)
float4 _MrbD0, _MrbDC0, _MrbD1, _MrbDC1;  // PerfLightList.cs: the sprite's directional lights
// 1 once PerfLightList has written the renderer's list. A lit renderer it doesn't handle (a particle system with a
// sprite material, one not reached yet) keeps 0 and is lit by Unity's 8 lights per vertex instead.
float _MrbListed;
// The list's positions are world space relative to this point (the sprite's position when its list was written),
// so a moving camera leaves the lists alone and the numbers stay small enough for half precision.
float4 _MrbOrigin;
#endif

// The game's pixel snap (its Direct3D 9 build of the old Sprites shaders): object-space xy to the half-pixel grid.
float4 mrb_pixel_snap(float4 pos)
{
    float2 half_screen = _ScreenParams.xy * 0.5;
    float2 pixel = floor(pos.xy / pos.w * half_screen + 0.5) + float2(-0.5, 0.5);
    pos.xy = pixel / half_screen * pos.w;
    return pos;
}

mrb_v2f mrb_vert(mrb_appdata v)
{
    mrb_v2f o;
    float4 vertex = v.vertex;
#if defined(PIXELSNAP_ON)
    vertex = mrb_pixel_snap(vertex);
#endif
    o.pos = UnityObjectToClipPos(vertex);
    o.uv = TRANSFORM_TEX(v.texcoord, _MainTex);
    o.color = v.color * _Color;
    float3 viewpos = mul(UNITY_MATRIX_MV, vertex).xyz;
    float3 n = normalize(mul((float3x3)UNITY_MATRIX_IT_MV, v.normal));
    float3 light = UNITY_LIGHTMODEL_AMBIENT.rgb;
    int count = unity_VertexLightParams.x;
#if MRB_PIXEL_LIGHTS > 0
    // A frame (t1, t2, n) around the normal.
    float3 helper = lerp(float3(0.0, 1.0, 0.0), float3(0.0, 0.0, 1.0), step(abs(n.z), 0.9));
    float3 t1 = normalize(cross(n, helper));
    float3 t2 = cross(n, t1);
    float4 lx = 0, ly = 0, ln = 0, laxis = 0, loffset = 1;
    float lanes = 0.0;
#endif
    for (int i = 0; i < 8; i++)
    {
        if (i < count)
        {
#if MRB_PIXEL_LIGHTS > 0
            float4 atten = unity_LightAtten[i];
            // Lane i holds light i; a directional light (exact per vertex) leaves its lane at 0, and so does a light
            // whose range is past -mrb-lit-far's (atten.z = 25 / range^2 under _MrbFarK): it is lit per vertex.
            if (i < MRB_PIXEL_LIGHTS && unity_LightPosition[i].w != 0.0 && atten.z >= _MrbFarK)
            {
                float3 toLight = (unity_LightPosition[i].xyz - viewpos) * sqrt(atten.z);
                float2 cone = mrb_cone_constants(atten.x);
                lx[i] = dot(toLight, t1);
                ly[i] = dot(toLight, t2);
                ln[i] = dot(toLight, n);
                laxis[i] = dot(toLight, unity_SpotDirection[i].xyz) * sqrt(cone.x);
                loffset[i] = cone.y;
                lanes += 1.0;
            }
            else
#endif
#if defined(MRB_LIST)
            if (_MrbListed < 0.5)
#endif
                light += mrb_light(i, viewpos, n);
        }
    }
#if MRB_PIXEL_LIGHTS > 0
    o.light = half4(light, lanes);
#else
    o.light = half4(light, 0.0);
#endif
#if MRB_PIXEL_LIGHTS > 0
    o.dx = lx; o.dy = ly; o.dn = ln; o.axis = laxis; o.cone_offset = loffset;
#endif
#if defined(MRB_LIST)
    // world space, relative to the list's origin (PerfLightList.cs); directions are world space too
    float3 worldnormal = normalize(mul((float3x3)unity_ObjectToWorld, v.normal));
    o.viewpos = mul(unity_ObjectToWorld, vertex).xyz - _MrbOrigin.xyz;
    o.viewnormal = worldnormal;
    // the list's directional lights (xyz: view-space direction towards the light; colour 0 when absent; 0 too
    // when there is no list, and Unity's lights were added above)
    light += _MrbDC0.rgb * max(0.0, dot(worldnormal, _MrbD0.xyz)) + _MrbDC1.rgb * max(0.0, dot(worldnormal, _MrbD1.xyz));
    o.light = half4(light, 0.0);
#endif
    return o;
}

#if MRB_PIXEL_LIGHTS > 0
half3 mrb_pixel_lights(mrb_v2f i)
{
    MRB_LANES k = max(i.dx * i.dx + i.dy * i.dy + i.dn * i.dn, 1e-4);  // 25 d^2 / range^2
    MRB_LANES inverse = rsqrt(k);
    MRB_LANES diffuse = saturate(i.dn * inverse);
    MRB_LANES rho = max(i.axis, 0.0) * inverse;
    MRB_LANES cone = saturate(rho * rho + i.cone_offset);
    cone = cone * cone * (3.0 - 2.0 * cone);
    MRB_LANES amount = diffuse * cone * saturate(2.7777778 - k * 0.11111111) / (1.0 + k);
    return unity_LightColor[0].rgb * amount.x + unity_LightColor[1].rgb * amount.y + unity_LightColor[2].rgb * amount.z +
           unity_LightColor[3].rgb * amount.w;
}
#endif

#if defined(MRB_LIST)
// PerfLightList.cs fills these per renderer (0 = lights 0-3, 1 = lights 4-7): positions (world space, relative to
// _MrbOrigin), spot axes
// (unity_SpotDirection's convention: towards the light), cone scale and offset (0 and 1 for a point light),
// 25 / range^2, and colour * intensity (0 for an empty lane). _MrbCount: how many.
half4 _MrbX0, _MrbY0, _MrbZ0, _MrbSX0, _MrbSY0, _MrbSZ0, _MrbCS0, _MrbCO0, _MrbK0, _MrbR0, _MrbG0, _MrbB0;
half4 _MrbX1, _MrbY1, _MrbZ1, _MrbSX1, _MrbSY1, _MrbSZ1, _MrbCS1, _MrbCO1, _MrbK1, _MrbR1, _MrbG1, _MrbB1;
half _MrbCount;
// -mrb-list-skip (PerfLights): 0 skips a group of four lights where none reaches the pixel; -60000 (game) never does.
half _MrbReachFloor;
// x: whether lights 0-3 hold a spot, y: lights 4-7 (PerfLightList.cs puts the spots first). A group of point lights
// skips the cone, which is 1 for them.
half4 _MrbSpots;

half3 mrb_list_group(half3 p, half3 n, half4 lx, half4 ly, half4 lz, half4 sx, half4 sy, half4 sz, half4 cs, half4 co, half4 k25,
    half4 r, half4 g, half4 b, half spots)
{
    half4 dx = lx - p.x, dy = ly - p.y, dz = lz - p.z;
    half4 lengthSq = max(dx * dx + dy * dy + dz * dz, 1e-4);
    half4 k = lengthSq * k25;
    // The distance curve's fade, 0 or less where a light doesn't reach (k >= 25; an empty lane sits 200 units away,
    // PerfLightList.cs).
    half4 fade = 2.7777778 - k * 0.11111111;
    half3 light = 0;
    // None of the four reaches this pixel: their sum is exactly 0 (PerfLightList groups lights by place, so on a
    // large sprite most pixels skip one group or both).
    half2 reach = max(fade.xy, fade.zw);
    if (max(reach.x, reach.y) > _MrbReachFloor)
    {
        half4 inverse = rsqrt(lengthSq);
        half4 diffuse = max((dx * n.x + dy * n.y + dz * n.z) * inverse, 0.0);  // (a cosine: at most 1)
        half4 amount = diffuse * saturate(fade) / (1.0 + k);
        if (spots > 0.5)
        {
            half4 rho = max(dx * sx + dy * sy + dz * sz, 0.0) * inverse;
            half4 cone = saturate(rho * rho * cs + co);
            amount *= cone * cone * (3.0 - 2.0 * cone);
        }
        light = half3(dot(r, amount), dot(g, amount), dot(b, amount));
    }
    return light;
}

half3 mrb_list_lights(mrb_v2f i)
{
    half3 p = i.viewpos;
    half3 n = i.viewnormal;
    half3 light = mrb_list_group(p, n, _MrbX0, _MrbY0, _MrbZ0, _MrbSX0, _MrbSY0, _MrbSZ0, _MrbCS0, _MrbCO0, _MrbK0, _MrbR0, _MrbG0, _MrbB0, _MrbSpots.x);
#if defined(MRB_LIT_LIST8)
    if (_MrbCount > 4.5)
        light += mrb_list_group(p, n, _MrbX1, _MrbY1, _MrbZ1, _MrbSX1, _MrbSY1, _MrbSZ1, _MrbCS1, _MrbCO1, _MrbK1, _MrbR1, _MrbG1, _MrbB1, _MrbSpots.y);
#endif
    return light;
}
#endif

#if defined(MRB_TINT)
half _Color1interval, _Color2interval, _Color3interval, _Color4interval;
half4 _Color1in, _Color2in, _Color3in, _Color4in;
half4 _Color1out, _Color2out, _Color3out, _Color4out;

// Pixel-Tint's colour replacement, as the game's program does it: colour 4, 3, 2, then 1 (the last match
// wins); a colour matches when every channel of (rgb, 1) is within its interval of In (In's alpha included).
// The four colours are tested at once, one per lane (x = colour 1 ... w = colour 4).
half3 mrb_tint(half3 c)
{
    half4 interval = half4(_Color1interval, _Color2interval, _Color3interval, _Color4interval);
    half4 alpha = abs(1.0 - half4(_Color1in.a, _Color2in.a, _Color3in.a, _Color4in.a));
    half4 far = max(abs(c.r - half4(_Color1in.r, _Color2in.r, _Color3in.r, _Color4in.r)),
                    abs(c.g - half4(_Color1in.g, _Color2in.g, _Color3in.g, _Color4in.g)));
    far = max(far, max(abs(c.b - half4(_Color1in.b, _Color2in.b, _Color3in.b, _Color4in.b)), alpha));
    half4 match = step(far, interval);
    half3 r = lerp(c, _Color4out.rgb, match.w);
    r = lerp(r, _Color3out.rgb, match.z);
    r = lerp(r, _Color2out.rgb, match.y);
    return lerp(r, _Color1out.rgb, match.x);
}
#endif

fixed4 mrb_frag(mrb_v2f i) : SV_Target
{
    half4 c = tex2D(_MainTex, i.uv);
#if defined(MRB_TINT)
    c.rgb = mrb_tint(c.rgb);
#endif
    c *= i.color;
#if defined(MRB_NEGATIVE)
    // The NegativeShader asset's Sprites/Diffuse: albedo 1 - texture * tint.
    c.rgb = 1.0 - c.rgb;
#endif
    half3 light = i.light.rgb;
#if MRB_PIXEL_LIGHTS > 0
    // Sprites with no point or spot light among the first four (the same for the whole draw) skip them.
    if (i.light.a > 0.5)
        light += mrb_pixel_lights(i);
#endif
#if defined(MRB_LIST)
    if (_MrbCount > 0.5)
        light += mrb_list_lights(i);
#endif
    c.rgb *= c.a * light;
    return c;
}
