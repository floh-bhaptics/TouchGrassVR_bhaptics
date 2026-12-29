using MelonLoader;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.XR;

namespace TouchGrassVR_bhaptics
{
    /// <summary>What does the VR runtime report for controllers / tracked hands? Is there finger data we could use?</summary>
    public static class XrProbe
    {
        private static readonly HashSet<string> known = new HashSet<string>();
        private static readonly Dictionary<string, Vector2> ranges = new Dictionary<string, Vector2>();
        private static readonly List<InputDevice> devices = new List<InputDevice>();
        private static readonly List<InputFeatureUsage> usages = new List<InputFeatureUsage>();

        public static void Tick()
        {
            InputDevices.GetDevices(devices);
            foreach (var device in devices)
            {
                if (!device.isValid || (device.characteristics & (InputDeviceCharacteristics.HeldInHand | InputDeviceCharacteristics.HandTracking)) == 0) continue;
                usages.Clear();
                if (!device.TryGetFeatureUsages(usages)) continue;
                string id = $"{device.name} [{device.characteristics}]";
                if (known.Add(id)) MelonLogger.Msg($"[XR device] {id}: {string.Join(", ", usages.Select(u => u.name).ToArray())}");

                string side = (device.characteristics & InputDeviceCharacteristics.Left) != 0 ? "L " : "R ";
                foreach (var usage in usages)
                {
                    if (usage.type != typeof(float) || !device.TryGetFeatureValue(usage.As<float>(), out float value)) continue;
                    string key = side + usage.name;
                    ranges[key] = ranges.TryGetValue(key, out Vector2 r) ? new Vector2(Mathf.Min(r.x, value), Mathf.Max(r.y, value)) : new Vector2(value, value);
                }
            }
        }

        public static void Summary()
        {
            var moved = ranges.Where(r => r.Value.y - r.Value.x > 0.05f).Select(r => $"{r.Key} {r.Value.x:0.0}-{r.Value.y:0.0}").ToArray();
            if (moved.Length > 0) MelonLogger.Msg("[XR input] " + string.Join(", ", moved));
            ranges.Clear();
        }
    }
}
