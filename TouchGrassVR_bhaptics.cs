using HarmonyLib;
using MelonLoader;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;

[assembly: MelonInfo(typeof(TouchGrassVR_bhaptics.TouchGrassVR_bhaptics), "TouchGrassVR_bhaptics", TouchGrassVR_bhaptics.TouchGrassVR_bhaptics.ModVersion, "Florian Fahrenberger")]
[assembly: AssemblyVersion(TouchGrassVR_bhaptics.TouchGrassVR_bhaptics.ModVersion)]
[assembly: AssemblyFileVersion(TouchGrassVR_bhaptics.TouchGrassVR_bhaptics.ModVersion)]
[assembly: MelonGame("take care studios", "Touch Grass VR Simulator")]
[assembly: HarmonyDontPatchAll]

namespace TouchGrassVR_bhaptics
{
    /// <summary>TEST VERSION: finds out what the game's hands and grass look like, and tries fingertip haptics.</summary>
    public class TouchGrassVR_bhaptics : MelonMod
    {
        public const string ModVersion = "0.3.0";

        public static MelonPreferences_Entry<float> grassOffset;
        public static MelonPreferences_Entry<float> intensity;
        public static MelonPreferences_Entry<bool> showMarkers;

        private bool active;
        private int errors;
        private readonly bool[] keyDown = new bool[256];

        // Works no matter which input system the game uses
        [DllImport("user32")] private static extern short GetAsyncKeyState(int key);

        private bool Pressed(int key)
        {
            bool down = (GetAsyncKeyState(key) & 0x8000) != 0;
            bool pressed = down && !keyDown[key];
            keyDown[key] = down;
            return pressed;
        }

        public override void OnInitializeMelon()
        {
            var category = MelonPreferences.CreateCategory("TouchGrassVR_bhaptics");
            grassOffset = category.CreateEntry("GrassHeightOffset", 0.02f, "Raises (+) or lowers (-) the grass for the fingertip check, in meters");
            intensity = category.CreateEntry("Intensity", 1f, "Intensity factor (1 = normal, 2 = twice as strong)");
            showMarkers = category.CreateEntry("ShowMarkers", true, "Show a small ball on every tracked fingertip");
            var appId = category.CreateEntry("AppId", "0fV9Kade5nuBbn40uHhr", "bHaptics app ID (test version: borrowed from GreenHellVR_bhaptics)");
            var apiKey = category.CreateEntry("ApiKey", "SYu6gMVrlO6gcr988Wnz", "bHaptics API key");

            LoggerInstance.Msg($"Game: '{Application.companyName}' / '{Application.productName}' {Application.version}, Unity {Application.unityVersion}");
            if (AccessTools.TypeByName("GrassTouchingManager") == null)
            {
                LoggerInstance.Error("GrassTouchingManager not found, this is not the right game.");
                return;
            }
            LoggerInstance.Msg("Keys: F8 = scan again, F9 = motor test, F10 = fingertip balls on/off, PageUp/PageDown = grass height +/- 1 cm");
            Gloves.Start(appId.Value, apiKey.Value);
            Guard(Init);
            active = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)] private void Init() => HandProbe.Init(HarmonyInstance);
        [MethodImpl(MethodImplOptions.NoInlining)] private void Tick() => HandProbe.Tick();
        [MethodImpl(MethodImplOptions.NoInlining)] private void Rescan() => HandProbe.RequestScan(0f);
        [MethodImpl(MethodImplOptions.NoInlining)] private void NewScene() => HandProbe.RequestScan(3f);

        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception e) { if (errors++ < 5) LoggerInstance.Warning(e.ToString()); }
        }

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            LoggerInstance.Msg($"Scene: {sceneName} ({buildIndex})");
            if (active) Guard(NewScene);
        }

        public override void OnUpdate()
        {
            if (!active) return;
            if (Pressed(0x77)) Guard(Rescan);                                                   // F8
            if (Pressed(0x78)) Gloves.RequestMotorTest();                                       // F9
            if (Pressed(0x79)) showMarkers.Value = !showMarkers.Value;                          // F10
            if (Pressed(0x21)) ChangeOffset(0.01f);                                             // PageUp
            if (Pressed(0x22)) ChangeOffset(-0.01f);                                            // PageDown
        }

        private void ChangeOffset(float delta)
        {
            grassOffset.Value = Mathf.Round((grassOffset.Value + delta) * 100f) / 100f;
            LoggerInstance.Msg($"Grass height offset: {grassOffset.Value * 100f:0} cm");
        }

        // After the animator and the hand tracking have moved the hands
        public override void OnLateUpdate()
        {
            if (active) Guard(Tick);
        }

        public override void OnApplicationQuit() => Gloves.Stop();
    }
}
