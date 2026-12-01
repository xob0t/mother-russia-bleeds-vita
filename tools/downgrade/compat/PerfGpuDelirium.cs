using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

// -mrb-gpu-delirium game|merged|pixel (docs/perf.md, "Level 5-3's Delirium"): Delirium's camera effects in one pass.
// Delirium (Levels 5-3 and 8-2) turns on two of Colorful's image effects on the main camera for its whole sequence:
// Grayscale (Amount 0.5) and Wiggle (Complex mode, Frequency 12). Wiggle's Complex pass costs 142 cycles a pixel on the
// PS Vita: eight sines and cosines per pixel before a dependent texture read, about 20 ms of GPU at 960x540, which
// kept 5-3 at a flat 30 fps. merged (the PS Vita's default) draws both as one pass over a grid of 40 x 22 cells: the
// wave's offset is computed at the grid's vertices and interpolated, so each pixel does one plain texture read and the
// grayscale mix. pixel: the same single pass, with the offset per pixel as the game computes it (for comparing).
// game: the game's two passes.
// How (as PerfGpuBerserk): just before the camera culls (Camera.onPreCull), while the game has Wiggle enabled, Wiggle
// and Grayscale are disabled for that render and this component, added to the camera, draws the pass from their
// current settings; at the end of the frame (WaitForEndOfFrame) their enabled flags are put back, so the game's code
// and Wiggle's own Update (which advances its timer) see the game's state.
// The order of the main camera's effects is the same in every scene: SunshaftEffect, Blur, FisheyeEffect, GlitchEffect,
// ColorCorrectionRamp, (Pixelate), Grayscale, Levels, Wiggle, Colorful's Glitch, RGBSplit, BrightnessContrastGamma,
// AnalogTV, LensDistortionBlur (and LoFiPalette in 8-5). The merged pass runs last, so the effects before Grayscale (a
// pulse's sun shafts, Blur and Fisheye) keep their place. It takes over only while no effect between or after them is
// enabled; otherwise the game's passes run, and an MRB_GPU delirium line names the effect, once per type: Levels (a
// flashbang), RGBSplit (Nekro's ending), LensDistortionBlur and PerfGpuBerserk's pass (Berserk, unless PerfGpuBerserk
// takes it over and its pass sits before this one: then both merged passes run, Berserk's first), AnalogTV (the CRT
// option: a player with DISPLAY at CRT keeps the game's passes, and 30 fps, through Delirium). BrightnessContrastGamma
// (on while the GAMMA option isn't 100) is applied in the pass instead, last, as the game does, and is disabled for that
// render with the others.
// The settings the game animates are read every frame: Wiggle's Timer, Frequency and Amplitude (Wiggle's Update advances
// Timer, Delirium fades Frequency, CameraZoom lowers Amplitude by 0.1/s through the bad ending's final death), Grayscale's Amount. The others
// (Wiggle's Mode, Grayscale's weights, BrightnessContrastGamma's) every 30 frames, at the start of each take-over and
// when BrightnessContrastGamma comes on (reflection boxes each value read).
// If the pass can't be drawn on a camera (SetPass fails, or anything throws while taking over or drawing), the frame is
// copied as it is, that camera goes back to the game's passes for the rest of the scene (a new camera, in the next
// scene, tries again), and one MRB_GPU delirium line says why. A build whose Wiggle shader lacks the pass turns the
// switch to game for the session, until lights.txt sets it again.
// The pass is a third Pass in the game's own SubShader of Hidden/Colorful/Wiggle (tools/shaders/vita_gpu.py), drawn
// with SetPass(2). (A SubShader of its own at a lower LOD, chosen with Shader.maximumLOD, the route PerfGpuBerserk used
// before 2026-11-29, drew a plain copy in Vita3K: no wave, no grayscale. Berserk's passes are now in the game's
// SubShader of LensDistortionBlur too.) The material is made once per camera and destroyed with the camera;
// the grid is drawn as triangle strips in GL's immediate mode, as Blit draws its quad.
namespace MrbCompat
{
    public class PerfGpuDelirium : MonoBehaviour
    {
        public const int Pass = 2;  // the merged pass's index in the build's Hidden/Colorful/Wiggle (tools/shaders/vita_gpu.py)
        public const int DefaultGrid = 40;
        static bool registered;
        static string mode = "game";
        static int gridColumns = DefaultGrid;
        static string testShader;  // -mrb-gpu-delirium-test-shader <name>: test aid, another shader's pass 0 over the grid
        static bool loggedPass;
        static Type wiggleType, grayType, bcgType;
        static FieldInfo wiggleShader, wiggleMode, wiggleTimer, wiggleFrequency, wiggleAmplitude;
        static FieldInfo grayRed, grayGreen, grayBlue, grayAmount;
        static FieldInfo bcgBrightness, bcgContrast, bcgCoeff, bcgGamma;
        static bool looked;
        static readonly HashSet<Type> skipped = new HashSet<Type>();  // the types a fallback was logged for

        class Taken
        {
            public Camera camera;
            public Behaviour wiggle, gray, bcg;
            public bool grayOn, bcgOn, active, failed;
            // Settings read every 30 frames (ReadSlow), and when the take-over starts or BrightnessContrastGamma comes on.
            public int slowAt = -1000;
            public bool slowBcgOn, complex;
            public Color weights;
            public bool bcgNeutral = true;
            public Vector3 bcgValues, coeffs;
            public MonoBehaviour[] behaviours;
            public int checkedAt = -1000;
            public PerfGpuDelirium pass;
        }

        static readonly Dictionary<int, Taken> cameras = new Dictionary<int, Taken>();
        static bool wasActive;
        static int activeState = -1;

        internal static void Apply(PerfGpu.Settings settings)
        {
            mode = settings != null ? settings.delirium : "game";
            testShader = settings != null ? settings.deliriumTestShader : null;
            int columns = settings != null ? settings.deliriumGrid : DefaultGrid;
            gridColumns = columns;
            if (registered) return;
            registered = true;
            Camera.onPreCull += PreCull;
        }

        static void LookUp()
        {
            if (looked) return;
            looked = true;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (wiggleType == null) wiggleType = assembly.GetType("Colorful.Wiggle", false);
                if (grayType == null) grayType = assembly.GetType("Colorful.Grayscale", false);
                if (bcgType == null) bcgType = assembly.GetType("Colorful.BrightnessContrastGamma", false);
            }
            BindingFlags f = BindingFlags.Public | BindingFlags.Instance;
            if (wiggleType != null)
            {
                wiggleShader = wiggleType.GetField("Shader", f);
                wiggleMode = wiggleType.GetField("Mode", f);
                wiggleTimer = wiggleType.GetField("Timer", f);
                wiggleFrequency = wiggleType.GetField("Frequency", f);
                wiggleAmplitude = wiggleType.GetField("Amplitude", f);
                if (wiggleShader == null || wiggleMode == null || wiggleTimer == null || wiggleFrequency == null || wiggleAmplitude == null) wiggleType = null;
            }
            if (grayType != null)
            {
                grayRed = grayType.GetField("RedLuminance", f);
                grayGreen = grayType.GetField("GreenLuminance", f);
                grayBlue = grayType.GetField("BlueLuminance", f);
                grayAmount = grayType.GetField("Amount", f);
                // Without them Grayscale isn't taken over: it stays the game's pass, before Wiggle's place, so the
                // order still holds.
                if (grayRed == null || grayGreen == null || grayBlue == null || grayAmount == null) grayType = null;
            }
            if (bcgType != null)
            {
                bcgBrightness = bcgType.GetField("Brightness", f);
                bcgContrast = bcgType.GetField("Contrast", f);
                bcgCoeff = bcgType.GetField("ContrastCoeff", f);
                bcgGamma = bcgType.GetField("Gamma", f);
                if (bcgBrightness == null || bcgContrast == null || bcgCoeff == null || bcgGamma == null) bcgType = null;
            }
            Debug.Log("MRB_GPU delirium types: BrightnessContrastGamma " + (bcgType != null) + ", Wiggle " + (wiggleType != null) + ", Grayscale " + (grayType != null));
        }

        static Taken For(Camera camera)
        {
            Taken t;
            int id = camera.GetInstanceID();
            if (cameras.TryGetValue(id, out t) && t.camera != null) return t;
            if (cameras.Count > 16) cameras.Clear();
            t = new Taken { camera = camera };
            if (wiggleType != null) t.wiggle = camera.GetComponent(wiggleType) as Behaviour;
            if (grayType != null) t.gray = camera.GetComponent(grayType) as Behaviour;
            if (bcgType != null) t.bcg = camera.GetComponent(bcgType) as Behaviour;
            cameras[id] = t;
            return t;
        }

        static readonly Dictionary<Type, bool> effects = new Dictionary<Type, bool>();

        static bool IsEffect(Type type)
        {
            bool effect;
            if (!effects.TryGetValue(type, out effect))
                effects[type] = effect = type.GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
            return effect;
        }

        // Whether a comes before b among the behaviours (b missing: yes).
        static bool Before(MonoBehaviour[] behaviours, MonoBehaviour a, MonoBehaviour b)
        {
            int ia = Array.IndexOf(behaviours, a), ib = Array.IndexOf(behaviours, b);
            return ia >= 0 && (ib < 0 || ia < ib);
        }

        // PerfGpuBerserk: whether b is this camera's Wiggle, or its Grayscale with Wiggle on, and this switch is set to take
        // them over (its pass then draws after Berserk's, in the game's order). A camera that fell back to the game's passes
        // after an error (rest of the scene) isn't known here: Berserk's ramp then runs after the game's grayscale.
        internal static bool TakesOver(MonoBehaviour b)
        {
            if (mode == "game" || b == null) return false;
            Type type = b.GetType();
            if (type == wiggleType) return true;
            if (type != grayType || wiggleType == null) return false;
            // Grayscale alone (a player's death) isn't taken over: only with Wiggle on (Delirium).
            Behaviour wiggle = b.GetComponent(wiggleType) as Behaviour;
            return wiggle != null && wiggle.enabled;
        }

        // An enabled image effect after Wiggle (or after Grayscale, when that is on) in the camera's order: the merged
        // pass, which runs last, would change the order. Null when there is none. BrightnessContrastGamma after them is
        // taken into the pass instead (t.bcgOn).
        static Behaviour After(Taken t)
        {
            // The camera's behaviours, read again once a second (components are added at run time: this pass, Berserk's).
            if (t.behaviours == null || Time.frameCount - t.checkedAt > 60)
            {
                t.behaviours = t.camera.GetComponents<MonoBehaviour>();
                t.checkedAt = Time.frameCount;
            }
            int first = -1;
            for (int i = 0; i < t.behaviours.Length; i++)
            {
                MonoBehaviour b = t.behaviours[i];
                if (ReferenceEquals(b, t.wiggle) || (t.grayOn && ReferenceEquals(b, t.gray)))
                {
                    first = i;
                    break;
                }
            }
            t.bcgOn = false;
            if (first < 0) return null;
            for (int i = first + 1; i < t.behaviours.Length; i++)
            {
                MonoBehaviour b = t.behaviours[i];
                if (b == null || ReferenceEquals(b, t.wiggle) || ReferenceEquals(b, t.gray) || ReferenceEquals(b, t.pass)) continue;
                if (!b.enabled || !IsEffect(b.GetType())) continue;
                // Berserk (PerfGpuBerserk) taking over: the game's lens blur doesn't draw this render, and Berserk's pass,
                // added at the camera's first render, sits before this one, so it draws first: glitch and ramp, then this
                // pass's grayscale, as the game orders them (only Berserk's blur and the wiggle trade places; both only move
                // pixels). Berserk's pass after this one would apply the ramp after the grayscale: the game's passes then.
                if (PerfGpuBerserk.IsLens(b) && PerfGpuBerserk.WillTakeOver(t.camera)) continue;
                if (b is PerfGpuBerserk && (t.pass == null || Before(t.behaviours, b, t.pass))) continue;
                if (ReferenceEquals(b, t.bcg))
                {
                    t.bcgOn = true;
                    continue;
                }
                return b;
            }
            return null;
        }

        static void PreCull(Camera camera)
        {
            if (mode == "game") return;
            Taken t = null;
            bool took = false;
            try
            {
                LookUp();
                if (wiggleType == null) return;
                t = For(camera);
                if (t.failed || t.wiggle == null || !t.wiggle.enabled) return;
                t.grayOn = t.gray != null && t.gray.enabled;
                Behaviour after = After(t);
                if (after != null)
                {
                    if (skipped.Add(after.GetType()))
                        Debug.Log("MRB_GPU delirium: " + after.GetType().Name + " is on after Wiggle on " + camera.name + "; the game's passes while it is");
                    return;
                }
                Shader shader = testShader != null ? Shader.Find(testShader) : wiggleShader.GetValue(t.wiggle) as Shader;
                if (shader == null) return;
                if (t.pass == null)
                {
                    t.pass = camera.gameObject.AddComponent<PerfGpuDelirium>();
                    t.pass.enabled = false;  // only for the renders it takes over (RestoreAtEnd turns it off again)
                    t.pass.hideFlags = HideFlags.HideAndDontSave;
                    t.behaviours = null;
                }
                if (!t.pass.Prepare(t, shader))
                {
                    // A build whose Wiggle shader lacks the merged pass: the game's passes.
                    Debug.LogWarning("MRB_GPU delirium: " + shader.name + " has no merged pass (pass " + Pass + "); game");
                    mode = "game";
                    return;
                }
                if (!wasActive || t.bcgOn != t.slowBcgOn || Time.frameCount - t.slowAt >= 30) ReadSlow(t);
                took = !t.active;
                t.wiggle.enabled = false;
                if (t.grayOn) t.gray.enabled = false;
                if (t.bcgOn) t.bcg.enabled = false;
                t.pass.enabled = true;
                if (!t.active) t.pass.StartCoroutine(t.pass.RestoreAtEnd(t));
                t.active = true;
                took = false;
                // A line at each change of what is taken over (no string built in the other frames).
                int state = (mode == "merged" ? 1 : 2) + (t.grayOn ? 4 : 0) + (t.bcgOn ? 8 : 0) + (t.complex ? 16 : 0);
                if (!wasActive || state != activeState)
                {
                    wasActive = true;
                    activeState = state;
                    Debug.Log("MRB_GPU delirium " + mode + " on " + camera.name + (mode == "merged" ? " (grid " + gridColumns + "x" + Rows(gridColumns) + ")" : "") +
                              " wiggle " + (t.complex ? "Complex" : "Simple") + ", grayscale " + t.grayOn + ", brightness-contrast-gamma " + t.bcgOn);
                }
            }
            catch (Exception exception)
            {
                if (t == null)
                {
                    // Before any camera (the types' lookup): off for the session.
                    Debug.LogError("MRB_GPU delirium failed: " + exception);
                    mode = "game";
                    return;
                }
                // This camera only. If the take-over stopped half way (no RestoreAtEnd started), the game's flags
                // come back now; the game's passes draw this render.
                if (took)
                {
                    if (t.wiggle != null) t.wiggle.enabled = true;
                    if (t.gray != null && t.grayOn) t.gray.enabled = true;
                    if (t.bcg != null && t.bcgOn) t.bcg.enabled = true;
                }
                if (t.pass != null && !t.active) t.pass.enabled = false;
                Fail(t, exception.ToString());
            }
        }

        // The game's flags back, as they were before the take-over, once every camera has rendered.
        System.Collections.IEnumerator RestoreAtEnd(Taken t)
        {
            yield return new WaitForEndOfFrame();
            t.active = false;
            if (t.wiggle != null) t.wiggle.enabled = true;
            if (t.gray != null && t.grayOn) t.gray.enabled = true;
            if (t.bcg != null && t.bcgOn) t.bcg.enabled = true;
            enabled = false;
        }

        internal static void FrameEnd()
        {
            if (!wasActive) return;
            bool any = false;
            foreach (Taken t in cameras.Values)
                if (t.wiggle != null && t.wiggle.enabled) any = true;
            if (!any || mode == "game")
            {
                wasActive = false;
                activeState = -1;
                Debug.Log("MRB_GPU delirium " + mode + " off");
            }
        }

        static int Rows(int columns)
        {
            return Mathf.Max(1, Mathf.RoundToInt(columns * 9f / 16f));
        }

        // ---- the pass (one per camera, enabled only for the renders it takes over)

        Material material;
        Shader shader;
        Taken taken;

        bool Prepare(Taken t, Shader s)
        {
            taken = t;
            if (material == null || material.shader != s)
            {
                if (material != null) Destroy(material);
                material = new Material(s);
                material.hideFlags = HideFlags.HideAndDontSave;
            }
            shader = s;
            // The game's Wiggle has two passes (Simple, Complex); the build's has the merged pass after them.
            return testShader != null || material.passCount > Pass;
        }

        // The settings the game doesn't animate: Wiggle's Mode, Grayscale's weights,
        // BrightnessContrastGamma's values (and whether they are neutral, its plain copy).
        static void ReadSlow(Taken t)
        {
            t.slowAt = Time.frameCount;
            t.slowBcgOn = t.bcgOn;
            t.complex = Convert.ToInt32(wiggleMode.GetValue(t.wiggle)) == 1;
            t.weights = new Color(0.299f, 0.587f, 0.114f, 0f);
            if (t.gray != null)
                t.weights = new Color((float)grayRed.GetValue(t.gray), (float)grayGreen.GetValue(t.gray), (float)grayBlue.GetValue(t.gray), 0f);
            t.bcgNeutral = true;
            if (t.bcgOn && t.bcg != null)
            {
                float brightness = (float)bcgBrightness.GetValue(t.bcg), contrast = (float)bcgContrast.GetValue(t.bcg), gamma = (float)bcgGamma.GetValue(t.bcg);
                t.bcgNeutral = brightness == 0f && contrast == 0f && gamma == 1f;
                t.bcgValues = new Vector3((brightness + 100f) * 0.01f, (contrast + 100f) * 0.01f, 1f / gamma);
                t.coeffs = (Vector3)bcgCoeff.GetValue(t.bcg);
            }
        }

        // The pass couldn't be drawn: this camera keeps the game's passes for the rest of the scene (a new camera, in the
        // next scene, tries again).
        static void Fail(Taken t, string why)
        {
            if (t.failed) return;
            t.failed = true;
            Debug.LogError("MRB_GPU delirium failed on " + (t.camera != null ? t.camera.name : "?") + ", the game's passes from now on: " + why);
        }

        void OnDestroy()
        {
            if (material != null) Destroy(material);
            material = null;
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            Taken t = taken;
            bool drawn = false;
            if (material != null && shader != null && t != null && t.wiggle != null && !t.failed)
            {
                bool pushed = false;
                try
                {
                    drawn = Draw(t, source, destination, ref pushed);
                    if (!drawn) Fail(t, "SetPass(" + (testShader != null ? 0 : Pass) + ") returned false");
                }
                catch (Exception exception)
                {
                    Fail(t, exception.ToString());
                    drawn = false;
                }
                finally
                {
                    if (pushed) GL.PopMatrix();
                }
            }
            // Nothing drawn: the frame as it is (this frame without the effects; the next ones are the game's).
            if (!drawn) Graphics.Blit(source, destination);
        }

        bool Draw(Taken t, RenderTexture source, RenderTexture destination, ref bool pushed)
        {
            // Wiggle.OnRenderImage's parameters (Timer is advanced by its Update while it is enabled).
            float timer = (float)wiggleTimer.GetValue(t.wiggle), frequency = (float)wiggleFrequency.GetValue(t.wiggle);
            float amplitude = (float)wiggleAmplitude.GetValue(t.wiggle);
            material.SetVector("_Params", new Vector4(frequency, amplitude, timer * (t.complex ? 0.1f : 1f), 0f));
            // Grayscale.OnRenderImage's: a plain copy while Amount is 0 or below.
            float amount = t.grayOn && t.gray != null ? Mathf.Max(0f, (float)grayAmount.GetValue(t.gray)) : 0f;
            material.SetVector("_MrbGray", new Vector4(t.weights.r, t.weights.g, t.weights.b, amount));
            // BrightnessContrastGamma.OnRenderImage's, when it is on after them: a plain copy while neutral.
            bool bcg = t.bcgOn && !t.bcgNeutral;
            if (bcg)
            {
                material.SetVector("_MrbBCG", new Vector4(t.bcgValues.x, t.bcgValues.y, t.bcgValues.z, 0f));
                material.SetVector("_MrbCoeffs", new Vector4(t.coeffs.x, t.coeffs.y, t.coeffs.z, 0f));
            }
            Keyword("MRB_DELIRIUM_BCG", bcg);
            Keyword("MRB_WIGGLE_SIMPLE", !t.complex);
            Keyword("MRB_DELIRIUM_PIXEL", mode == "pixel");
            material.SetTexture("_MainTex", source);

            // As Graphics.Blit draws its quad, in GL's immediate mode: Graphics.DrawMeshNow ignores GL.LoadOrtho and
            // draws with the camera's matrices (nothing on the screen, on the PC copy and in Vita3K).
            // In Unity 2018.2, GL.LoadOrtho MUST precede material.SetPass so SetPass binds the ortho VP matrix
            // instead of the camera's world projection (which shrinks the 0..1 quad into a tiny box on a black screen).
            RenderTexture.active = destination;
            if (destination == null && t.camera != null) GL.Viewport(t.camera.pixelRect);
            GL.PushMatrix();
            pushed = true;
            GL.LoadOrtho();
            bool passed = material.SetPass(testShader != null ? 0 : Pass);
            if (!loggedPass)
            {
                loggedPass = true;
                Debug.Log("MRB_GPU delirium pass: SetPass " + passed + ", grid " + gridColumns + "x" + Rows(gridColumns) +
                          ", source " + source.width + "x" + source.height + " " + source.format +
                          ", destination " + (destination == null ? "screen" : destination.width + "x" + destination.height) +
                          (t.camera != null ? ", camera " + t.camera.pixelRect : "") + ", shader " + shader.name);
            }
            if (!passed) return false;
            Strips();
            return true;
        }

        void Keyword(string name, bool on)
        {
            if (on) material.EnableKeyword(name);
            else material.DisableKeyword(name);
        }

        // The grid, a triangle strip per row, with Blit's texture coordinates (the position, 0..1). Taking the uv from
        // the position in the shader instead read a constant on the PS Vita (Vita3K): its immediate mode hands the
        // vertex program other coordinates.
        static void Strips()
        {
            int columns = Mathf.Max(1, gridColumns), rows = Rows(columns);
            for (int y = 0; y < rows; y++)
            {
                float v0 = (float)y / rows, v1 = (float)(y + 1) / rows;
                GL.Begin(GL.TRIANGLE_STRIP);
                for (int x = 0; x <= columns; x++)
                {
                    float u = (float)x / columns;
                    GL.TexCoord2(u, v1);
                    GL.Vertex3(u, v1, 0f);
                    GL.TexCoord2(u, v0);
                    GL.Vertex3(u, v0, 0f);
                }
                GL.End();
            }
        }
    }
}
