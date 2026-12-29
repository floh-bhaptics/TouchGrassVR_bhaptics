using HarmonyLib;
using MelonLoader;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace TouchGrassVR_bhaptics
{
    /// <summary>Grass and gift boxes on the fingertips, celebrations on all devices.</summary>
    public static class HandEffects
    {
        private static readonly string[] fingerNames = { "thumb", "index", "middle", "ring", "little" };

        // The hand model's bones only have numbers. Mapping worked out from their positions in the game (v3.0):
        // first joint of the finger, fingertip
        private static readonly string[,] gameBones =
        {
            { "Bone.014", "Bone.015_end" }, { "Bone.005", "Bone.007_end" }, { "Bone.008", "Bone.010_end" },
            { "Bone.011", "Bone.013_end" }, { "Bone.017", "Bone.019_end" }
        };
        private const string gameWrist = "Bone.016_end";

        /// <summary>One point on the hand: a fingertip, the wrist or the palm</summary>
        private class Point
        {
            public string name;
            public int motor;
            public Transform first, last;       // finger bones (null for wrist and palm)
            public Vector3 tipOffset;           // fingertip in the space of the last bone
            public GameObject marker;
            public Renderer markerRenderer;
            public Vector3 previous;
            public bool hasPrevious, inside;
            public float travel;                // distance moved through the grass, drives the blade pattern
            public float grass, box;            // strongest value since the last haptic update, 0 - 1
            public float pulse;                 // gift box effect, fades out
        }

        private class Hand
        {
            public int side;                    // 0 = left, 1 = right
            public Transform root, wrist;
            public readonly List<Point> points = new List<Point>();
        }

        private const float PresentReach = 0.06f;   // fingers up to this much further away than the nearest one feel a gift box
        private const float PulseSeconds = 0.25f;   // how long the gift box effect takes to fade out
        private const float BoxIntensity = 0.5f;
        private const float GrassIntensity = 0.15f; // grass is soft
        private const float CelebrationPause = 1f;  // seconds, several things can happen at the same moment

        private static readonly List<Hand> hands = new List<Hand>();
        private static readonly List<Collider> grass = new List<Collider>();
        private static float scanAt = -1f, nextHaptics, nextCelebration;
        private static int scanRetries;

        private static void Log(string text) => MelonLogger.Msg(text);

        #region Setup

        public static void Init(HarmonyLib.Harmony harmony)
        {
            Patch(harmony, AccessTools.Method(typeof(PresentBehavior), "OnTriggerEnter"), nameof(OnPresentTouched), true);
            // Everything with a cheerful sound
            Patch(harmony, AccessTools.Method(typeof(GrassTouchingManager), "TouchLogic"), nameof(OnTouchLogic));
            Patch(harmony, AccessTools.Method(typeof(GrassTouchingManager), "EndPlay"), nameof(OnEndPlay));
            Patch(harmony, AccessTools.Method(typeof(GrassTouchingManager), "TextPopUp"), nameof(OnTextPopUp));
            Patch(harmony, AccessTools.Method(typeof(StreakText), "TextPopUp"), nameof(OnTextPopUp));
            Patch(harmony, AccessTools.Method("Steamworks.SteamUserStats:SetAchievement"), nameof(OnAchievement));
        }

        // One by one, so a game update that changes one of them doesn't take the others down
        private static void Patch(HarmonyLib.Harmony harmony, MethodBase original, string patch, bool prefix = false)
        {
            try
            {
                var method = new HarmonyMethod(typeof(HandEffects), patch);
                harmony.Patch(original, prefix ? method : null, prefix ? null : method);
            }
            catch (Exception e) { Log($"[WARNING] Could not apply {patch}: {(e.InnerException ?? e).Message}"); }
        }

        #endregion

        #region Game events

        private static void Celebrate(string reason)
        {
            if (Time.unscaledTime < nextCelebration) return;
            nextCelebration = Time.unscaledTime + CelebrationPause;
            Log("Celebration: " + reason);
            Haptics.PlaybackHaptics("Celebration");
        }

        // 0 = grass, 1 = gift box, 2 = flower, 3 = special flower
        private static void OnTouchLogic(int type) { if (type >= 2) Celebrate("flower"); }

        // End of a timed round, unless it was cancelled
        private static void OnEndPlay(bool isForce) { if (!isForce) Celebrate("round finished"); }

        // "WOW!", "COMBO!", "ON FIRE!", "WINDS OF GRASS!" ...
        private static void OnTextPopUp(string textStr) => Celebrate(textStr);

        private static void OnAchievement(string pchName) => Celebrate("achievement " + pchName);

        // A gift box breaks open as soon as the hand's collider touches it, usually before a fingertip is inside.
        // So the fingers closest to the box feel it, the nearest one at full strength.
        // Prefix, because the game switches the box colliders off when it breaks.
        private static void OnPresentTouched(PresentBehavior __instance, Collider other)
        {
            try
            {
                if (other == null || other.gameObject.layer != 10 || other.transform.parent == null) return;
                var hand = hands.FirstOrDefault(h => h.root != null && h.root.IsChildOf(other.transform.parent));
                var boxes = __instance.GetComponents<BoxCollider>().Where(b => b.enabled).ToArray();
                if (hand == null || boxes.Length == 0) return;

                var distances = hand.points.Select(p => { var pos = PositionOf(hand, p); return boxes.Min(b => Vector3.Distance(b.ClosestPoint(pos), pos)); }).ToArray();
                float nearest = distances.Min();
                for (int i = 0; i < distances.Length; i++)
                {
                    float strength = 1f - (distances[i] - nearest) / PresentReach;
                    if (strength <= 0f) continue;
                    var p = hand.points[i];
                    p.pulse = Mathf.Max(p.pulse, strength);
                }
            }
            catch (Exception e) { Log("[WARNING] Gift box effect failed: " + e.Message); }
        }

        #endregion

        #region Finding the hands and the grass

        public static void RequestScan(float delay)
        {
            scanAt = Time.unscaledTime + delay;
            scanRetries = 12;
        }

        private static bool InScene(Component c) => c != null && c.gameObject.scene.IsValid();

        private static T[] FindAll<T>() where T : Component
            => Resources.FindObjectsOfTypeAll<T>().Where(c => InScene(c)).ToArray();

        private static void Scan()
        {
            foreach (var hand in hands) foreach (var p in hand.points) if (p.marker != null) UnityEngine.Object.Destroy(p.marker);
            hands.Clear();
            grass.Clear();

            var managers = FindAll<HandManager>();
            var roots = managers.Where(m => m.rootHandModel != null).Select(m => m.rootHandModel).Distinct().ToList();
            if (roots.Count == 0)
            {
                roots = FindAll<SkinnedMeshRenderer>()
                    .Where(s => s.name.ToLowerInvariant().Contains("hand") || s.name.ToLowerInvariant().Contains("glove"))
                    .Select(s => s.transform.parent != null ? s.transform.parent : s.transform).Distinct().ToList();
            }
            foreach (var root in roots) AddHand(root);
            // Two hands that both look like the same side: fall back to one of each
            if (hands.Count == 2 && hands[0].side == hands[1].side)
            {
                hands[1].side = 1 - hands[0].side;
                Log("[WARNING] Could not tell the hands apart, sides may be swapped");
            }

            AddGrass();

            // The hands are switched off until they are tracked
            if (hands.Count < 2 && scanRetries-- > 0) scanAt = Time.unscaledTime + 5f;
            else Log($"{hands.Count} hands, {grass.Count} grass colliders found.");
        }

        private static void AddHand(Transform root)
        {
            var hand = new Hand { root = root, side = SideOf(root) };
            var all = root.GetComponentsInChildren<Transform>(true).Where(t => t.GetComponent<Renderer>() == null).ToArray();
            for (int f = 0; f < 5; f++)
            {
                var first = all.FirstOrDefault(t => t.name == gameBones[f, 0]);
                var tip = all.FirstOrDefault(t => t.name == gameBones[f, 1]);
                if (first != null && tip != null)
                {
                    AddFinger(hand, f, first, tip);
                    continue;
                }
                // Other hand model (game update): look for finger names
                var bones = all.Where(t => IsFinger(t.name, f)).ToArray();
                if (bones.Length > 0) AddFinger(hand, f, bones.OrderBy(Depth).First(), bones.OrderByDescending(Depth).First());
            }
            if (hand.points.Count < 5) Log($"[WARNING] Only {hand.points.Count} of 5 fingers found, the hand model must have changed");
            hand.wrist = all.FirstOrDefault(t => t.name == gameWrist) ?? root;
            hand.points.Add(new Point { name = "wrist", motor = Haptics.Wrist });
            hand.points.Add(new Point { name = "palm", motor = Haptics.Palm });

            var skin = root.GetComponentInChildren<Renderer>(true);
            foreach (var p in hand.points) CreateMarker(p, skin);
            hands.Add(hand);
        }

        private static int Depth(Transform t)
        {
            int depth = 0;
            for (; t != null; t = t.parent) depth++;
            return depth;
        }

        private static bool IsFinger(string name, int finger)
        {
            name = name.ToLowerInvariant();
            switch (finger)
            {
                case 3: return name.Contains("ring") && !name.Contains("string") && !name.Contains("spring");
                case 4: return name.Contains("pinky") || name.Contains("pinkie") || name.Contains("little");
                default: return name.Contains(fingerNames[finger]);
            }
        }

        private static void AddFinger(Hand hand, int finger, Transform first, Transform last)
        {
            string name = last.name.ToLowerInvariant();
            bool isTip = name.Contains("tip") || name.Contains("end") || name.Contains("nub") || name.Contains("ignore");
            hand.points.Add(new Point
            {
                name = fingerNames[finger], motor = finger, first = first, last = last,
                // The last bone usually sits at the last joint. Bones of a finger normally share their
                // axis, so the fingertip is a bit less than one more bone length further out.
                tipOffset = isTip || first == last ? Vector3.zero : last.localPosition * 0.8f
            });
        }

        private static int SideOf(Transform root)
        {
            Transform left = null, right = null;
            var streak = FindAll<StreakText>().FirstOrDefault();
            if (streak != null) { left = streak.leftHand; right = streak.rightHand; }
            if (left != null && right != null && left != right)
            {
                bool isLeft = root.IsChildOf(left) || left.IsChildOf(root), isRight = root.IsChildOf(right) || right.IsChildOf(root);
                if (isLeft != isRight) return isLeft ? 0 : 1;
            }
            for (var t = root; t != null; t = t.parent)
            {
                string name = t.name.ToLowerInvariant();
                bool isLeft = name.Contains("left") || name.EndsWith("_l") || name.EndsWith(".l"), isRight = name.Contains("right") || name.EndsWith("_r") || name.EndsWith(".r");
                if (isLeft != isRight) return isLeft ? 0 : 1;
            }
            if (left != null && right != null)
                return (root.position - left.position).sqrMagnitude <= (root.position - right.position).sqrMagnitude ? 0 : 1;
            var cam = Camera.main;
            return cam != null && cam.transform.InverseTransformPoint(root.position).x > 0f ? 1 : 0;
        }

        private static void AddGrass()
        {
            var owners = FindAll<GrassTouchingManager>().Select(g => (Component)g).Concat(FindAll<TouchingTrigger>().Select(t => (Component)t));
            foreach (var owner in owners)
            {
                bool onHand = hands.Any(h => owner.transform.IsChildOf(h.root) || h.root.IsChildOf(owner.transform));
                // With a Rigidbody, trigger events of child colliders arrive here as well
                var body = owner.GetComponent<Rigidbody>();
                var colliders = body == null ? owner.GetComponents<Collider>() : owner.GetComponentsInChildren<Collider>(true).Where(c => c.attachedRigidbody == body || c.gameObject == owner.gameObject);
                foreach (var c in colliders)
                {
                    if (!onHand && !grass.Contains(c)) grass.Add(c);
                }
            }
        }

        private static void CreateMarker(Point p, Renderer skin)
        {
            p.marker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            // Immediately, or the ball itself would count as touching the grass
            UnityEngine.Object.DestroyImmediate(p.marker.GetComponent<Collider>());
            p.marker.name = "bHaptics_" + p.name;
            p.marker.transform.localScale = Vector3.one * 0.012f;
            p.markerRenderer = p.marker.GetComponent<Renderer>();
            // The hand's own material is certain to work in this game
            if (skin != null && skin.sharedMaterial != null)
            {
                p.markerRenderer.material = new Material(skin.sharedMaterial) { mainTexture = null };
                SetMarker(p, false);
                p.marker.SetActive(false);
                return;
            }
            var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Sprites/Default");
            if (shader != null) p.markerRenderer.material = new Material(shader);
            SetMarker(p, false);
            p.marker.SetActive(false);
        }

        private static void SetMarker(Point p, bool inside)
        {
            if (p.marker == null) return;
            var color = inside ? Color.red : Color.blue;
            var material = p.markerRenderer.material;
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            p.marker.transform.localScale = Vector3.one * (inside ? 0.035f : 0.02f); // visible even if the color doesn't work
        }

        #endregion

        #region Every frame

        public static void Tick()
        {
            float now = Time.unscaledTime;
            if (scanAt >= 0f && now >= scanAt)
            {
                scanAt = -1f;
                Scan();
            }
            if (hands.Any(h => h.root == null)) // scene unloaded
            {
                hands.Clear();
                grass.Clear();
            }

            foreach (var hand in hands) UpdateHand(hand);

            if (now >= nextHaptics)
            {
                nextHaptics = now + 0.05f;
                foreach (var hand in hands) SendHaptics(hand);
            }
        }

        private static Vector3 PositionOf(Hand hand, Point p)
        {
            if (p.last != null) return p.last.TransformPoint(p.tipOffset);
            if (p.motor == Haptics.Wrist || hand.points.Count < 7) // all 5 fingers + wrist + palm
                return hand.wrist.position;
            // palm: between the wrist and the first joints of the four fingers
            Vector3 joints = Vector3.zero;
            for (int f = 1; f < 5; f++) joints += hand.points[f].first.position * 0.25f;
            return (hand.wrist.position + joints) * 0.5f;
        }

        private static bool InGrass(Vector3 position, out float depth)
        {
            // raising the grass is the same as lowering the finger
            position.y -= TouchGrassVR_bhaptics.grassOffset.Value;
            depth = 0f;
            foreach (var c in grass)
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                // Upright boxes next to each other. A finger that gets below them has reached the ground,
                // which still counts as grass.
                var b = c.bounds;
                if (position.x < b.min.x || position.x > b.max.x || position.z < b.min.z || position.z > b.max.z) continue;
                if (position.y > b.max.y || position.y < b.min.y - 0.3f) continue;
                depth = b.max.y - position.y;
                return true;
            }
            return false;
        }

        private static void UpdateHand(Hand hand)
        {
            bool visible = hand.root.gameObject.activeInHierarchy;
            bool markers = visible && TouchGrassVR_bhaptics.showMarkers.Value;
            float dt = Time.unscaledDeltaTime;
            foreach (var p in hand.points)
            {
                if (p.marker != null && p.marker.activeSelf != markers) p.marker.SetActive(markers);
                if (!visible) { p.hasPrevious = false; p.inside = false; p.grass = p.box = p.pulse = 0f; continue; }

                Vector3 position = PositionOf(hand, p);
                float speed = p.hasPrevious && dt > 0f ? (position - p.previous).magnitude / dt : 0f;
                if (speed > 10f) speed = 0f; // tracking jump
                p.previous = position;
                p.hasPrevious = true;
                if (markers && p.marker != null) p.marker.transform.position = position;

                if (p.pulse > 0f)
                {
                    p.box = Mathf.Max(p.box, p.pulse);
                    p.pulse = Mathf.Max(0f, p.pulse - dt / PulseSeconds);
                }

                bool inside = InGrass(position, out float depth);
                if (inside != p.inside)
                {
                    p.inside = inside;
                    SetMarker(p, inside);
                    if (inside) p.grass = Mathf.Max(p.grass, 0.3f);
                }
                if (!inside) continue;

                p.travel += speed * dt;
                if (speed < 0.03f) continue; // a hand lying still feels nothing
                float moving = Mathf.Pow(Mathf.Clamp01(speed / 0.8f), 0.6f);
                float blades = 0.35f + 0.65f * Mathf.Clamp01(Mathf.PerlinNoise(p.travel / 0.015f, 7.3f * p.motor + 31f * hand.side));
                float deep = Mathf.Lerp(0.6f, 1f, Mathf.Clamp01(depth / 0.08f));
                p.grass = Mathf.Max(p.grass, moving * blades * deep);
            }
        }

        // Anything that is felt at all starts at 10
        private static float Level(float strength) => strength > 0f ? 10f + 80f * strength : 0f;

        private static void SendHaptics(Hand hand)
        {
            var motors = new int[Haptics.GloveMotors];
            bool any = false;
            foreach (var p in hand.points)
            {
                float level = Mathf.Max(Level(p.grass) * GrassIntensity * TouchGrassVR_bhaptics.grassIntensity.Value, Level(p.box) * BoxIntensity);
                int value = Mathf.Clamp(Mathf.RoundToInt(level * TouchGrassVR_bhaptics.intensity.Value), 0, 100);
                p.grass = p.box = 0f;
                motors[p.motor] = value;
                if (p.motor == Haptics.Palm) motors[Haptics.Palm + 1] = value;
                any |= value > 0;
            }
            if (any) Haptics.PlayGlove(hand.side, motors);
        }

        #endregion
    }
}
