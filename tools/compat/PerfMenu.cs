using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

// The main menu's frame (docs/perf.md). The Menu scene keeps about 60 UI Animators playing (the arrows of every
// sub-menu, the level images, the player slots) whether their panel shows or not, and each animated UI element
// rebuilds its canvas: the menu ran at 27 fps on the console, 10 ms of Animators and 19 ms before rendering.
//   -mrb-menu-anim game|hidden|off
//        hidden (the PS Vita's default): every 0.2 s, an Animator on a UI element is paused while a CanvasGroup above
//               it (not its own) is at alpha 0, or its rect lies wholly off the screen; it goes on from where it
//               was when it shows again. The Animators of the menu's own root and panels move panels in and out,
//               so only Animators without Animators below them are paused.
//        off    every UI Animator in the Menu scene off (to measure; breaks the menu's transitions)
//        game   as the game has it
// MRB_MENU_ANIM lines say how many were paused.
namespace MrbCompat
{
    public class PerfMenu : MonoBehaviour
    {
        static string mode;
        readonly List<Animator> animators = new List<Animator>();
        readonly Dictionary<Animator, bool> paused = new Dictionary<Animator, bool>();
        readonly Vector3[] corners = new Vector3[4];
        float next;
        int lastPaused = -1;
        string scene;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            mode = Platform.Value("-mrb-menu-anim") ?? (Platform.Vita ? "hidden" : "game");
            if (mode == "game") return;
            var host = new GameObject("MrbPerfMenu");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfMenu>();
        }

        void Update()
        {
            string now = SceneManager.GetActiveScene().name;
            if (now != scene)
            {
                scene = now;
                animators.Clear();
                paused.Clear();
                lastPaused = -1;
                if (scene == "Menu")
                    foreach (Animator a in FindObjectsOfType<Animator>())
                        if (a.transform is RectTransform && a.GetComponentsInChildren<Animator>(true).Length == 1) animators.Add(a);
            }
            if (scene != "Menu" || Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.2f;
            int count = 0;
            foreach (Animator a in animators)
            {
                if (a == null) continue;
                bool hide = mode == "off" || Hidden(a.transform as RectTransform);
                if (hide) count++;
                bool was;
                paused.TryGetValue(a, out was);
                if (hide == was) continue;
                paused[a] = hide;
                a.enabled = !hide;
            }
            if (count != lastPaused)
            {
                lastPaused = count;
                Debug.Log("MRB_MENU_ANIM " + mode + ": " + count + " of " + animators.Count + " leaf UI animators paused");
            }
        }

        bool Hidden(RectTransform rect)
        {
            for (Transform t = rect.parent; t != null; t = t.parent)
            {
                CanvasGroup group = t.GetComponent<CanvasGroup>();
                if (group != null && group.alpha <= 0f) return true;
            }
            Canvas canvas = rect.GetComponentInParent<Canvas>();
            if (canvas == null) return false;
            Camera camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            rect.GetWorldCorners(corners);
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = RectTransformUtility.WorldToScreenPoint(camera, corners[i]);
                minX = Mathf.Min(minX, p.x);
                maxX = Mathf.Max(maxX, p.x);
                minY = Mathf.Min(minY, p.y);
                maxY = Mathf.Max(maxY, p.y);
            }
            return maxX < 0f || maxY < 0f || minX > Screen.width || minY > Screen.height;
        }
    }
}
