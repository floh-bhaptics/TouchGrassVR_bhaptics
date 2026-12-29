using HarmonyLib;
using MelonLoader;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace TouchGrassVR_bhaptics
{
    /// <summary>Finds the hands, fingertips and grass colliders, and checks every frame what is in the grass.</summary>
    public static class HandProbe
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
            public float strength;              // strongest value since the last haptic update, 0 - 1
            public float pulse;                 // gift box effect, fades out
            // statistics for the log
            public int touches;
            public float seconds, maxSpeed, minBend = 999f, maxBend = -999f;
        }

        private class Hand
        {
            public int side;                    // 0 = left, 1 = right
            public Transform root, wrist;
            public readonly List<Point> points = new List<Point>();
        }

        private const float PresentReach = 0.06f;   // fingers up to this much further away than the nearest one feel a gift box
        private const float PulseSeconds = 0.25f;   // how long the gift box effect takes to fade out
        private const float BaseIntensity = 0.5f;   // overall level, the Intensity setting comes on top

        private static readonly List<Hand> hands = new List<Hand>();
        private static readonly List<Collider> grass = new List<Collider>();
        private static readonly HashSet<string> seenContacts = new HashSet<string>();
        private static float scanAt = -1f, nextHaptics, nextSummary, nextXr;
        private static int scanRetries;
        private static bool xrFailed;
        private static int gameTouches;
        private static string dumpFile, header;

        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);

        private static void Log(string text) => MelonLogger.Msg(text);

        #region Setup

        public static void Init(HarmonyLib.Harmony harmony)
        {
            dumpFile = Path.Combine(Path.GetDirectoryName(Application.dataPath), "TouchGrassVR_dump.txt");
            header = $"TouchGrassVR_bhaptics {TouchGrassVR_bhaptics.ModVersion}, {Application.companyName} / {Application.productName} {Application.version}, Unity {Application.unityVersion}\r\n";

            string[] modules = { "openvr_api", "openxr_loader", "UnityOpenXR", "XRSDKOpenVR", "OculusXRPlugin", "OVRPlugin" };
            Log("Native VR modules: " + string.Join(", ", modules.Where(m => GetModuleHandleW(m + ".dll") != IntPtr.Zero).ToArray()));
            string managed = Path.Combine(Application.dataPath, "Managed");
            string[] keys = { "xr", "hand", "steamvr", "oculus", "openvr", "inputsystem", "autohand" };
            Log("Managed VR libraries: " + string.Join(", ", Directory.GetFiles(managed, "*.dll").Select(Path.GetFileNameWithoutExtension)
                .Where(n => keys.Any(k => n.ToLowerInvariant().Contains(k))).ToArray()));

            var self = typeof(HandProbe);
            harmony.Patch(AccessTools.Method(typeof(GrassTouchingManager), "OnTriggerEnter"), postfix: new HarmonyMethod(self, nameof(OnGameTrigger)));
            harmony.Patch(AccessTools.Method(typeof(TouchingTrigger), "OnTriggerEnter"), postfix: new HarmonyMethod(self, nameof(OnGameTrigger)));
            harmony.Patch(AccessTools.Method(typeof(PresentBehavior), "OnTriggerEnter"), prefix: new HarmonyMethod(self, nameof(OnPresentTouched)));
            harmony.Patch(AccessTools.Method(typeof(GrassTouchingManager), nameof(GrassTouchingManager.TouchLogic)), postfix: new HarmonyMethod(self, nameof(OnTouchLogic)));
        }

        // What does the game itself see as "hand touches grass"? Every pair of objects is logged once.
        private static void OnGameTrigger(MonoBehaviour __instance, Collider other)
        {
            if (other == null || other.gameObject.layer != 10 || seenContacts.Count >= 10) return; // 10 = hands
            string pair = $"{__instance.GetType().Name} on '{PathOf(__instance.transform)}' <- '{PathOf(other.transform)}' ({other.GetType().Name}, layer {other.gameObject.layer})";
            if (seenContacts.Add(pair)) Log("[game trigger] " + pair);
        }

        private static void OnTouchLogic() => gameTouches++;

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
                var felt = new StringBuilder();
                for (int i = 0; i < distances.Length; i++)
                {
                    float strength = 1f - (distances[i] - nearest) / PresentReach;
                    if (strength <= 0f) continue;
                    var p = hand.points[i];
                    p.pulse = Mathf.Max(p.pulse, strength);
                    felt.Append($" {p.name} {strength * 100f:0}%");
                }
                Log($"[gift box] {(hand.side == 0 ? "L" : "R")}:{felt}");
            }
            catch (Exception e) { Log("[WARNING] Gift box effect failed: " + e.Message); }
        }

        public static void RequestScan(float delay)
        {
            scanAt = Time.unscaledTime + delay;
            scanRetries = 12;
        }

        private static bool InScene(Component c) => c != null && c.gameObject.scene.IsValid();

        private static T[] FindAll<T>() where T : Component
            => Resources.FindObjectsOfTypeAll<T>().Where(c => InScene(c)).ToArray();

        private static string PathOf(Transform t)
        {
            var names = new List<string>();
            for (; t != null; t = t.parent) names.Insert(0, t.name);
            return string.Join("/", names.ToArray());
        }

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
            Log($"Scan: {managers.Length} HandManager, {roots.Count} hand models");
            foreach (var root in roots) AddHand(root);
            // Two hands that both look like the same side: fall back to one of each
            if (hands.Count == 2 && hands[0].side == hands[1].side)
            {
                hands[1].side = 1 - hands[0].side;
                Log("[WARNING] Could not tell the hands apart, sides may be swapped");
            }

            AddGrass();
            WriteDump(roots);

            if (hands.Count(h => h.root.gameObject.activeInHierarchy) < 2 && scanRetries-- > 0) scanAt = Time.unscaledTime + 5f;
            else
            {
                scanAt = -1f;
                Log("Scan finished, details in " + dumpFile);
                CheckSteamVr();
            }
        }

        private static void AddHand(Transform root)
        {
            var hand = new Hand { root = root, side = SideOf(root, out string how) };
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
            hand.points.Add(new Point { name = "wrist", motor = Gloves.Wrist });
            hand.points.Add(new Point { name = "palm", motor = Gloves.Palm });

            var skin = root.GetComponentInChildren<Renderer>(true);
            foreach (var p in hand.points) CreateMarker(p, skin);
            hands.Add(hand);

            Log($"{(hand.side == 0 ? "LEFT" : "RIGHT")} hand (by {how}): '{PathOf(root)}'{(root.gameObject.activeInHierarchy ? "" : " (inactive)")}, wrist bone '{hand.wrist.name}'");
            foreach (var p in hand.points.Where(p => p.last != null))
                Log($"   {p.name}: {p.first.name} ... {p.last.name}, tip offset {p.tipOffset.ToString("F3")}");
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

        private static int SideOf(Transform root, out string how)
        {
            Transform left = null, right = null;
            var streak = FindAll<StreakText>().FirstOrDefault();
            if (streak != null) { left = streak.leftHand; right = streak.rightHand; }
            if (left != null && right != null && left != right)
            {
                how = "StreakText";
                bool isLeft = root.IsChildOf(left) || left.IsChildOf(root), isRight = root.IsChildOf(right) || right.IsChildOf(root);
                if (isLeft != isRight) return isLeft ? 0 : 1;
            }
            how = "name";
            for (var t = root; t != null; t = t.parent)
            {
                string name = t.name.ToLowerInvariant();
                bool isLeft = name.Contains("left") || name.EndsWith("_l") || name.EndsWith(".l"), isRight = name.Contains("right") || name.EndsWith("_r") || name.EndsWith(".r");
                if (isLeft != isRight) return isLeft ? 0 : 1;
            }
            how = "position";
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
            Log($"{grass.Count} grass colliders" + (grass.Count > 0 ? $", top {grass.Max(c => c.bounds.max.y):F3}" : ""));
            if (grass.Count == 0) Log("[WARNING] No grass colliders found, see the [game trigger] lines");
        }

        private static string Describe(Collider c)
            => $"{c.GetType().Name}{(c.isTrigger ? " (trigger)" : "")} '{PathOf(c.transform)}' layer {c.gameObject.layer}{(c.enabled && c.gameObject.activeInHierarchy ? "" : " (inactive)")}, center {c.bounds.center.ToString("F3")}, size {c.bounds.size.ToString("F3")}, top {c.bounds.max.y:F3}";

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

        #region Is there real finger data?

        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte IsInterfaceVersionValid([MarshalAs(UnmanagedType.LPStr)] string version);
        private static bool steamVrChecked;

        // Only asks which versions exist, changes nothing. IVRInput is the part of SteamVR that has the hand skeleton.
        private static void CheckSteamVr()
        {
            if (steamVrChecked) return;
            steamVrChecked = true;
            var module = GetModuleHandleW("openvr_api.dll");
            var address = module != IntPtr.Zero ? GetProcAddress(module, "VR_IsInterfaceVersionValid") : IntPtr.Zero;
            if (address == IntPtr.Zero) { Log("[SteamVR] openvr_api.dll is not loaded, no direct access"); return; }
            var isValid = (IsInterfaceVersionValid)Marshal.GetDelegateForFunctionPointer(address, typeof(IsInterfaceVersionValid));
            string[] versions = { "IVRInput_004", "IVRInput_005", "IVRInput_006", "IVRInput_007", "IVRInput_010" };
            Log("[SteamVR] Hand skeleton interfaces: " + string.Join(", ", versions.Where(v => isValid(v) != 0).DefaultIfEmpty("none").ToArray()));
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
            if (now >= nextXr && !xrFailed)
            {
                nextXr = now + 0.1f;
                try { XrTick(); }
                catch (Exception e) { xrFailed = true; Log("[WARNING] XR device check not possible: " + e.Message); }
            }
            if (now >= nextSummary)
            {
                nextSummary = now + 10f;
                Summary();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)] private static void XrTick() => XrProbe.Tick();
        [MethodImpl(MethodImplOptions.NoInlining)] private static void XrSummary() => XrProbe.Summary();

        private static Vector3 PositionOf(Hand hand, Point p)
        {
            if (p.last != null) return p.last.TransformPoint(p.tipOffset);
            if (p.motor == Gloves.Wrist || hand.points.Count < 7) // all 5 fingers + wrist + palm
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
                if (!visible) { p.hasPrevious = false; p.inside = false; p.strength = p.pulse = 0f; continue; }

                Vector3 position = PositionOf(hand, p);
                float speed = p.hasPrevious && dt > 0f ? (position - p.previous).magnitude / dt : 0f;
                if (speed > 10f) speed = 0f; // tracking jump
                p.previous = position;
                p.hasPrevious = true;
                if (markers && p.marker != null) p.marker.transform.position = position;

                if (p.last != null)
                {
                    float bend = Quaternion.Angle(hand.wrist.rotation, p.last.rotation);
                    p.minBend = Mathf.Min(p.minBend, bend);
                    p.maxBend = Mathf.Max(p.maxBend, bend);
                }

                if (p.pulse > 0f)
                {
                    p.strength = Mathf.Max(p.strength, p.pulse);
                    p.pulse = Mathf.Max(0f, p.pulse - dt / PulseSeconds);
                }

                bool inside = InGrass(position, out float depth);
                if (inside != p.inside)
                {
                    p.inside = inside;
                    SetMarker(p, inside);
                    if (inside)
                    {
                        p.touches++;
                        p.strength = Mathf.Max(p.strength, 0.3f);
                    }
                }
                if (!inside) continue;

                p.seconds += dt;
                p.maxSpeed = Mathf.Max(p.maxSpeed, speed);
                p.travel += speed * dt;
                if (speed < 0.03f) continue; // a hand lying still feels nothing
                float moving = Mathf.Pow(Mathf.Clamp01(speed / 0.8f), 0.6f);
                float blades = 0.35f + 0.65f * Mathf.Clamp01(Mathf.PerlinNoise(p.travel / 0.015f, 7.3f * p.motor + 31f * hand.side));
                float deep = Mathf.Lerp(0.6f, 1f, Mathf.Clamp01(depth / 0.08f));
                p.strength = Mathf.Max(p.strength, moving * blades * deep);
            }
        }

        private static void SendHaptics(Hand hand)
        {
            var motors = new int[Gloves.MotorCount];
            bool any = false;
            foreach (var p in hand.points)
            {
                if (p.strength <= 0f) continue;
                int value = Mathf.Clamp(Mathf.RoundToInt((10f + 80f * p.strength) * BaseIntensity * TouchGrassVR_bhaptics.intensity.Value), 0, 100);
                p.strength = 0f;
                motors[p.motor] = value;
                if (p.motor == Gloves.Palm) motors[Gloves.Palm + 1] = value;
                any |= value > 0;
            }
            if (any) Gloves.Play(hand.side, motors);
        }

        #endregion

        #region Logging

        private static void Summary()
        {
            foreach (var hand in hands)
            {
                if (!hand.root.gameObject.activeInHierarchy) continue;
                var text = new StringBuilder(hand.side == 0 ? "[L]" : "[R]");
                foreach (var p in hand.points)
                {
                    text.Append($" {p.name}: {p.touches}x {p.seconds:0.0}s");
                    if (p.maxBend >= p.minBend) text.Append($" bend {p.minBend:0}-{p.maxBend:0}");
                    text.Append(" |");
                    p.touches = 0;
                    p.seconds = p.maxSpeed = 0f;
                    p.minBend = 999f;
                    p.maxBend = -999f;
                }
                Log(text.ToString());
            }
            if (gameTouches > 0) Log($"Touches counted by the game: {gameTouches}");
            gameTouches = 0;
            if (!xrFailed) XrSummary();
        }

        private static void WriteDump(List<Transform> handRoots)
        {
            var text = new StringBuilder($"{header}===== {DateTime.Now:HH:mm:ss} =====\r\n--- Hands ---\r\n");
            int lines = 0;
            foreach (var root in handRoots.Select(r => r.root).Distinct()) DumpTree(root, 0, text, ref lines);
            text.Append("--- Hand renderers ---\r\n");
            foreach (var skin in handRoots.SelectMany(r => r.root.GetComponentsInChildren<SkinnedMeshRenderer>(true)).Distinct())
                text.Append($"'{PathOf(skin.transform)}' bones: {string.Join(", ", skin.bones.Select(b => b != null ? b.name : "null").ToArray())}\r\n");
            text.Append("--- Colliders ---\r\n");
            foreach (var c in FindAll<Collider>().Take(1000)) text.Append(Describe(c) + (c.attachedRigidbody != null ? ", rigidbody" : "") + "\r\n");
            File.WriteAllText(dumpFile, text.ToString());
        }

        private static void DumpTree(Transform t, int depth, StringBuilder text, ref int lines)
        {
            if (lines++ > 2000) return;
            var components = t.GetComponents<Component>().Where(c => c != null && !(c is Transform)).Select(c => c.GetType().FullName).ToArray();
            text.Append(' ', depth * 2).Append($"{t.name}{(t.gameObject.activeSelf ? "" : " (off)")} layer {t.gameObject.layer} pos {t.localPosition.ToString("F3")} rot {t.localEulerAngles.ToString("F0")} scale {t.localScale.x:0.###} [{string.Join(", ", components)}]\r\n");
            foreach (Transform child in t) DumpTree(child, depth + 1, text, ref lines);
        }

        #endregion
    }
}
