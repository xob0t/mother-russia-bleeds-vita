// Pixel-Tint - Diffuse as a surface shader, for the SubShader at LOD 250 (docs/lighting.md, -mrb-lit tint):
// the game's look and passes (ForwardBase, then one ForwardAdd per pixel light), with the colour replacement
// written with vector selects instead of the translation's per-component compares. translate.py inlines this.

sampler2D _MainTex;
fixed4 _Color;
half _Color1interval, _Color2interval, _Color3interval, _Color4interval;
half4 _Color1in, _Color2in, _Color3in, _Color4in;
half4 _Color1out, _Color2out, _Color3out, _Color4out;

struct Input {
    float2 uv_MainTex;
    fixed4 color;
};

// The game's pixel snap (its Direct3D 9 build of the old Sprites shaders): object-space xy to the half-pixel grid.
float4 mrb_pixel_snap(float4 pos)
{
    float2 half_screen = _ScreenParams.xy * 0.5;
    float2 pixel = floor(pos.xy / pos.w * half_screen + 0.5) + float2(-0.5, 0.5);
    pos.xy = pixel / half_screen * pos.w;
    return pos;
}

void vert(inout appdata_full v, out Input o)
{
#if defined(PIXELSNAP_ON)
    v.vertex = mrb_pixel_snap(v.vertex);
#endif
    UNITY_INITIALIZE_OUTPUT(Input, o);
    o.color = v.color * _Color;
}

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

void surf(Input IN, inout SurfaceOutput o)
{
    fixed4 c = tex2D(_MainTex, IN.uv_MainTex);
    c.rgb = mrb_tint(c.rgb);
    c *= IN.color;
    o.Albedo = c.rgb * c.a;
    o.Alpha = c.a;
}
