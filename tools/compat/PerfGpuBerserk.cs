using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

// -mrb-gpu-berserk game|merged|lite|tint|off (docs/gpu.md; docs/perf.md, "Berserk"): Berserk's camera effects in one
// pass, or none.
// CameraZoom.ActiveBerserk turns on three image effects on the main camera, each a full-screen pass with its own render
// texture: GlitchEffect (a flickering red/blue shift), ColorCorrectionRamp (the colour ramp FxColorRamp) and Colorful's
// LensDistortionBlur (a radial zoom blur of 8 taps, its Distortion swinging between 0 and -0.2). merged (the PS Vita's
// default) draws all three as one pass: 3 blur taps instead of 8, the glitch's shifted red/blue from one more tap, then
// the ramp. lite: one tap (the zoom without the blur). game: the game's three passes.
// How: just before the camera culls (Camera.onPreCull), while the game has both ColorCorrectionRamp and
// LensDistortionBlur enabled (Berserk), the three are disabled for that render and this component, added to the camera,
// draws the merged pass; at the end of the frame (WaitForEndOfFrame, after every camera and its image effects) the
// game's enabled flags are put back, so the game's code (CameraZoom's pause handling reads glitch.enabled) always sees
// its own state. Not at onPostRender: Unity runs a camera's OnRenderImage after its OnPostRender. The merged pass is a SubShader at LOD 100 of the game's Hidden/Colorful/LensDistortionBlur
// (tools/shaders/vita_gpu.py), chosen with Shader.maximumLOD for that render only. GlitchEffect's per-frame random
// parameters are computed here as its OnRenderImage would (it doesn't run). Nothing is released: the material is made
// once and kept, the ramp is the game's texture, and the render textures are Unity's image-effect chain.
// tint: none of the three is drawn, so the camera draws straight to its target as without Berserk (no render texture,
// no copy); after it renders (Camera.onPostRender), one full-screen quad multiplies the frame by a constant colour
// (-mrb-gpu-berserk-tint r,g,b; default 0.99,0.76,0.79, the ramp fitted over game frames): a SubShader at LOD 90 of the
// same shader, Blend Zero SrcColor (dst x colour). The glitch's red/blue shift and the lens blur's pulsing zoom are lost.
// off: none of the three and no tint (a measuring aid: what Berserk's effects cost at all).
// MRB_GPU berserk lines: each take-over start and end, with the pass's settings.
namespace MrbCompat
{
    public class PerfGpuBerserk : MonoBehaviour
    {
        public const int MergedLod = 100, TintLod = 90;
        static Color tint = new Color(0.99f, 0.76f, 0.79f, 1f);
        static bool registered;
        static string mode = "game";
        static bool depthAuto;
        static Type sunshaftType;
        static Type glitchType, rampType, lensType;
        static FieldInfo glitchIntensity, rampTexture, lensShader, lensQuality, lensSamples, lensDistortion, lensCubic, lensScale;
        static bool looked;

        class Taken
        {
            public Camera camera;
            public Behaviour glitch, ramp, lens;
            public bool glitchOn, active;
            public PerfGpuBerserk pass;
            public bool tint;  // this render: draw the tint after it
        }

        static readonly Dictionary<int, Taken> cameras = new Dictionary<int, Taken>();
        static bool wasActive;

        internal static void Apply(PerfGpu.Settings settings)
        {
            settingsMode = settings != null ? settings.berserk : "game";
            mode = testMode ?? settingsMode;
            if (settings != null && settings.berserkTint != null) tint = settings.berserkTint.Value;
            depthAuto = settings != null && settings.depth == "auto";
            if (registered) return;
            registered = true;
            Camera.onPreCull += PreCull;
            Camera.onPostRender += PostRender;
        }

        static void LookUp()
        {
            if (looked) return;
            looked = true;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (glitchType == null) glitchType = assembly.GetType("GlitchEffect", false);
                if (rampType == null) rampType = assembly.GetType("UnityStandardAssets.ImageEffects.ColorCorrectionRamp", false);
                if (lensType == null) lensType = assembly.GetType("Colorful.LensDistortionBlur", false);
                if (sunshaftType == null) sunshaftType = assembly.GetType("SunshaftEffect", false);
            }
            BindingFlags f = BindingFlags.Public | BindingFlags.Instance;
            if (glitchType != null) glitchIntensity = glitchType.GetField("intensity", f);
            if (rampType != null) rampTexture = rampType.GetField("textureRamp", f);
            if (lensType != null)
            {
                lensShader = lensType.GetField("Shader", f);
                lensQuality = lensType.GetField("Quality", f);
                lensSamples = lensType.GetField("Samples", f);
                lensDistortion = lensType.GetField("Distortion", f);
                lensCubic = lensType.GetField("CubicDistortion", f);
                lensScale = lensType.GetField("Scale", f);
            }
            Debug.Log("MRB_GPU berserk types: GlitchEffect " + (glitchType != null) + ", ColorCorrectionRamp " + (rampType != null) +
                      ", LensDistortionBlur " + (lensType != null && lensShader != null && lensDistortion != null));
        }

        // -mrb-gpu-depth auto: the camera's Depth flag follows its SunshaftEffect, set right before this render, so a
        // sun-shaft pulse enabled during this frame gets this frame's depth texture before its OnRenderImage samples it.
        static readonly Dictionary<int, Behaviour> suns = new Dictionary<int, Behaviour>();

        static void Depth(Camera camera)
        {
            LookUp();
            if (sunshaftType == null) return;
            Behaviour sun;
            int id = camera.GetInstanceID();
            if (!suns.TryGetValue(id, out sun) || (sun == null && !ReferenceEquals(sun, null)))
            {
                if (suns.Count > 16) suns.Clear();
                sun = camera.GetComponent(sunshaftType) as Behaviour;
                suns[id] = sun;
            }
            if (ReferenceEquals(sun, null)) return;
            bool has = (camera.depthTextureMode & DepthTextureMode.Depth) != 0;
            if (sun.enabled && !has)
            {
                camera.depthTextureMode |= DepthTextureMode.Depth;
                Debug.Log("MRB_GPU depth texture on " + camera.name + " (SunshaftEffect enabled)");
            }
            else if (!sun.enabled && has)
            {
                camera.depthTextureMode &= ~DepthTextureMode.Depth;
                Debug.Log("MRB_GPU depth texture off " + camera.name + " (SunshaftEffect disabled)");
            }
        }

        static Taken For(Camera camera)
        {
            Taken t;
            int id = camera.GetInstanceID();
            if (cameras.TryGetValue(id, out t) && t.camera != null) return t;
            if (cameras.Count > 16) cameras.Clear();
            t = new Taken { camera = camera };
            if (rampType != null) t.ramp = camera.GetComponent(rampType) as Behaviour;
            if (lensType != null) t.lens = camera.GetComponent(lensType) as Behaviour;
            if (glitchType != null) t.glitch = camera.GetComponent(glitchType) as Behaviour;
            cameras[id] = t;
            return t;
        }

        static void PreCull(Camera camera)
        {
            if (depthAuto) Depth(camera);
            if (mode == "game") return;
            try
            {
                LookUp();
                if (rampType == null || lensType == null || lensShader == null) return;
                Taken t = For(camera);
                if (t.ramp == null || t.lens == null || !t.ramp.enabled || !t.lens.enabled) return;
                Shader shader = lensShader.GetValue(t.lens) as Shader;
                if (shader == null) return;
                if (t.pass == null)
                {
                    t.pass = camera.gameObject.AddComponent<PerfGpuBerserk>();
                    t.pass.hideFlags = HideFlags.HideAndDontSave;
                }
                t.glitchOn = t.glitch != null && t.glitch.enabled;
                t.tint = false;
                if (mode == "tint")
                {
                    // none of the three; the quad after the render (PostRender)
                    t.tint = t.pass.PrepareTint(shader);
                    if (!t.tint)
                    {
                        Debug.LogWarning("MRB_GPU berserk: " + shader.name + " has no tint SubShader (LOD " + TintLod + "); merged");
                        mode = "merged";
                    }
                }
                if ((mode == "merged" || mode == "lite") && !t.pass.Prepare(t, shader))
                {
                    // A build whose LensDistortionBlur lacks the merged SubShader: the game's passes.
                    Debug.LogWarning("MRB_GPU berserk: " + shader.name + " has no merged SubShader (LOD " + MergedLod + "); game");
                    mode = "game";
                    return;
                }
                t.ramp.enabled = false;
                t.lens.enabled = false;
                if (t.glitch != null) t.glitch.enabled = false;
                t.pass.enabled = mode == "merged" || mode == "lite";
                if (!t.active) t.pass.StartCoroutine(t.pass.RestoreAtEnd(t));
                t.active = true;
                if (!wasActive)
                {
                    wasActive = true;
                    Debug.Log("MRB_GPU berserk " + mode + " on " + camera.name + " (glitch " + t.glitchOn + (mode == "tint" ? ", tint " + tint : "") + ")");
                }
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_GPU berserk failed: " + exception);
                mode = "game";
            }
        }

        // tint: after the camera rendered its scene (and its own canvases), one quad over its whole target.
        static void PostRender(Camera camera)
        {
            if (mode != "tint") return;
            Taken t;
            if (!cameras.TryGetValue(camera.GetInstanceID(), out t) || !t.active || !t.tint || t.pass == null) return;
            try
            {
                t.pass.DrawTint();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_GPU berserk tint failed: " + exception);
                mode = "merged";
            }
        }

        // -mrb-berserk-test (PerfGpuBerserkTest): a mode for one Berserk over the settings' (null: the settings' again).
        static string testMode, settingsMode = "game";

        internal static string Mode { get { return mode; } }

        internal static void Test(string m)
        {
            testMode = m;
            mode = m ?? settingsMode;
        }

        // The game's flags back, as they were before the take-over, once every camera has rendered.
        System.Collections.IEnumerator RestoreAtEnd(Taken t)
        {
            yield return new WaitForEndOfFrame();
            t.active = false;
            t.tint = false;
            if (t.ramp != null) t.ramp.enabled = true;
            if (t.lens != null) t.lens.enabled = true;
            if (t.glitch != null) t.glitch.enabled = t.glitchOn;
            enabled = false;
            Restore();
        }

        internal static void FrameEnd()
        {
            bool any = false;
            foreach (Taken t in cameras.Values)
                if (t.ramp != null && t.lens != null && t.ramp.enabled && t.lens.enabled) any = true;
            if (wasActive && (!any || mode == "game"))
            {
                wasActive = false;
                Debug.Log("MRB_GPU berserk " + mode + " off");
            }
        }

        // ---- the pass (one per camera, enabled only for the renders it takes over)

        Material material;
        Shader lowered;
        int lowerBefore;
        float glitchUp, glitchDown, flicker, glitchUpTime = 0.05f, glitchDownTime = 0.05f, flickerTime = 0.5f;
        float filterRadius, random;

        bool Prepare(Taken t, Shader shader)
        {
            if (material == null || material.shader != shader)
            {
                material = new Material(shader);
                material.hideFlags = HideFlags.HideAndDontSave;
            }
            int before = shader.maximumLOD;
            shader.maximumLOD = MergedLod;
            if (material.GetTag("MrbBerserk", false) != "1")
            {
                shader.maximumLOD = before;
                return false;
            }
            if (lowered == null) lowerBefore = before;
            lowered = shader;
            if (mode == "lite") material.EnableKeyword("MRB_BERSERK_LITE");
            else material.DisableKeyword("MRB_BERSERK_LITE");

            // LensDistortionBlur.OnRenderImage's parameters.
            int quality = Convert.ToInt32(lensQuality.GetValue(t.lens));
            int samples = quality == 13 ? (int)lensSamples.GetValue(t.lens) : quality;
            if (samples < 1) samples = 1;
            float distortion = (float)lensDistortion.GetValue(t.lens), cubic = (float)lensCubic.GetValue(t.lens), scale = (float)lensScale.GetValue(t.lens);
            material.SetVector("_Params", new Vector4(samples, distortion / samples, cubic / samples, scale));
            Texture ramp = rampTexture != null ? rampTexture.GetValue(t.ramp) as Texture : null;
            if (ramp != null) material.SetTexture("_MrbRamp", ramp);

            // GlitchEffect.OnRenderImage's random state (its displacement map is unset in every scene, so the shader's
            // "bump" default leaves only the red/blue shift).
            float glitch = 0f;
            if (t.glitchOn)
            {
                float intensity = glitchIntensity != null ? (float)glitchIntensity.GetValue(t.glitch) : 5f;
                float delta = Time.deltaTime;
                glitchUp += delta * intensity;
                glitchDown += delta * intensity;
                flicker += delta * intensity;
                if (flicker > flickerTime)
                {
                    filterRadius = UnityEngine.Random.Range(-3f, 3f) * intensity;
                    flicker = 0f;
                    flickerTime = UnityEngine.Random.value;
                }
                if (glitchUp > glitchUpTime)
                {
                    glitchUp = 0f;
                    glitchUpTime = UnityEngine.Random.value / 10f;
                }
                if (glitchDown > glitchDownTime)
                {
                    glitchDown = 0f;
                    glitchDownTime = UnityEngine.Random.value / 10f;
                }
                if (UnityEngine.Random.value < 0.05f * intensity) random = UnityEngine.Random.value;
                if (filterRadius > 0f)
                {
                    // GlitchShader: x offset (random <= 0.5 ? -0.1 : 0.1) * filterRadius * _Intensity * 0.01, red and blue x 1.2.
                    glitch = (0.5f - random >= 0f ? -0.1f : 0.1f) * filterRadius * intensity * 0.05f * 0.01f;
                    material.SetVector("_MrbGlitch", new Vector4(glitch, 1.2f, 1f, 0f));
                }
                else material.SetVector("_MrbGlitch", new Vector4(0f, 1f, 0f, 0f));
            }
            else material.SetVector("_MrbGlitch", new Vector4(0f, 1f, 0f, 0f));
            return true;
        }

        Material tintMaterial;

        bool PrepareTint(Shader shader)
        {
            if (!Platform.Vita)
            {
                // The PC copy (a check of the drawing and a picture to compare): Unity's own Hidden/Internal-Colored,
                // which multiplies by the vertex colour and takes its blend from properties, in place of the LOD 90 SubShader
                // that only the PS Vita's translated shader has.
                if (tintMaterial == null)
                {
                    Shader colored = Shader.Find("Hidden/Internal-Colored");
                    if (colored == null) return false;
                    tintMaterial = new Material(colored);
                    tintMaterial.hideFlags = HideFlags.HideAndDontSave;
                    tintMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.Zero);
                    tintMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.SrcColor);
                    tintMaterial.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    tintMaterial.SetInt("_ZWrite", 0);
                    tintMaterial.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
                }
                return true;
            }
            if (tintMaterial == null || tintMaterial.shader != shader)
            {
                tintMaterial = new Material(shader);
                tintMaterial.hideFlags = HideFlags.HideAndDontSave;
            }
            int before = shader.maximumLOD;
            shader.maximumLOD = TintLod;
            bool has = tintMaterial.GetTag("MrbBerserkTint", false) == "1";
            shader.maximumLOD = before;
            tintMaterial.SetColor("_MrbTint", tint);
            return has;
        }

        void DrawTint()
        {
            Shader shader = tintMaterial.shader;
            int before = shader.maximumLOD;
            shader.maximumLOD = TintLod;
            try
            {
                GL.PushMatrix();
                GL.LoadOrtho();
                tintMaterial.SetPass(0);
                GL.Begin(GL.QUADS);
                GL.Color(tint);
                GL.Vertex3(0f, 0f, 0f);
                GL.Vertex3(0f, 1f, 0f);
                GL.Vertex3(1f, 1f, 0f);
                GL.Vertex3(1f, 0f, 0f);
                GL.End();
                GL.PopMatrix();
            }
            finally
            {
                shader.maximumLOD = before;
            }
        }

        void Restore()
        {
            if (lowered != null) lowered.maximumLOD = lowerBefore;
            lowered = null;
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (material == null)
            {
                Graphics.Blit(source, destination);
                return;
            }
            Graphics.Blit(source, destination, material);
        }
    }
}
