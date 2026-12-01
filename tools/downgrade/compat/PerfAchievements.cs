using UnityEngine;

// The main menu's achievements screen (docs/perf.md, "The achievements screen"). Menu.BuildAchievementsList makes
// all 33 achievements at once under Achievements/List, six to a page, the pages 1920 units apart, and a left or
// right press slides List by one page over a third of a second (Menu.DoAchievementTransition sets its
// anchoredPosition every frame). The Achievements canvas is Pixel Perfect, so moving List sends
// OnRectTransformDimensionsChange to every RectTransform under it (their pixel-snapped rects change): in every
// frame of the slide uGUI rebuilt all 33 achievements, 66 Texts' and 33 Images' meshes and the 33 Texts' layout
// groups, though only the two pages in view can show.
//   -mrb-ach-slide on|pages|game
//        pages: only the achievements of the page shown are active, and of the page coming in while a slide runs.
//               The others are inactive, so a move neither reaches them nor batches them. They lie wholly off the
//               screen whenever they are inactive, so nothing on the screen changes.
//        on (the PS Vita's default): pages, and pixel snapping is off on the whole Achievements canvas while a
//               slide runs, so the moves rebuild nothing. That is the root canvas: the screen's title, back panel,
//               image and arrows lose their snapping for those frames too (their nested canvases inherit it). Its
//               cost: during the third of a second of the slide everything on that canvas is drawn where it is,
//               not snapped to whole pixels (a shift of under a pixel); snapping comes back in the slide's last
//               frame. Switching it off and on rebuilds the canvas once each, instead of in
//               every frame.
//        game: as the game has it (the default off the PS Vita; the other modes work there too, to compare).
// The rewriter (PerfPasses.cs, HookAchievementPages) calls Built at the end of BuildAchievementsList and Slide at
// the end of DoAchievementTransition, with the menu's achievements object, page and transition.
namespace MrbCompat
{
    public static class PerfAchievements
    {
        const float PageWidth = 1920f;  // DoAchievementTransition's step and BuildAchievementsList's page offset

        static int mode = -1;  // 0 game, 1 pages, 2 on
        static Transform list;
        static int shownPage = int.MinValue, shownNext = int.MinValue;
        static Canvas unsnapped;  // the canvas whose pixel snapping this turned off, until it turns it back on

        static int Mode
        {
            get
            {
                if (mode < 0)
                {
                    string value = Platform.Value("-mrb-ach-slide") ?? (Platform.Vita ? "on" : "game");
                    mode = value == "game" ? 0 : value == "pages" ? 1 : 2;
                    if (mode > 0) Debug.Log("MRB_ACH slide " + (mode == 1 ? "pages" : "on") + ": only the achievements in view active" +
                                            (mode == 2 ? ", no pixel snapping while a page slides" : ""));
                }
                return mode;
            }
        }

        // The end of Menu.BuildAchievementsList: new items (the old ones are destroyed at the end of the frame).
        public static void Built(GameObject achievements, int page)
        {
            if (Mode == 0 || achievements == null) return;
            Snap();
            list = null;
            shownPage = shownNext = int.MinValue;
            Show(achievements, page, page);
        }

        // The end of Menu.DoAchievementTransition, in every frame of a slide: transition is -1 or 1 while it runs
        // and 0 in its last frame, where page is already the new one.
        public static void Slide(GameObject achievements, int page, int transition)
        {
            if (Mode == 0 || achievements == null) return;
            Show(achievements, page, page + transition);
            if (Mode != 2) return;
            if (transition == 0)
            {
                Snap();
                return;
            }
            if (unsnapped != null) return;
            Canvas canvas = achievements.GetComponent<Canvas>();
            if (canvas == null || !canvas.pixelPerfect) return;
            canvas.pixelPerfect = false;
            unsnapped = canvas;
        }

        static void Snap()
        {
            if ((object)unsnapped == null) return;
            if (unsnapped != null) unsnapped.pixelPerfect = true;
            unsnapped = null;
        }

        static void Show(GameObject achievements, int page, int next)
        {
            if (page == shownPage && next == shownNext && list != null) return;
            if (list == null) list = achievements.transform.Find("List");
            if (list == null) return;
            for (int i = 0; i < list.childCount; i++)
            {
                RectTransform item = list.GetChild(i) as RectTransform;
                if (item == null) continue;
                // BuildAchievementsList's x: a position in [-960, 960) plus 1920 times the page.
                int itemPage = Mathf.FloorToInt((item.anchoredPosition.x + PageWidth / 2f) / PageWidth);
                bool want = itemPage == page || itemPage == next;
                if (item.gameObject.activeSelf != want) item.gameObject.SetActive(want);
            }
            shownPage = page;
            shownNext = next;
        }
    }
}
