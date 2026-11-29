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
// its own state. Not at onPostRender: Unity runs a camera's OnRenderImage after its OnPostRender. The merged pass is a
// second Pass (pass 1) appended to the game's own SubShader of Hidden/Colorful/LensDistortionBlur (tools/shaders/vita_gpu.py),
// drawn with Graphics.Blit(..., 1). (Until 2026-11-29 it was a SubShader of its own at LOD 100 chosen with
// Shader.maximumLOD; the PS Vita player didn't select it, and Blit drew the game's lens blur instead: no ramp, no glitch.)
// GlitchEffect's per-frame random
// parameters are computed here as its OnRenderImage would (it doesn't run), on the game's clock. The materials are made once
// and destroyed with the component; the ramp is the game's texture, and the render textures are Unity's image-effect chain.
// While BrightnessContrastGamma (changing the picture) or AnalogTV is on, merged and lite keep the game's passes: the merged
// pass, added last to the camera, would run after them, where the game's ramp and glitch run before.
// The game's own LensDistortionBlur blits with pass 0 (rewriter PerfGpuPasses.cs, PinLensBlurPass): it called Blit without a
// pass index, which draws every pass of the shader, the two appended ones too.
// tint: none of the three is drawn, so the camera draws straight to its target as without Berserk (no render texture,
// no copy); after it renders (Camera.onPostRender), one full-screen quad multiplies the frame by a constant colour
// (-mrb-gpu-berserk-tint r,g,b; default 0.99,0.76,0.79, the ramp fitted over game frames): a third Pass (pass 2) of the
// game's SubShader, Blend Zero SrcColor (dst x colour), drawn as a GL triangle strip. The glitch's red/blue shift and the lens blur's pulsing zoom are lost.
// off: none of the three and no tint (a measuring aid: what Berserk's effects cost at all).
// MRB_GPU berserk lines: each take-over start and end, with the pass's settings.
namespace MrbCompat
{
    public class PerfGpuBerserk : MonoBehaviour
    {
        public const int MergedPass = 1, TintPass = 2;
        static readonly Color DefaultTint = new Color(0.99f, 0.76f, 0.79f, 1f);
        static Color tint = DefaultTint;
        static bool registered;
        static string mode = "game";
        static bool depthAuto;
        static Type sunshaftType;
        static Type glitchType, rampType, lensType, bcgType, analogType;
        static FieldInfo glitchIntensity, rampTexture, lensShader, lensQuality, lensSamples, lensDistortion, lensCubic, lensScale, gameDelta;
        static FieldInfo bcgBrightness, bcgContrast, bcgGamma;
        static bool looked;

        class Taken
        {
            public Camera camera;
            public Behaviour glitch, ramp, lens, bcg, analog;
            public bool glitchOn, active;
            public PerfGpuBerserk pass;
            public bool tint;  // this render: draw the tint after it
            // read once when a Berserk's take-over starts (only Distortion changes during it: CameraZoom.Update)
            public bool engaged;
            public int samples;
            public float cubic, scale, intensity;
            public Texture ramp_texture;
            public string held;  // why the game's passes are kept for this Berserk ("" none)
        }

        static readonly Dictionary<int, Taken> cameras = new Dictionary<int, Taken>();
        static bool wasActive;

        internal static void Apply(PerfGpu.Settings settings)
        {
            settingsMode = settings != null ? settings.berserk : "game";
            mode = testMode ?? settingsMode;
            // a -mrb-gpu-berserk-tint taken out of lights.txt gives the default back
            tint = settings != null && settings.berserkTint != null ? settings.berserkTint.Value : DefaultTint;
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
                if (bcgType == null) bcgType = assembly.GetType("Colorful.BrightnessContrastGamma", false);
                if (analogType == null) analogType = assembly.GetType("Colorful.AnalogTV", false);
                if (sunshaftType == null) sunshaftType = assembly.GetType("SunshaftEffect", false);
                Type manager = assembly.GetType("GameManager", false);
                if (manager != null && gameDelta == null) gameDelta = manager.GetField("delta", BindingFlags.Public | BindingFlags.Static);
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
            if (bcgType != null)
            {
                bcgBrightness = bcgType.GetField("Brightness", f);
                bcgContrast = bcgType.GetField("Contrast", f);
                bcgGamma = bcgType.GetField("Gamma", f);
            }
            Debug.Log("MRB_GPU berserk types: GlitchEffect " + (glitchType != null) + ", ColorCorrectionRamp " + (rampType != null) +
                      ", LensDistortionBlur " + (lensType != null && lensShader != null && lensDistortion != null) + ", BrightnessContrastGamma " +
                      (bcgType != null) + ", AnalogTV " + (analogType != null) + ", GameManager.delta " + (gameDelta != null));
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
            if (bcgType != null) t.bcg = camera.GetComponent(bcgType) as Behaviour;
            if (analogType != null) t.analog = camera.GetComponent(analogType) as Behaviour;
            cameras[id] = t;
            return t;
        }

        // BrightnessContrastGamma that changes the picture (the GAMMA option off 100): -mrb-gpu-bcg auto disables it
        // while it is neutral, but -mrb-gpu-bcg game leaves a neutral one enabled, a plain copy.
        static bool Changes(Behaviour bcg)
        {
            if (bcg == null || !bcg.enabled) return false;
            try
            {
                return bcgBrightness == null || (float)bcgBrightness.GetValue(bcg) != 0f || (float)bcgContrast.GetValue(bcg) != 0f ||
                       (float)bcgGamma.GetValue(bcg) != 1f;
            }
            catch (Exception)
            {
                return true;
            }
        }

        static void PreCull(Camera camera)
        {
            if (depthAuto) Depth(camera);
            if (mode == "game") return;
            Taken t = null;
            try
            {
                LookUp();
                if (rampType == null || lensType == null || lensShader == null) return;
                t = For(camera);
                if (t.lens != null && t.pass == null)
                {
                    // Added (disabled) at the camera's first render, not at the first Berserk, so code that caches the
                    // camera's components (PR #28's PerfGpuDelirium, 60 frames) sees it from the scene's start.
                    t.pass = camera.gameObject.AddComponent<PerfGpuBerserk>();
                    t.pass.hideFlags = HideFlags.HideAndDontSave;
                    t.pass.enabled = false;
                }
                if (t.ramp == null || t.lens == null || !t.ramp.enabled || !t.lens.enabled) return;
                Shader shader = lensShader.GetValue(t.lens) as Shader;
                if (shader == null) return;
                if (!t.engaged)
                {
                    // A Berserk's take-over starts: the settings that stay the same through it.
                    t.engaged = true;
                    int quality = Convert.ToInt32(lensQuality.GetValue(t.lens));
                    t.samples = Mathf.Max(1, quality == 13 ? (int)lensSamples.GetValue(t.lens) : quality);
                    t.cubic = (float)lensCubic.GetValue(t.lens);
                    t.scale = (float)lensScale.GetValue(t.lens);
                    t.intensity = t.glitch != null && glitchIntensity != null ? (float)glitchIntensity.GetValue(t.glitch) : 5f;
                    t.ramp_texture = rampTexture != null ? rampTexture.GetValue(t.ramp) as Texture : null;
                    t.held = "";
                }
                // The merged pass runs last on the camera (AddComponent), so it would come after BrightnessContrastGamma
                // and AnalogTV, where the game's lens blur comes after them but its ramp and glitch before. While either
                // changes the picture, merged and lite keep the game's passes (tint draws before every image effect, as the
                // ramp does, so it stays; off draws nothing).
                if ((mode == "merged" || mode == "lite") && (Changes(t.bcg) || (t.analog != null && t.analog.enabled)))
                {
                    string why = t.analog != null && t.analog.enabled ? "AnalogTV" : "BrightnessContrastGamma";
                    if (t.held != why)
                    {
                        t.held = why;
                        Debug.Log("MRB_GPU berserk " + mode + ": " + why + " is on, the game's passes this Berserk");
                    }
                    return;
                }
                t.glitchOn = t.glitch != null && t.glitch.enabled;
                t.tint = false;
                if (mode == "tint")
                {
                    // none of the three; the quad after the render (PostRender)
                    t.tint = t.pass.PrepareTint(shader);
                    if (!t.tint)
                    {
                        Debug.LogWarning("MRB_GPU berserk: " + shader.name + " has no tint pass (pass " + TintPass + "); merged");
                        mode = "merged";
                    }
                }
                if ((mode == "merged" || mode == "lite") && !t.pass.Prepare(t, shader))
                {
                    // A build whose LensDistortionBlur lacks the merged pass (the PC copy): the game's passes.
                    Debug.LogWarning("MRB_GPU berserk: " + shader.name + " has no merged pass (pass " + MergedPass + "); game");
                    t.pass.enabled = false;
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
                if (t != null && t.pass != null) t.pass.enabled = false;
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
        }

        internal static void FrameEnd()
        {
            bool any = false;
            foreach (Taken t in cameras.Values)
            {
                bool on = t.ramp != null && t.lens != null && t.ramp.enabled && t.lens.enabled;
                if (on) any = true;
                else t.engaged = false;  // the next Berserk reads its settings again
            }
            if (wasActive && (!any || mode == "game"))
            {
                wasActive = false;
                Debug.Log("MRB_GPU berserk " + mode + " off");
            }
        }

        // ---- the pass (one per camera, enabled only for the renders it takes over). Its two materials are made once
        // (again only when the lens blur's shader changes) and destroyed with the component.

        Material material;
        float glitchUp, glitchDown, flicker, glitchUpTime = 0.05f, glitchDownTime = 0.05f, flickerTime = 0.5f;
        float filterRadius, random;

        bool Prepare(Taken t, Shader shader)
        {
            if (material == null || material.shader != shader)
            {
                if (material != null) Destroy(material);
                material = new Material(shader);
                material.hideFlags = HideFlags.HideAndDontSave;
            }
            // The game's SubShader with the two passes appended (pass 0 is the game's).
            if (material.passCount <= TintPass) return false;
            if (mode == "lite") material.EnableKeyword("MRB_BERSERK_LITE");
            else material.DisableKeyword("MRB_BERSERK_LITE");

            // LensDistortionBlur.OnRenderImage's parameters: Distortion each frame (CameraZoom swings it), the rest as
            // read when this Berserk started.
            float distortion = (float)lensDistortion.GetValue(t.lens);
            material.SetVector("_Params", new Vector4(t.samples, distortion / t.samples, t.cubic / t.samples, t.scale));
            if (t.ramp_texture != null) material.SetTexture("_MrbRamp", t.ramp_texture);

            // GlitchEffect.OnRenderImage's random state, on the game's clock (GameManager.delta), as it runs it (its
            // displacement map is unset in every scene, so the shader's "bump" default leaves only the red/blue shift).
            if (t.glitchOn)
            {
                float intensity = t.intensity;
                float delta = gameDelta != null ? (float)gameDelta.GetValue(null) : Time.deltaTime;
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
                    // GlitchShader: offset (random <= 0.5 ? -0.1 : 0.1) * filterRadius * _Intensity * 0.01, added to u and v
                    // alike (mad r0.xy, r0.x, c6.x, r1); red and blue from there, times 1.2.
                    float glitch = (0.5f - random >= 0f ? -0.1f : 0.1f) * filterRadius * intensity * 0.05f * 0.01f;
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
                // which multiplies by the vertex colour and takes its blend from properties, in place of the tint pass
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
                if (tintMaterial != null) Destroy(tintMaterial);
                tintMaterial = new Material(shader);
                tintMaterial.hideFlags = HideFlags.HideAndDontSave;
            }
            tintMaterial.SetColor("_MrbTint", tint);
            return tintMaterial.passCount > TintPass;
        }

        void DrawTint()
        {
            // GL immediate mode: Graphics.DrawMeshNow draws nothing on the PS Vita player (PR #28). The PC copy's
            // Internal-Colored has one pass and takes the colour from the vertices. If the pass can't be set, nothing is
            // drawn: the frame stays as rendered.
            bool pc = tintMaterial.passCount <= TintPass;
            GL.PushMatrix();
            GL.LoadOrtho();
            if (tintMaterial.SetPass(pc ? 0 : TintPass))
            {
                GL.Begin(GL.TRIANGLE_STRIP);
                GL.Color(tint);
                GL.Vertex3(0f, 0f, 0f);
                GL.Vertex3(0f, 1f, 0f);
                GL.Vertex3(1f, 0f, 0f);
                GL.Vertex3(1f, 1f, 0f);
                GL.End();
            }
            GL.PopMatrix();
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (material == null || material.passCount <= MergedPass)
            {
                Graphics.Blit(source, destination);
                return;
            }
            Graphics.Blit(source, destination, material, MergedPass);
        }

        void OnDestroy()
        {
            if (material != null) Destroy(material);
            if (tintMaterial != null) Destroy(tintMaterial);
        }
    }
}
