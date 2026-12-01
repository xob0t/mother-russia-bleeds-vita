using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

// What draws the frame, for a view that renders wrong on the PS Vita (Level 5-5's boss phase draws black but for
// the HUD): the cameras with their image effects, the lights, the ambient light, the full-screen UI.
//   -mrb-scene-dump <s>      every s seconds, and at each scene start, MRB_DUMP lines of what changed since the
//                            last dump ("+ key: state" new or changed, "- key" gone; all of it after a scene change):
//                              camera <name>: depth, clear, mask, target texture, depthTextureMode, rect, ortho size,
//                                hdr; and each of its MonoBehaviours, "fx" for image effects (OnRenderImage), enabled
//                                or not
//                              light <name>: type, enabled, intensity, range, renderMode, colour, position (1 unit)
//                              ambient: RenderSettings.ambientMode, ambientLight, fog
//                              image <path>: a UI Graphic covering a quarter of its canvas or more and seen (its alpha
//                                times its CanvasGroups' over 0): colour, cover, seen alpha; group <path>: a CanvasGroup
//                                with alpha over 0; canvas <name>: render mode, sorting, camera, for canvases with either;
//                                fade <name>: the game's FadeInOut, its fade_canvas_group alpha and its image's colour
//   -mrb-disable-fx <A,B,...|all>   keep these MonoBehaviour types on cameras disabled, each frame (LateUpdate and
//                            before each camera culls): type names (SunshaftEffect, CameraZoom, ...); all = every
//                            camera behaviour that has OnRenderImage. MRB_FX disabled <camera>/<type> once each.
// Off: nothing (DiagHeartbeat runs these only with the flags).
namespace MrbCompat
{
    public static class DiagScene
    {
        static float every = -1f, last;
        static string lastScene;
        static Dictionary<string, string> previous = new Dictionary<string, string>();
        static HashSet<string> disable;
        static bool disableAll;
        static readonly HashSet<int> reported = new HashSet<int>();

        internal static void Install()
        {
            every = DiagFlags.Number("-mrb-scene-dump", -1f);
            string fx = DiagFlags.Value("-mrb-disable-fx");
            if (fx != null)
            {
                disableAll = fx == "all";
                disable = new HashSet<string>(fx.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0));
                Camera.onPreCull += c => Disable(c);
                Debug.Log("MRB_FX keeping disabled on cameras: " + (disableAll ? "every image effect (OnRenderImage)" : string.Join(", ", disable.ToArray())));
            }
            if (every > 0f) Debug.Log("MRB_DUMP every " + every + " s and at each scene start");
        }

        internal static void Update()
        {
            if (disable != null)
                foreach (Camera camera in Camera.allCameras) Disable(camera);
            if (every <= 0f) return;
            string scene = DiagHeartbeat.Scene;
            float now = Time.realtimeSinceStartup;
            bool changed = scene != lastScene && !DiagLevels.Loading;
            if (!changed && now - last < every) return;
            if (changed)
            {
                lastScene = scene;
                previous = new Dictionary<string, string>();
            }
            last = now;
            Dump(scene);
        }

        static void Disable(Camera camera)
        {
            if (camera == null) return;
            foreach (MonoBehaviour behaviour in camera.GetComponents<MonoBehaviour>())
            {
                if (behaviour == null || !behaviour.enabled) continue;
                Type type = behaviour.GetType();
                if (!(disableAll ? IsEffect(type) : disable.Contains(type.Name))) continue;
                behaviour.enabled = false;
                if (reported.Add(behaviour.GetInstanceID())) Debug.Log("MRB_FX disabled " + camera.name + "/" + type.Name + " in " + DiagHeartbeat.Scene);
            }
        }

        static readonly Dictionary<Type, bool> effects = new Dictionary<Type, bool>();

        static bool IsEffect(Type type)
        {
            bool effect;
            if (!effects.TryGetValue(type, out effect))
                effects[type] = effect = type.GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
            return effect;
        }

        static void Dump(string scene)
        {
            var now = new Dictionary<string, string>();
            foreach (Camera camera in Camera.allCameras.OrderBy(c => c.depth))
            {
                string key = "camera " + camera.name;
                now[Unique(now, key)] = "depth=" + camera.depth + " clear=" + camera.clearFlags + " bg=" + Colour(camera.backgroundColor) +
                    " mask=0x" + camera.cullingMask.ToString("x") + " target=" + (camera.targetTexture == null ? "screen" : camera.targetTexture.name + "(" +
                    camera.targetTexture.width + "x" + camera.targetTexture.height + ")") + " depthTexture=" + camera.depthTextureMode +
                    " rect=" + camera.rect.ToString("F2") + " ortho=" + (camera.orthographic ? camera.orthographicSize.ToString("F2") : "no") + " hdr=" + camera.allowHDR;
                foreach (MonoBehaviour behaviour in camera.GetComponents<MonoBehaviour>())
                {
                    if (behaviour == null) continue;
                    Type type = behaviour.GetType();
                    now[Unique(now, key + " " + type.Name)] = (behaviour.enabled ? "enabled" : "disabled") + (IsEffect(type) ? " fx" : "");
                }
            }
            foreach (Light light in UnityEngine.Object.FindObjectsOfType<Light>())
            {
                if (!light.gameObject.activeInHierarchy) continue;
                Vector3 p = light.transform.position;
                now[Unique(now, "light " + light.name)] = light.type + " " + (light.enabled ? "enabled" : "disabled") + " intensity=" + light.intensity.ToString("F2") +
                    " range=" + light.range.ToString("F1") + " render=" + light.renderMode + " colour=" + Colour(light.color) +
                    " at=(" + Mathf.Round(p.x) + "," + Mathf.Round(p.y) + "," + Mathf.Round(p.z) + ")";
            }
            now["ambient"] = RenderSettings.ambientMode + " " + Colour(RenderSettings.ambientLight) + " fog=" + RenderSettings.fog;
            foreach (Canvas canvas in UnityEngine.Object.FindObjectsOfType<Canvas>())
            {
                if (!canvas.isActiveAndEnabled || !canvas.isRootCanvas) continue;
                // Only what can cover the view: a Graphic over a quarter of its canvas or more, seen (its alpha times
                // the CanvasGroups' above it over 0), and CanvasGroups over 0; a canvas is listed when it has one
                // (the characters' own small canvases change their sorting order all the time).
                var found = new List<KeyValuePair<string, string>>();
                Rect area = ((RectTransform)canvas.transform).rect;
                foreach (Graphic graphic in canvas.GetComponentsInChildren<Graphic>())
                {
                    if (!graphic.isActiveAndEnabled) continue;
                    float seen = graphic.color.a * GroupAlpha(graphic.transform);
                    if (seen <= 0f) continue;
                    Rect rect = graphic.rectTransform.rect;
                    float share = area.width * area.height > 0f ? rect.width * rect.height / (area.width * area.height) : 0f;
                    if (share < 0.25f) continue;
                    found.Add(new KeyValuePair<string, string>("image " + Path(graphic.transform), graphic.GetType().Name + " colour=" + Colour(graphic.color) +
                        " cover=" + share.ToString("F2") + " seen_alpha=" + seen.ToString("F2")));
                }
                foreach (CanvasGroup group in canvas.GetComponentsInChildren<CanvasGroup>())
                    if (group.gameObject.activeInHierarchy && group.alpha > 0f)
                        found.Add(new KeyValuePair<string, string>("group " + Path(group.transform), "alpha=" + group.alpha.ToString("F2")));
                if (found.Count == 0) continue;
                now[Unique(now, "canvas " + canvas.name)] = canvas.renderMode + " order=" + canvas.sortingOrder + " layer=" + canvas.sortingLayerName +
                    " camera=" + (canvas.worldCamera == null ? "-" : canvas.worldCamera.name);
                foreach (KeyValuePair<string, string> item in found) now[Unique(now, item.Key)] = item.Value;
            }
            Type fadeType = DiagGame.Type("FadeInOut");
            if (fadeType != null)
                foreach (UnityEngine.Object fade in UnityEngine.Object.FindObjectsOfType(fadeType))
                {
                    var component = (Component)fade;
                    var group = DiagGame.Field("FadeInOut", "fade_canvas_group").GetValue(fade) as CanvasGroup;
                    var image = DiagGame.Field("FadeInOut", "fade_image").GetValue(fade) as Image;
                    now[Unique(now, "fade " + component.name)] = "group_alpha=" + (group == null ? "-" : group.alpha.ToString("F2")) +
                        " image=" + (image == null ? "-" : Colour(image.color) + (image.isActiveAndEnabled ? "" : " (inactive)"));
                }

            var lines = new StringBuilder();
            int count = 0;
            foreach (KeyValuePair<string, string> item in now.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                string old;
                if (previous.TryGetValue(item.Key, out old) && old == item.Value) continue;
                lines.Append("\nMRB_DUMP + ").Append(item.Key).Append(": ").Append(item.Value);
                count++;
            }
            foreach (string gone in previous.Keys.Where(k => !now.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
            {
                lines.Append("\nMRB_DUMP - ").Append(gone);
                count++;
            }
            bool full = previous.Count == 0;
            previous = now;
            if (count == 0) return;
            Debug.Log("MRB_DUMP t=" + DiagFlags.F(Time.realtimeSinceStartup, 1) + " scene=" + DiagHeartbeat.Name(scene) + (full ? " (all)" : " (changes)") +
                      " " + count + " lines" + lines);
        }

        // Keys repeat (two cameras of one name): the second gets #2.
        static string Unique(Dictionary<string, string> taken, string key)
        {
            if (!taken.ContainsKey(key)) return key;
            for (int i = 2; ; i++)
                if (!taken.ContainsKey(key + "#" + i)) return key + "#" + i;
        }

        static float GroupAlpha(Transform transform)
        {
            float alpha = 1f;
            for (; transform != null; transform = transform.parent)
            {
                CanvasGroup group = transform.GetComponent<CanvasGroup>();
                if (group != null) alpha *= group.alpha;
            }
            return alpha;
        }

        static string Path(Transform transform)
        {
            var names = new List<string>();
            for (; transform != null; transform = transform.parent) names.Insert(0, transform.name);
            return string.Join("/", names.ToArray()).Replace(' ', '_');
        }

        static string Colour(Color c)
        {
            return "(" + c.r.ToString("F2") + "," + c.g.ToString("F2") + "," + c.b.ToString("F2") + "," + c.a.ToString("F2") + ")";
        }
    }
}
