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
// and Wiggle's own Update (which advances its timer) see the game's state. The merged pass runs last, so it takes over
// only while no other image effect after them on the camera is enabled (a pulse's Blur or Fisheye, Berserk); then the
// game's passes run, and an MRB_GPU delirium line names the effect, once per type. BrightnessContrastGamma (on while the
// GAMMA option isn't 100) comes after them in every scene: the pass applies it too, last, as the game does, and it is
// disabled for that render with the others.
// The pass is a SubShader at LOD 100 of the game's Hidden/Colorful/Wiggle (tools/shaders/vita_gpu.py, tag
// MrbDelirium), chosen with Shader.maximumLOD from the take-over to the end of the frame. Nothing is released: the material is made once and
// kept; the grid is drawn as triangle strips in GL's immediate mode, as Blit draws its quad.
namespace MrbCompat
{
    public class PerfGpuDelirium : MonoBehaviour
    {
        public const int MergedLod = 100;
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
        static readonly HashSet<string> skipped = new HashSet<string>();

        class Taken
        {
            public Camera camera;
            public Behaviour wiggle, gray, bcg;
            public bool grayOn, bcgOn, active;
            public MonoBehaviour[] behaviours;
            public int checkedAt = -1000;
            public PerfGpuDelirium pass;
        }

        static readonly Dictionary<int, Taken> cameras = new Dictionary<int, Taken>();
        static bool wasActive;
        static string activeWhat;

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
            }
            if (grayType != null)
            {
                grayRed = grayType.GetField("RedLuminance", f);
                grayGreen = grayType.GetField("GreenLuminance", f);
                grayBlue = grayType.GetField("BlueLuminance", f);
                grayAmount = grayType.GetField("Amount", f);
            }
            if (bcgType != null)
            {
                bcgBrightness = bcgType.GetField("Brightness", f);
                bcgContrast = bcgType.GetField("Contrast", f);
                bcgCoeff = bcgType.GetField("ContrastCoeff", f);
                bcgGamma = bcgType.GetField("Gamma", f);
                if (bcgBrightness == null || bcgContrast == null || bcgCoeff == null || bcgGamma == null) bcgType = null;
            }
            Debug.Log("MRB_GPU delirium types: BrightnessContrastGamma " + (bcgType != null) + ", Wiggle " + (wiggleType != null && wiggleShader != null && wiggleMode != null && wiggleTimer != null &&
                      wiggleFrequency != null && wiggleAmplitude != null) + ", Grayscale " + (grayType != null && grayAmount != null && grayRed != null));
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
            try
            {
                LookUp();
                if (wiggleType == null || wiggleShader == null || wiggleMode == null || wiggleTimer == null) return;
                Taken t = For(camera);
                if (t.wiggle == null || !t.wiggle.enabled) return;
                t.grayOn = t.gray != null && t.gray.enabled;
                Behaviour after = After(t);
                if (after != null)
                {
                    if (skipped.Add(after.GetType().Name))
                        Debug.Log("MRB_GPU delirium: " + after.GetType().Name + " is on after Wiggle on " + camera.name + "; the game's passes while it is");
                    return;
                }
                Shader shader = testShader != null ? Shader.Find(testShader) : wiggleShader.GetValue(t.wiggle) as Shader;
                if (shader == null) return;
                if (t.pass == null)
                {
                    t.pass = camera.gameObject.AddComponent<PerfGpuDelirium>();
                    t.pass.hideFlags = HideFlags.HideAndDontSave;
                    t.behaviours = null;
                }
                if (!t.pass.Prepare(t, shader))
                {
                    // A build whose Wiggle shader lacks the merged SubShader: the game's passes.
                    Debug.LogWarning("MRB_GPU delirium: " + shader.name + " has no merged SubShader (LOD " + MergedLod + "); game");
                    mode = "game";
                    return;
                }
                t.wiggle.enabled = false;
                if (t.grayOn) t.gray.enabled = false;
                if (t.bcgOn) t.bcg.enabled = false;
                t.pass.enabled = true;
                if (!t.active) t.pass.StartCoroutine(t.pass.RestoreAtEnd(t));
                t.active = true;
                string what = mode + " on " + camera.name + (mode == "merged" ? " (grid " + gridColumns + "x" + Rows(gridColumns) + ")" : "") +
                              " wiggle " + wiggleMode.GetValue(t.wiggle) + ", grayscale " + t.grayOn + ", brightness-contrast-gamma " + t.bcgOn;
                if (!wasActive || what != activeWhat)
                {
                    wasActive = true;
                    activeWhat = what;
                    Debug.Log("MRB_GPU delirium " + what);
                }
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_GPU delirium failed: " + exception);
                mode = "game";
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
            if (lowered != null) lowered.maximumLOD = lowerBefore;
            lowered = null;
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
                activeWhat = null;
                Debug.Log("MRB_GPU delirium " + mode + " off");
            }
        }

        static int Rows(int columns)
        {
            return Mathf.Max(1, Mathf.RoundToInt(columns * 9f / 16f));
        }

        // ---- the pass (one per camera, enabled only for the renders it takes over)

        Material material;
        Shader shader, lowered;
        int lowerBefore;
        Taken taken;

        bool Prepare(Taken t, Shader s)
        {
            taken = t;
            if (material == null || material.shader != s)
            {
                material = new Material(s);
                material.hideFlags = HideFlags.HideAndDontSave;
            }
            shader = s;
            if (testShader != null) return true;
            // The shader's maximumLOD stays at the pass's LOD until the end of the frame (RestoreAtEnd), as
            // PerfGpuBerserk does: lowered and put back around the draw alone, SetPass still took the game's SubShader
            // (its pass 0, the Simple wiggle), so the grayscale and the Complex wave were missing.
            int before = s.maximumLOD;
            s.maximumLOD = MergedLod;
            if (material.GetTag("MrbDelirium", false) != "1")
            {
                s.maximumLOD = before;
                return false;
            }
            if (lowered == null) lowerBefore = before;
            lowered = s;
            return true;
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            Taken t = taken;
            if (material == null || shader == null || t == null || t.wiggle == null)
            {
                Graphics.Blit(source, destination);
                return;
            }
            // Wiggle.OnRenderImage's parameters (Timer is advanced by its Update while it is enabled).
            bool complex = Convert.ToInt32(wiggleMode.GetValue(t.wiggle)) == 1;
            float timer = (float)wiggleTimer.GetValue(t.wiggle);
            material.SetVector("_Params", new Vector4((float)wiggleFrequency.GetValue(t.wiggle), (float)wiggleAmplitude.GetValue(t.wiggle), timer * (complex ? 0.1f : 1f), 0f));
            // Grayscale.OnRenderImage's: a plain copy while Amount is 0 or below.
            float amount = 0f;
            Vector3 weights = new Vector3(0.299f, 0.587f, 0.114f);
            if (t.grayOn && t.gray != null)
            {
                amount = Mathf.Max(0f, (float)grayAmount.GetValue(t.gray));
                weights = new Vector3((float)grayRed.GetValue(t.gray), (float)grayGreen.GetValue(t.gray), (float)grayBlue.GetValue(t.gray));
            }
            material.SetVector("_MrbGray", new Vector4(weights.x, weights.y, weights.z, amount));
            // BrightnessContrastGamma.OnRenderImage's, when it is on after them: a plain copy while neutral.
            bool bcg = false;
            if (t.bcgOn && t.bcg != null)
            {
                float brightness = (float)bcgBrightness.GetValue(t.bcg), contrast = (float)bcgContrast.GetValue(t.bcg), gamma = (float)bcgGamma.GetValue(t.bcg);
                if (brightness != 0f || contrast != 0f || gamma != 1f)
                {
                    bcg = true;
                    material.SetVector("_MrbBCG", new Vector4((brightness + 100f) * 0.01f, (contrast + 100f) * 0.01f, 1f / gamma, 0f));
                    material.SetVector("_MrbCoeffs", (Vector3)bcgCoeff.GetValue(t.bcg));
                }
            }
            if (bcg) material.EnableKeyword("MRB_DELIRIUM_BCG");
            else material.DisableKeyword("MRB_DELIRIUM_BCG");
            if (complex) material.DisableKeyword("MRB_WIGGLE_SIMPLE");
            else material.EnableKeyword("MRB_WIGGLE_SIMPLE");
            if (mode == "pixel") material.EnableKeyword("MRB_DELIRIUM_PIXEL");
            else material.DisableKeyword("MRB_DELIRIUM_PIXEL");
            material.SetTexture("_MainTex", source);

            // As Graphics.Blit draws its quad, in GL's immediate mode: Graphics.DrawMeshNow ignores GL.LoadOrtho and
            // draws with the camera's matrices (nothing on the screen, on the PC copy and in Vita3K).
            RenderTexture.active = destination;
            if (destination == null && t.camera != null) GL.Viewport(t.camera.pixelRect);
            GL.PushMatrix();
            GL.LoadOrtho();
            bool passed = material.SetPass(0);
            Strips();
            GL.PopMatrix();
            if (!loggedPass)
            {
                loggedPass = true;
                Debug.Log("MRB_GPU delirium pass: SetPass " + passed + ", grid " + gridColumns + "x" + Rows(gridColumns) + ", source " + source.width + "x" + source.height + " " + source.format +
                          ", destination " + (destination == null ? "screen" : destination.width + "x" + destination.height) +
                          (t.camera != null ? ", camera " + t.camera.pixelRect : "") + ", shader " + shader.name);
            }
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
