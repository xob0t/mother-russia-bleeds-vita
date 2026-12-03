using System;
using UnityEngine;

// -mrb-gpu-res native|<w>x<h>|<scale> (docs/gpu.md): the main camera renders into a render texture of that size, and a
// presenting camera, right after it, draws the texture over the screen area the main camera had (one textured quad,
// point or bilinear, -mrb-gpu-res-filter). The main camera's ScreenSpaceCamera canvases (the HUD, the menus) render
// into the texture with it, at its resolution. Its rect, which CameraZoom letterboxes to 16:9 (960x540 of 960x544),
// becomes the whole texture while scaled, and the presenter clears the rest of the screen to black. The canvases'
// CanvasScalers are adjusted so the UI keeps its size on screen (ScaleCanvases).
// Graphics.Blit to null can't present here: with Camera.main rendering to a texture, Unity sends a null destination
// to that texture. So the presenter draws the quad in its OnPostRender with Graphics.DrawTexture.
namespace MrbCompat
{
    public class PerfGpuRes : MonoBehaviour
    {
        static PerfGpuRes presenter;
        static Camera main;
        static RenderTexture texture;
        static Rect gameRect = new Rect(0f, 0f, 1f, 1f);
        static Material material;
        static string described = "native";
        static string activeScene;
        static int steadyFrames;
        static bool skipCached, skipResult;

        public static string Described
        {
            get { return described; }
        }

        // Camera.WorldToScreenPoint returns pixels of the camera's render target (480x270 while scaled), not of the
        // screen (960x544). Game code (CinematicDialog, PlayerTaunt, GameManager) divides by Screen.width/height, so
        // scaled cameras shift dialogue and taunt bubbles halfway left/down. Map via viewport + gameRect instead.
        public static Vector3 WorldToScreenPoint(Camera camera, Vector3 position)
        {
            if (camera == null) return Vector3.zero;
            if (camera == main && texture != null)
            {
                Vector3 vp = camera.WorldToViewportPoint(position);
                return new Vector3(
                    (gameRect.x + vp.x * gameRect.width) * Screen.width,
                    (gameRect.y + vp.y * gameRect.height) * Screen.height,
                    vp.z);
            }
            return camera.WorldToScreenPoint(position);
        }

        internal static void SettingsChanged()
        {
            steadyFrames = 0;
            skipCached = false;
        }

        internal static void SceneLoaded()
        {
            // The scene's camera is a new one; the old one went with its scene, and its canvases with it (a canvas kept
            // across scenes, such as the game's _Global, stays scaled and stays listed).
            main = null;
            steadyFrames = 0;
            skipCached = false;
            activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            nextPixelScale = 0f;
            nextCanvasScan = 0f;
            pendingCanvases.Clear();
            pendingIds.Clear();
            var gone = new System.Collections.Generic.List<int>();
            foreach (var pair in canvases)
                if (pair.Value.canvas == null) gone.Add(pair.Key);
            foreach (int id in gone) canvases.Remove(id);
        }

        internal static void Update(PerfGpu.Settings settings)
        {
            try
            {
                if (settings == null || !settings.Scaled)
                {
                    Stop();
                    return;
                }
                if (!skipCached)
                {
                    if (activeScene == null) activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                    string scene = activeScene;
                    skipResult = scene == "Menu" || scene == "Loading" || scene == "Credits" || scene == "EndScore" ||
                                 (settings.resSkip != null && PerfGpu.ContainsAny(scene, settings.resSkip));
                    skipCached = true;
                }
                if (skipResult)
                {
                    Stop();
                    return;
                }
                Camera camera = PerfCache.MainCamera();
                if (steadyFrames >= 30 && (++steadyFrames & 15) != 0 && texture != null && camera == main && camera != null && presenter != null)
                {
                    RenderTexture cur = camera.targetTexture;
                    if (cur == null) camera.targetTexture = texture;
                    else if (cur != texture) goto fullCheck;
                    if (pendingCanvases.Count > 0) CheckPendingCanvases(camera, canvasScale);
                    return;
                }
            fullCheck:
                if (camera == null || (camera.targetTexture != null && camera.targetTexture != texture))
                {
                    // No main camera, or one the game itself renders to a texture: leave it.
                    steadyFrames = 0;
                    if (presenter != null && presenter.cam.enabled) presenter.cam.enabled = false;
                    return;
                }
                if (camera != main)
                {
                    if (main != null) Release(main);
                    main = camera;
                    gameRect = camera.rect;
                    steadyFrames = 0;
                }
                // CameraZoom.Start sets the rect after the scene loads; take the game's latest as the area to present to.
                Rect camRect = camera.rect;
                if (camRect.x != 0f || camRect.y != 0f || camRect.width != 1f || camRect.height != 1f)
                {
                    gameRect = camRect;
                    camera.rect = new Rect(0f, 0f, 1f, 1f);
                }
                int width, height;
                if (settings.width > 0)
                {
                    width = settings.width;
                    height = settings.height;
                }
                else
                {
                    float scale = settings.pixel ? PixelScale() : settings.scale;
                    width = Mathf.Max(64, Mathf.RoundToInt(Screen.width * gameRect.width * scale));
                    height = Mathf.Max(64, Mathf.RoundToInt(Screen.height * gameRect.height * scale));
                }
                FilterMode filter = settings.filter == "point" ? FilterMode.Point : FilterMode.Bilinear;
                if (texture == null || texture.width != width || texture.height != height)
                {
                    if (texture != null)
                    {
                        camera.targetTexture = null;
                        texture.Release();
                        UnityEngine.Object.Destroy(texture);
                    }
                    // 24-bit depth gives a stencil buffer too (the game's Sprites/Stencil Mask shaders).
                    texture = new RenderTexture(width, height, 24, RenderTextureFormat.Default);
                    texture.name = "MrbGameView";
                    texture.filterMode = filter;
                    texture.Create();
                    described = width + "x" + height + " " + filter;
                    Debug.Log("MRB_GPU res " + width + "x" + height + " (screen " + Screen.width + "x" + Screen.height + ", game rect " + gameRect + ") " + filter);
                }
                else if (texture.filterMode != filter)
                {
                    texture.filterMode = filter;
                    described = width + "x" + height + " " + filter;
                }
                if (camera.targetTexture != texture) camera.targetTexture = texture;
                ScaleCanvases(camera, (float)width / (Screen.width * gameRect.width));
                Presenter().Show(camera.depth);
                if (steadyFrames < 30) steadyFrames++;
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_GPU res failed: " + exception);
                Stop();
            }
        }

        // Unity 5.3's CanvasScaler sizes a canvas from Screen.width/height, not from its camera's target, so a
        // ScreenSpaceCamera canvas on the scaled camera would come out 1/scale too large: its scaler's reference
        // resolution (or its scale factor) is scaled to match while the camera renders to the texture.
        class CanvasOriginal
        {
            public Canvas canvas;
            public UnityEngine.UI.CanvasScaler scaler;
            public Vector2 reference;
            public float factor;
        }

        static readonly System.Collections.Generic.Dictionary<int, CanvasOriginal> canvases = new System.Collections.Generic.Dictionary<int, CanvasOriginal>();
        // Inactive or non-main-camera root canvases discovered in the scene (e.g. chained CinematicDialog / SkipCanvas
        // / _Loader): checked cheaply every frame so newly activated dialogs scale on Frame 0 instead of drawing 2x.
        static readonly System.Collections.Generic.List<Canvas> pendingCanvases = new System.Collections.Generic.List<Canvas>();
        static readonly System.Collections.Generic.HashSet<int> pendingIds = new System.Collections.Generic.HashSet<int>();
        static PerfFind canvasFind;
        static float nextCanvasScan, canvasScale = 1f;

        static void ScaleOne(Canvas canvas, float scale)
        {
            int id = canvas.GetInstanceID();
            if (canvases.ContainsKey(id)) return;
            CanvasOriginal original = new CanvasOriginal { canvas = canvas, scaler = canvas.GetComponent<UnityEngine.UI.CanvasScaler>() };
            if (original.scaler != null && original.scaler.enabled)
            {
                original.reference = original.scaler.referenceResolution;
                original.factor = original.scaler.scaleFactor;
                if (original.scaler.uiScaleMode == UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize)
                    original.scaler.referenceResolution = original.reference / scale;
                else if (original.scaler.uiScaleMode == UnityEngine.UI.CanvasScaler.ScaleMode.ConstantPixelSize)
                    original.scaler.scaleFactor = original.factor * scale;
                else return;
                // CanvasScaler.Update already ran before PerfGpu.LateUpdate; toggling enabled forces OnEnable->Handle()
                // synchronously so newly activated canvases (CinematicText, SkipCanvas) render at the right scale on Frame 0.
                if (canvas.gameObject.activeInHierarchy)
                {
                    original.scaler.enabled = false;
                    original.scaler.enabled = true;
                }
            }
            else
            {
                original.scaler = null;
                original.factor = canvas.scaleFactor;
                canvas.scaleFactor = original.factor * scale;
            }
            canvases[id] = original;
        }

        static void CheckPendingCanvases(Camera camera, float scale)
        {
            for (int i = pendingCanvases.Count - 1; i >= 0; i--)
            {
                Canvas c = pendingCanvases[i];
                if (c == null)
                {
                    int last = pendingCanvases.Count - 1;
                    pendingCanvases[i] = pendingCanvases[last];
                    pendingCanvases.RemoveAt(last);
                    continue;
                }
                if (!c.gameObject.activeInHierarchy || !c.isRootCanvas || c.renderMode != RenderMode.ScreenSpaceCamera || c.worldCamera != camera) continue;
                ScaleOne(c, scale);
                pendingIds.Remove(c.GetInstanceID());
                int end = pendingCanvases.Count - 1;
                pendingCanvases[i] = pendingCanvases[end];
                pendingCanvases.RemoveAt(end);
            }
        }

        static void ScaleCanvases(Camera camera, float scale)
        {
            // Restore any canvas that PerfUi (or the game) moved out of ScreenSpaceCamera into Overlay,
            // so Overlay canvases never get stuck with a scaled-down referenceResolution.
            if (canvases.Count > 0)
            {
                System.Collections.Generic.List<int> moved = null;
                foreach (var pair in canvases)
                {
                    Canvas c = pair.Value.canvas;
                    if (c == null || c.renderMode != RenderMode.ScreenSpaceCamera || c.worldCamera != camera)
                    {
                        if (moved == null) moved = new System.Collections.Generic.List<int>();
                        moved.Add(pair.Key);
                    }
                }
                if (moved != null)
                    foreach (int id in moved) RestoreOne(id);
            }
            float now = Time.realtimeSinceStartup;
            if (now < nextCanvasScan && scale == canvasScale)
            {
                if (pendingCanvases.Count > 0) CheckPendingCanvases(camera, scale);
                return;
            }
            nextCanvasScan = now + 2f;
            if (scale != canvasScale) RestoreCanvases();
            canvasScale = scale;
            pendingCanvases.Clear();
            pendingIds.Clear();
            if (PerfFind.Enabled)
            {
                if (canvasFind == null) canvasFind = new PerfFind(typeof(Canvas));
                foreach (Component c in canvasFind.All())
                {
                    Canvas cv = c as Canvas;
                    if (cv == null || !cv.isRootCanvas) continue;
                    int id = cv.GetInstanceID();
                    if (canvases.ContainsKey(id)) continue;
                    if (cv.gameObject.activeInHierarchy && cv.renderMode == RenderMode.ScreenSpaceCamera && cv.worldCamera == camera)
                        ScaleOne(cv, scale);
                    else if ((!cv.gameObject.activeInHierarchy || cv.renderMode == RenderMode.ScreenSpaceCamera) && pendingIds.Add(id))
                        pendingCanvases.Add(cv);
                }
            }
            else
            {
                foreach (Canvas canvas in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (!canvas.isRootCanvas || canvas.renderMode != RenderMode.ScreenSpaceCamera || canvas.worldCamera != camera) continue;
                    ScaleOne(canvas, scale);
                }
            }
        }

        internal static void RestoreCanvas(Canvas canvas)
        {
            if (canvas == null) return;
            RestoreOne(canvas.GetInstanceID());
        }

        static void RestoreOne(int id)
        {
            CanvasOriginal original;
            if (!canvases.TryGetValue(id, out original)) return;
            canvases.Remove(id);
            if (original.canvas == null) return;
            if (original.scaler == null) original.canvas.scaleFactor = original.factor;
            else
            {
                if (original.scaler.uiScaleMode == UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize)
                    original.scaler.referenceResolution = original.reference;
                else original.scaler.scaleFactor = original.factor;
                if (original.scaler.enabled && original.canvas.gameObject.activeInHierarchy)
                {
                    original.scaler.enabled = false;
                    original.scaler.enabled = true;
                }
            }
        }

        static void RestoreCanvases()
        {
            foreach (CanvasOriginal original in canvases.Values)
            {
                if (original.canvas == null) continue;
                if (original.scaler == null) original.canvas.scaleFactor = original.factor;
                else if (original.scaler.uiScaleMode == UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize)
                    original.scaler.referenceResolution = original.reference;
                else original.scaler.scaleFactor = original.factor;
            }
            canvases.Clear();
            canvasScale = 1f;
        }

        // The game's art is drawn at 4 texels per art pixel for 1080p with the camera at 5.4: 2 screen pixels per art pixel
        // at 960x544, so 0.5 keeps every art pixel. Unzoomed scenes (CameraZoom.default_size 6.75) show it at 1.6 pixels:
        // 0.625. The size is the scene's default, not the zooms' (fatalities, pulses), so the texture isn't remade.
        static System.Reflection.FieldInfo defaultSize;
        static bool lookedUp;
        static float pixelScale = 0.5f, nextPixelScale;

        static float PixelScale()
        {
            // Read once a second (a boxed float): CameraZoom.Start sets it some frames into a scene.
            if (Time.realtimeSinceStartup < nextPixelScale) return pixelScale;
            nextPixelScale = Time.realtimeSinceStartup + 1f;
            if (!lookedUp)
            {
                lookedUp = true;
                foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type zoom = assembly.GetType("CameraZoom", false);
                    if (zoom == null) continue;
                    defaultSize = zoom.GetField("default_size", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    break;
                }
            }
            float size = defaultSize != null ? (float)defaultSize.GetValue(null) : 5.4f;
            return pixelScale = size > 6f ? 0.625f : 0.5f;
        }

        static void Release(Camera camera)
        {
            RestoreCanvases();
            if (camera == null) return;
            if (camera.targetTexture == texture) camera.targetTexture = null;
            camera.rect = gameRect;
        }

        static void Stop()
        {
            steadyFrames = 0;
            pendingCanvases.Clear();
            pendingIds.Clear();
            if (texture == null && main == null && (presenter == null || !presenter.cam.enabled)) return;
            Release(main);
            main = null;
            if (presenter != null) presenter.cam.enabled = false;
            if (texture != null)
            {
                texture.Release();
                UnityEngine.Object.Destroy(texture);
                texture = null;
                Debug.Log("MRB_GPU res native");
            }
            described = "native";
        }

        static PerfGpuRes Presenter()
        {
            if (presenter != null) return presenter;
            GameObject holder = new GameObject("MrbPresent");
            holder.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(holder);
            Camera cam = holder.AddComponent<Camera>();
            cam.cullingMask = 0;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            cam.orthographic = true;
            cam.useOcclusionCulling = false;
            cam.allowHDR = false;
            presenter = holder.AddComponent<PerfGpuRes>();
            presenter.cam = cam;
            // Unity's own blit shader (Graphics.Blit's; no blending), else Sprites/Default (texture times the white vertex
            // colour, premultiplied by its alpha, which the camera's opaque clear leaves at 1).
            Shader shader = Shader.Find("Hidden/BlitCopy") ?? Shader.Find("Sprites/Default");
            material = new Material(shader);
            material.hideFlags = HideFlags.HideAndDontSave;
            Debug.Log("MRB_GPU res presenter draws with " + shader.name);
            return presenter;
        }

        Camera cam;
        float shownDepth = float.NaN;

        void Show(float mainDepth)
        {
            // Right after the main camera, before any other camera that draws over the screen.
            float targetDepth = mainDepth + 0.01f;
            if (shownDepth != targetDepth)
            {
                shownDepth = targetDepth;
                cam.depth = targetDepth;
            }
            if (!cam.enabled) cam.enabled = true;
        }

        void OnPostRender()
        {
            if (texture == null) return;
            Rect area = new Rect(gameRect.x * Screen.width, gameRect.y * Screen.height, gameRect.width * Screen.width, gameRect.height * Screen.height);
            GL.PushMatrix();
            GL.LoadPixelMatrix(0f, Screen.width, Screen.height, 0f);
            // White: DrawTexture's default colour is the GUI's half grey.
            Graphics.DrawTexture(new Rect(area.x, Screen.height - area.yMax, area.width, area.height), texture, new Rect(0f, 0f, 1f, 1f), 0, 0, 0, 0,
                                 Color.white, material);
            GL.PopMatrix();
        }
    }
}
