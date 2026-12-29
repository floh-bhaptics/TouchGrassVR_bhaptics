using Bhaptics.SDK2;
using MelonLoader;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TouchGrassVR_bhaptics
{
    /// <summary>bHaptics output: portal events for all devices, and direct motor control for the TactGloves.</summary>
    public static class Haptics
    {
        // Always sends all 8 motors of the TactGlove DK3. According to the bHaptics docs the DK2 plays the strongest
        // of wrist (5) and palm (6, 7) on its single wrist motor, so both versions work the same way.
        // Motors 0 - 4 are thumb, index, middle, ring and little finger.
        public const int GloveMotors = 8;
        public const int Wrist = 5;
        public const int Palm = 6; // and 7

        private static volatile bool running, ready;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        public static void Start()
        {
            try
            {
                // Mono looks for native libraries in few places, so load it by its full path first
                string path = Path.Combine(Path.GetDirectoryName(typeof(Haptics).Assembly.Location) ?? "", "bhaptics_library.dll");
                if (File.Exists(path)) LoadLibraryW(path);
                int result = BhapticsSDK2.Initialize("6b33b45f77d7e2a5ee76541b", "npohlDUDSyFFnAFZBaIE");
                if (result != 0) { MelonLogger.Error("bHaptics initialization failed: " + result); return; }
            }
            catch (Exception e)
            {
                MelonLogger.Error("Could not load bhaptics_library.dll - is it in the Mods folder? " + e.Message);
                return;
            }
            running = true;
            new Thread(Connect) { IsBackground = true }.Start();
        }

        public static void Stop()
        {
            if (!running) return;
            running = ready = false;
            try { BhapticsSDK2.StopAll(); } catch { }
        }

        /// <summary>Plays a portal event. CamelCase is fine, the portal only knows lower case names.</summary>
        public static void PlaybackHaptics(string name)
        {
            if (ready) BhapticsSDK2.Play(name.ToLowerInvariant());
        }

        /// <param name="hand">0 = left, 1 = right</param>
        /// <param name="motors">0 - 100 for every motor</param>
        public static void PlayGlove(int hand, int[] motors)
        {
            if (ready) BhapticsSDK2.PlayDot(hand == 0 ? PositionType.GloveL : PositionType.GloveR, 100, motors);
        }

        private static void Connect()
        {
            try
            {
                int status = BhapticsSDK2.CheckWorkspace();
                switch (status)
                {
                    case 0:
                    case 100: MelonLogger.Msg("bHaptics workspace OK."); break;
                    case 2: MelonLogger.Error("bHaptics: API key is invalid."); break;
                    case 3: MelonLogger.Error("bHaptics: app ID is invalid."); break;
                    case 4: MelonLogger.Error("bHaptics: the project has not been deployed in the developer portal."); break;
                    default: MelonLogger.Warning("bHaptics: could not check the project (status " + status + ")."); break;
                }

                for (int i = 0; running && !BhapticsSDK2.IsConnected(); i++)
                {
                    if (i == 30) MelonLogger.Warning("No connection to the bHaptics Player yet. Is it running?");
                    Thread.Sleep(500);
                }
                if (!running) return;

                // The Player needs a moment after connecting until it knows the events
                for (int i = 0; i < 25 && BhapticsSDK2.GetEventTime("heartbeat") <= 0; i++) Thread.Sleep(200);
                foreach (string name in new[] { "heartbeat", "celebration" })
                    if (BhapticsSDK2.GetEventTime(name) <= 0) MelonLogger.Warning($"The bHaptics Player doesn't know the event '{name}'. Is it deployed in the developer portal?");
                if (!running) return;
                ready = true;
                MelonLogger.Msg("Connected to the bHaptics Player.");
                PlaybackHaptics("HeartBeat");
            }
            catch (Exception e) { MelonLogger.Warning("bHaptics connection failed: " + e.Message); }
        }
    }
}
