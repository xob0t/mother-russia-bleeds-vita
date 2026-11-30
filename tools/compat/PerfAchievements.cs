using UnityEngine;

// The main menu's achievements screen (docs/perf.md, "The achievements screen"). Menu.BuildAchievementsList makes
// all 33 achievements at once under Achievements/List, six to a page, the pages 1920 units apart, and a left or
// right press slides List by one page over a third of a second (Menu.DoAchievementTransition sets its
// anchoredPosition every frame). Moving a RectTransform sends OnRectTransformDimensionsChange to everything under
// it, so in every frame of the slide uGUI rebuilt all 33 achievements: 66 Texts and 33 Images re-made their
// meshes and the 33 Texts' layout groups ran again, though only the two pages in view can show.
//   -mrb-ach-pages on|game
//        on (the PS Vita's default): only the achievements of the page shown are active, and of the page coming in
//           while a slide runs; the others are inactive, so a move neither reaches them nor batches them. They lie
//           wholly off the screen whenever they are inactive, so nothing on the screen changes.
//        game: as the game has it (the default off the PS Vita; `on` there too, to compare).
// The rewriter (PerfPasses.cs, HookAchievementPages) calls Built at the end of BuildAchievementsList and Slide at
// the end of DoAchievementTransition, with the menu's achievements object, page and transition.
namespace MrbCompat
{
    public static class PerfAchievements
    {
        const float PageWidth = 1920f;  // DoAchievementTransition's step and BuildAchievementsList's page offset

        static int mode = -1;
        static Transform list;
        static int shownPage = int.MinValue, shownNext = int.MinValue;

        static bool On
        {
            get
            {
                if (mode < 0)
                {
                    string value = Platform.Value("-mrb-ach-pages") ?? (Platform.Vita ? "on" : "game");
                    mode = value == "game" ? 0 : 1;
                    if (mode == 1) Debug.Log("MRB_ACH pages: only the achievements in view are active (-mrb-ach-pages on)");
                }
                return mode == 1;
            }
        }

        // The end of Menu.BuildAchievementsList: new items (the old ones are destroyed at the end of the frame).
        public static void Built(GameObject achievements, int page)
        {
            if (!On || achievements == null) return;
            list = null;
            shownPage = shownNext = int.MinValue;
            Show(achievements, page, page);
        }

        // The end of Menu.DoAchievementTransition, in every frame of a slide: transition is -1 or 1 while it runs
        // and 0 in its last frame, where page is already the new one.
        public static void Slide(GameObject achievements, int page, int transition)
        {
            if (!On || achievements == null) return;
            Show(achievements, page, page + transition);
        }

        static void Show(GameObject achievements, int page, int next)
        {
            if (page == shownPage && next == shownNext && list != null) return;
            if (list == null) list = achievements.transform.FindChild("List");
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
