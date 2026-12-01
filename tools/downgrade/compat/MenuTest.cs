using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// Test runs of the PC game copy (tools/run_player.py, docs/menus.md), off the PS Vita only: the game is driven
// from inside, with no input sent to the PC's desktop, and photographs itself.
//   -mrb-mute                 no sound: AudioListener.volume 0 and paused before the first scene, and kept there
//                             (the game sets the volume to 1 when it launches a level and unpauses on resume)
//   -mrb-menu-script <steps>  comma-separated steps, run one after another in real time:
//                               wait:<s>   seconds (default between steps: 0.5)
//                               start      the title's PRESS START (Menu: FillTitles, its Select trigger)
//                               up, down, left, right   the selected item's navigation link, as the menus'
//                                          Update follows it
//                               confirm, cancel         the selected item's submit or cancel event
//                               switch:<1|-1>  the selected option's right or left (the menu's SwitchOptions,
//                                          as its Update calls it)
//                               ach:<1|-1> the achievements screen's right or left page (the menu's
//                                          SwitchAchievement and its arrows, as its Update does on a press)
//                               pause      PauseMenu.Pause(1): the pause menu (over the main menu in the Menu
//                                          scene); the next steps use its event system
//                               shot:<name>  Application.CaptureScreenshot to <-mrb-shots dir>/<name>.png
//                               quit       Application.Quit
//   -mrb-shots <dir>          where shot: writes (default: the working directory)
// Each step is logged (MRB_TEST) with the selected item after it.
namespace MrbCompat
{
    public class MenuTest : MonoBehaviour
    {
        static bool mute;
        string[] steps;
        int next;
        float due;
        string shots;
        EventSystem focus;

        static bool installed;

        // Before the first scene where MrbCompat is a project plugin (the PS Vita build: but there it does nothing).
        // The PC player loads MrbCompat only when the game first calls it, and runs no RuntimeInitializeOnLoadMethod
        // of it, so Menus.MainMenu and PauseMenu (the menus' Start) call this too; the PC copy's own audio is off
        // in its globalgamemanagers (docs/menus.md), so nothing sounds before then.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        public static void Install()
        {
            if (installed || Platform.Vita) return;
            installed = true;
            if (DiagFlags.SharesSteamPrefs()) return;  // the Steam game's registry key: quits
            string[] args = Platform.Args;
            mute = Array.IndexOf(args, "-mrb-mute") >= 0;
            string script = Platform.Value("-mrb-menu-script");
            if (!mute && script == null) return;
            if (mute) Silence();
            Application.runInBackground = true;
            var host = new GameObject("MrbMenuTest");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            MenuTest test = host.AddComponent<MenuTest>();
            if (script != null)
            {
                test.steps = script.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
                test.shots = Platform.Value("-mrb-shots") ?? ".";
                Directory.CreateDirectory(test.shots);
                test.due = Time.realtimeSinceStartup + 1f;
                Debug.Log("MRB_TEST script: " + string.Join(",", test.steps));
            }
        }

        static void Silence()
        {
            AudioListener.volume = 0f;
            AudioListener.pause = true;
        }

        void Update()
        {
            if (mute) Silence();
            if (steps == null || next >= steps.Length || Time.realtimeSinceStartup < due) return;
            string step = steps[next++];
            due = Time.realtimeSinceStartup + 0.5f;
            try
            {
                Run(step);
            }
            catch (Exception e)
            {
                Debug.LogWarning("MRB_TEST " + step + " failed: " + e);
            }
            EventSystem events = Events();
            GameObject selected = events == null ? null : events.currentSelectedGameObject;
            Debug.Log("MRB_TEST " + step + " -> " + (selected == null ? "(nothing selected)" : Describe(selected.transform)));
        }

        void LateUpdate()
        {
            if (mute) Silence();
        }

        void Run(string step)
        {
            string[] parts = step.Split(':');
            switch (parts[0])
            {
                case "wait":
                    due = Time.realtimeSinceStartup + float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "shot":
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(shots, parts[1] + ".png"));
                    break;
                case "start":
                    MonoBehaviour menu = Game("Menu");
                    menu.SendMessage("FillTitles");
                    ((Animator)Field(menu, "animator")).SetTrigger("Select");
                    ((GameObject)Field(menu, "start")).GetComponent<Animator>().SetTrigger("Disappear");
                    break;
                case "up":
                case "down":
                case "left":
                case "right":
                    Navigate(parts[0]);
                    break;
                case "confirm":
                    ExecuteEvents.Execute(Events().currentSelectedGameObject, new BaseEventData(Events()), ExecuteEvents.submitHandler);
                    break;
                case "cancel":
                    ExecuteEvents.Execute(Events().currentSelectedGameObject, new BaseEventData(Events()), ExecuteEvents.cancelHandler);
                    break;
                case "switch":
                    MonoBehaviour options = Game(focus != null ? "PauseMenu" : "Menu");
                    options.GetType().GetMethod("SwitchOptions", BindingFlags.Instance | BindingFlags.NonPublic)
                           .Invoke(options, new object[] { Events().currentSelectedGameObject, int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) });
                    break;
                case "ach":
                    Achievement(Game("Menu"), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "pause":
                    MonoBehaviour pause = Game("PauseMenu");
                    pause.GetType().GetMethod("Pause").Invoke(pause, new object[] { 1 });
                    focus = (EventSystem)Field(pause, "event_system");
                    break;
                case "quit":
                    Application.Quit();
                    break;
                default:
                    Debug.LogWarning("MRB_TEST unknown step " + step);
                    break;
            }
        }

        // Menu.Update's left/right on the achievements screen, from its transition check on.
        static void Achievement(MonoBehaviour menu, int dir)
        {
            if ((int)Field(menu, "transition") != 0) return;
            bool moved = (bool)menu.GetType().GetMethod("SwitchAchievement", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(menu, new object[] { dir });
            if (!moved) return;
            GameObject hide = (GameObject)Field(menu, dir > 0 ? "achievements_left_arrow" : "achievements_right_arrow");
            GameObject select = (GameObject)Field(menu, dir > 0 ? "achievements_right_arrow" : "achievements_left_arrow");
            hide.GetComponent<CanvasGroup>().alpha = 0f;
            select.GetComponent<Animator>().SetTrigger("Select");
        }

        void Navigate(string direction)
        {
            EventSystem events = Events();
            Selectable from = events.currentSelectedGameObject == null ? null : events.currentSelectedGameObject.GetComponent<Selectable>();
            if (from == null) return;
            Navigation navigation = from.navigation;
            Selectable to = direction == "up" ? navigation.selectOnUp : direction == "down" ? navigation.selectOnDown :
                            direction == "left" ? navigation.selectOnLeft : navigation.selectOnRight;
            if (to != null) events.SetSelectedGameObject(to.gameObject);
        }

        EventSystem Events()
        {
            if (focus != null && focus.isActiveAndEnabled) return focus;
            return EventSystem.current;
        }

        static MonoBehaviour Game(string type)
        {
            MonoBehaviour found = FindObjectsOfType<MonoBehaviour>().FirstOrDefault(m => m.GetType().Name == type);
            if (found == null) throw new InvalidOperationException("no " + type);
            return found;
        }

        static object Field(MonoBehaviour target, string name)
        {
            return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(target);
        }

        static string Describe(Transform transform)
        {
            var names = new List<string>();
            for (; transform != null; transform = transform.parent) names.Insert(0, transform.name);
            return string.Join("/", names.ToArray());
        }
    }
}
