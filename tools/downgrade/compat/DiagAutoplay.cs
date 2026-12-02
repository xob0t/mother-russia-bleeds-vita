using System;
using System.Reflection;
using UnityEngine;

// -mrb-autoplay: player 1 is played by the game's own co-op bot (Player.UpdateAI, what PLAYER SELECTION's "add
// bot" plays): it finds and fights enemies, grabs and throws, picks up weapons, dodges the snipers, mortars and
// bosses' attacks it knows, samples corpses and injects when its life is low. DiagLevels sets the game's own
// PlayerPrefs "Bot1" = 1 before it launches a level, and the player's start (Player's spawn coroutine) turns
// is_bot on and InitAI, as for a menu bot.
// A bot with no enemy in sight follows the first human player (Player.FollowPlayer). Player 1 alone follows
// itself and stands still, so the rewriter (rewriter/DiagPasses.cs, PatchAutoplayLead) starts FollowPlayer with
//   if (DiagAutoplay.Leads(this)) { Move(DiagAutoplay.LeadX(), DiagAutoplay.LeadY(), 1f); return; }
// and the bot walks right, drifting up and down, and when it hasn't got further for a while it steps across the
// lane and punches ahead at each height, jumping now and then (Leads); the camera, its locks and the level's end
// triggers are the game's own.
// Off (no -mrb-autoplay): Leads answers false, and only a bot runs FollowPlayer.
namespace MrbCompat
{
    public static class DiagAutoplay
    {
        const float StuckSeconds = 4f, StuckDistance = 0.5f, StepFor = 0.8f, PunchFor = 2f, RoamFor = 8f;
        static int state;  // 0 not looked at, 1 on, 2 off
        static Component leader;
        static float bestX, bestAt, drift, driftUntil, tryStart = -100f, lastPunch, stepFromY, stepDir = 1f, lastStuckLog = -100f;
        static int attempt, triesHere;
        static float roamUntil, leadX = 1f, stopX;
        static bool stepChecked;
        static MethodInfo jump, punch;

        // When it hasn't got StuckDistance further right in StuckSeconds, it tries: a step up or down the lane
        // (StepFor seconds; the direction turns when the step didn't move it, at the lane's edge), then punches ahead
        // for PunchFor seconds, every third try after a jump. The way on is often a Destructible to break, which the
        // bot doesn't attack and a punch reaches only at its height in the lane: Level 1-1's door, Level 5-2's
        // DoorWindow (a slanted pane: its CameraCheckpoint waits for it to break before TriggerGlass lets the level go
        // on). Step by step the punches cover the lane from edge to edge.
        public static bool Leads(Component player)
        {
            if (state == 0) state = DiagFlags.Has("-mrb-autoplay") ? 1 : 2;
            if (state != 1 || player == null) return false;
            float now = Time.time, x = player.transform.position.x, y = player.transform.position.y;
            if (player != leader)
            {
                leader = player;
                bestX = x;
                bestAt = now;
                tryStart = -100f;
                Debug.Log("MRB_AUTOPLAY leading " + player.transform.root.name + " in " + DiagHeartbeat.Scene);
            }
            // -mrb-autoplay-stop <x>: from x on, the bot leads nowhere and stands (it still fights what comes), to
            // watch one place for minutes (Level 1-1's sampling Freak at x 63: stop at 57).
            if (stopX == 0f) stopX = DiagFlags.Number("-mrb-autoplay-stop", float.MaxValue);
            if (x >= stopX)
            {
                leadX = 0f;
                drift = 0f;
                bestAt = now;
                return true;
            }
            leadX = 1f;
            if (now < roamUntil)
            {
                Camera view = Camera.main;
                float middle = view == null ? x : view.transform.position.x;
                leadX = Mathf.Abs(middle - x) < 1f ? 0f : Mathf.Sign(middle - x);
                if (now > driftUntil)
                {
                    driftUntil = now + UnityEngine.Random.Range(1f, 2.5f);
                    drift = UnityEngine.Random.Range(-1f, 1f);
                }
                bestX = x;
                bestAt = now;
                tryStart = -100f;
                return true;
            }
            if (x > bestX + StuckDistance)
            {
                bestX = x;
                bestAt = now;
                tryStart = -100f;
                triesHere = 0;
            }
            else if (now - bestAt > StuckSeconds)
            {
                bestAt = now;
                // Three tries at one place and still nothing: an arena (Level 8-5's throne room) rather than a way
                // on. For RoamFor seconds it goes to the middle of the screen and wanders there instead.
                if (++triesHere >= 3)
                {
                    triesHere = 0;
                    roamUntil = now + RoamFor;
                    Debug.Log("MRB_AUTOPLAY stuck at x " + DiagFlags.F(x, 1) + " in " + DiagHeartbeat.Scene + ": roaming the middle of the screen");
                }
                tryStart = now;
                stepFromY = y;
                if (now - lastStuckLog > 10f)
                {
                    lastStuckLog = now;
                    Debug.Log("MRB_AUTOPLAY stuck at x " + DiagFlags.F(x, 1) + " y " + DiagFlags.F(y, 1) + " in " + DiagHeartbeat.Scene + ": stepping and punching ahead");
                }
                stepChecked = false;
                if (++attempt % 3 == 0) Call(player, ref jump, "LaunchJump");
            }
            float into = now - tryStart;
            if (into < StepFor)
                drift = stepDir;
            else if (into < StepFor + PunchFor)
            {
                if (!stepChecked)
                {
                    stepChecked = true;
                    if (Mathf.Abs(y - stepFromY) < 0.2f) stepDir = -stepDir;  // the lane's edge: back the other way
                }
                drift = 0f;
                if (now - lastPunch > 0.35f)
                {
                    lastPunch = now;
                    Call(player, ref punch, "LaunchPunch", 1, false);
                }
            }
            else if (now > driftUntil)
            {
                driftUntil = now + UnityEngine.Random.Range(1.5f, 4f);
                drift = UnityEngine.Random.Range(-0.6f, 0.6f);
            }
            return true;
        }

        // Character.LaunchJump(), LaunchPunch(horizontal, force_ground): what the pad's Jump and Punch start.
        static void Call(Component player, ref MethodInfo method, string name, params object[] args)
        {
            try
            {
                if (method == null)
                    foreach (MethodInfo m in player.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == name && m.GetParameters().Length == args.Length) method = m;
                if (method != null) method.Invoke(player, args);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_AUTOPLAY " + name + ": " + exception.Message);
            }
        }

        // Each frame (DiagHeartbeat): once a second, player 1 is checked to be the bot; if the spawn didn't make it
        // one, it is made one as the game's debug key (Keypad0) does: is_bot = true, InitAI(). Every 10 s a
        // MRB_AUTOPLAY line says where it is.
        static float lastCheck, lastReport;

        internal static void Update()
        {
            if (state == 0) state = DiagFlags.Has("-mrb-autoplay") ? 1 : 2;
            if (state != 1 || DiagLevels.Loading) return;
            float now = Time.realtimeSinceStartup;
            Assist();
            if (now - lastCheck < 1f) return;
            lastCheck = now;
            try
            {
                Type manager = DiagGame.Type("GameManager");
                Component player = manager == null ? null : DiagGame.CallStatic("GameManager", "GetFirstPlayer") as Component;
                if (player == null) return;
                FieldInfo bot = player.GetType().GetField("is_bot");
                if (bot != null && !(bool)bot.GetValue(player) && DiagHeartbeat.Scene != "Menu")
                {
                    bot.SetValue(player, true);
                    DiagGame.Call(player, "InitAI");
                    Debug.Log("MRB_AUTOPLAY player 1 made a bot (is_bot, InitAI) in " + DiagHeartbeat.Scene);
                }
                if (now - lastReport >= 10f)
                {
                    lastReport = now;
                    object life = DiagGame.Call(player, "GetLife");
                    object targets = State(player, "targets");
                    Debug.Log("MRB_AUTOPLAY scene=" + DiagHeartbeat.Name(DiagHeartbeat.Scene) + " x=" + DiagFlags.F(player.transform.position.x, 1) +
                              " y=" + DiagFlags.F(player.transform.position.y, 1) + " life=" + life + " leading=" + (leader == player ? 1 : 0) +
                              " targets=" + Targets(targets) +
                              " target=" + Named(State(player, "target_script")) + " target_life=" + TargetLife(State(player, "target_script")) + " controls=" + State(player, "controls_activated") +
                              " started=" + State(player, "started") + " waiting=" + State(player, "waiting") + " ended=" + State(player, "ended") +
                              " grounded=" + State(player, "grounded") + " camera_locked=" + DiagGame.Static("CameraFollowing", "locked") +
                              " cinematic=" + DiagGame.Static("GameManager", "event_playing"));
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_AUTOPLAY check: " + exception.Message);
                lastCheck = now + 10f;
            }
        }

        // A bot that has a target but neither gets closer nor hurts it for AssistAfter seconds is stuck. Seen in
        // Vita3K's 3-20 fps (and on the PC at -mrb-fps 8): the bot keeps a target it never attacks (Level 5-2's
        // waiters a lane away, Level 3-3's junkies left behind off screen), and Level 3-3's dealer shoots from behind
        // a barricade (DealerBarricade, a Destructible) that the bot's punches, aimed only at characters, don't break.
        // Then the harness drives for AssistFor seconds:
        // - a target off screen is dropped: out of the bot's targets (and its target_script/target_ground) for
        //   IgnoreFor seconds, so it picks another or leads on (Leads);
        // - otherwise it walks the bot to the target's lane and up to it (Character.Move each frame) and punches
        //   toward it every 0.35 s once in reach, which breaks whatever stands between them.
        // Decided every 0.1 s of game time; MRB_AUTOPLAY lines say what it did.
        const float AssistAfter = 6f, AssistFor = 4f, IgnoreFor = 15f;
        static Component assisted, assistTarget;
        static float assistSince, assistUntil, assistLife, assistDistance, lastAssist, lastAssistPunch;
        static readonly System.Collections.Generic.Dictionary<GameObject, float> ignored = new System.Collections.Generic.Dictionary<GameObject, float>();
        static MethodInfo move;

        static void Assist()
        {
            float now = Time.time;
            try
            {
                if (now - lastAssist >= 0.1f)
                {
                    lastAssist = now;
                    Decide(now);
                }
                if (now < assistUntil && assistTarget != null && !assistTarget.Equals(null) && assisted != null && !assisted.Equals(null)) Drive(now);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_AUTOPLAY assist: " + exception.Message);
                lastAssist = now + 10f;
                assistUntil = 0f;
            }
        }

        static void Decide(float now)
        {
            if (assisted == null || assisted.Equals(null))
            {
                assisted = DiagGame.CallStatic("GameManager", "GetFirstPlayer") as Component;
                if (assisted == null) return;
            }
            Forget(now);
            var target = State(assisted, "target_script") as Component;
            if (target == null || target.Equals(null))
            {
                if (now >= assistUntil) assistTarget = null;
                return;
            }
            float life = Convert.ToSingle(DiagGame.Call(target, "GetLife"));
            float distance = Vector2.Distance(Ground(target), Ground(assisted));
            if (target != assistTarget || life < assistLife - 0.01f || distance < assistDistance - 0.5f)
            {
                assistTarget = target;
                assistSince = now;
                assistLife = life;
                assistDistance = distance;
                return;
            }
            if (now - assistSince <= AssistAfter || now < assistUntil) return;
            assistSince = now;
            assistLife = life;
            Camera view = Camera.main;
            float screenX = view == null ? 0.5f : view.WorldToViewportPoint(target.transform.position).x;
            if (screenX < 0.02f || screenX > 0.98f)
            {
                ignored[target.transform.root.gameObject] = now + IgnoreFor;
                Forget(now);
                Debug.Log("MRB_AUTOPLAY dropping " + target.transform.root.name + " (off screen at x " + DiagFlags.F(target.transform.position.x, 1) +
                          ") in " + DiagHeartbeat.Scene);
                assistTarget = null;
                return;
            }
            assistUntil = now + AssistFor;
            Debug.Log("MRB_AUTOPLAY driving to " + target.transform.root.name + " (x " + DiagFlags.F(target.transform.position.x, 1) + ", " +
                      DiagFlags.F(distance, 1) + " away, life " + DiagFlags.F(life, 1) + ") in " + DiagHeartbeat.Scene);
        }

        // Each frame of an assist: to the target's lane, then up to it, then punches toward it.
        static void Drive(float now)
        {
            Vector2 from = Ground(assisted), to = Ground(assistTarget);
            float dx = to.x - from.x, dy = to.y - from.y;
            int facing = dx >= 0f ? 1 : -1;
            bool inLane = Mathf.Abs(dy) <= 0.25f, inReach = inLane && Mathf.Abs(dx) <= 1.3f;
            float h = inReach ? 0f : inLane || Mathf.Abs(dx) > 3f ? facing : 0f, v = inLane ? 0f : Mathf.Sign(dy);
            Call(assisted, ref move, "Move", h, v, 1f);
            if (inReach && now - lastAssistPunch > 0.35f)
            {
                lastAssistPunch = now;
                Call(assisted, ref punch, "LaunchPunch", facing, false);
            }
        }

        // The dropped targets out of the bot's lists while their time lasts.
        static void Forget(float now)
        {
            if (ignored.Count == 0) return;
            foreach (GameObject gone in new System.Collections.Generic.List<GameObject>(ignored.Keys))
                if (gone == null || now > ignored[gone]) ignored.Remove(gone);
            var targets = State(assisted, "targets") as System.Collections.IList;
            if (targets != null)
                for (int i = targets.Count - 1; i >= 0; i--)
                {
                    var item = targets[i] as GameObject;
                    if (item == null || ignored.ContainsKey(item.transform.root.gameObject)) targets.RemoveAt(i);
                }
            var current = State(assisted, "target_script") as Component;
            if (current != null && !current.Equals(null) && ignored.ContainsKey(current.transform.root.gameObject))
            {
                SetState(assisted, "target_script", null);
                SetState(assisted, "target_ground", null);
            }
        }

        // A character's ground_box position (where the game measures lanes and reach), else its transform's.
        static Vector2 Ground(Component character)
        {
            var box = State(character, "ground_box") as GameObject;
            return box != null ? (Vector2)box.transform.position : (Vector2)character.transform.position;
        }

        static readonly System.Collections.Generic.Dictionary<string, FieldInfo> stateFields = new System.Collections.Generic.Dictionary<string, FieldInfo>();

        static FieldInfo FindStateField(Type start, string name)
        {
            string key = start.FullName + "." + name;
            FieldInfo cached;
            if (stateFields.TryGetValue(key, out cached)) return cached;
            for (Type type = start; type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    stateFields[key] = field;
                    return field;
                }
            }
            stateFields[key] = null;
            return null;
        }

        static void SetState(Component player, string name, object value)
        {
            FieldInfo field = FindStateField(player.GetType(), name);
            if (field != null) field.SetValue(player, value);
        }

        // A field of the player's, private ones of its base classes included; null if none.
        static object State(Component player, string name)
        {
            FieldInfo field = FindStateField(player.GetType(), name);
            return field != null ? field.GetValue(player) : null;
        }

        // The bot's target list: count and the first names, with each one's x.
        static string Targets(object list)
        {
            var items = list as System.Collections.IList;
            if (items == null) return "?";
            var names = new System.Text.StringBuilder(items.Count.ToString());
            for (int i = 0; i < items.Count && i < 4; i++)
            {
                var target = items[i] as GameObject;
                Type character = DiagGame.Type("Character");
                Component body = target == null || character == null ? null : target.GetComponentInChildren(character);
                Transform at = body != null ? body.transform : target == null ? null : target.transform;  // the list holds the roots, which stay put
                names.Append(i == 0 ? "[" : ",").Append(target == null ? "null" : target.name.Replace(' ', '_') + "@" + DiagFlags.F(at.position.x, 1) + "/" + target.tag);
            }
            return items.Count > 0 ? names.Append(']').ToString() : names.ToString();
        }

        static string TargetLife(object value)
        {
            var component = value as Component;
            if (component == null || component.Equals(null)) return "-";
            try { return DiagFlags.F(Convert.ToSingle(DiagGame.Call(component, "GetLife")), 1); }
            catch (Exception) { return "?"; }
        }

        static string Named(object value)
        {
            var component = value as Component;
            return component == null ? "-" : component.transform.root.name.Replace(' ', '_');
        }

        public static float LeadX()
        {
            return leadX;
        }

        public static float LeadY()
        {
            return Mathf.Abs(drift) < 0.25f ? 0f : drift;
        }
    }
}
