using Bhaptics.SDK2;
using MelonLoader;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TouchGrassVR_bhaptics
{
    /// <summary>
    /// TactGlove output. Always sends all 8 motors of the DK3; according to the bHaptics docs the DK2 plays
    /// the strongest of wrist (5) and palm (6, 7) on its single wrist motor, so both versions work the same way.
    /// </summary>
    public static class Gloves
    {
        public const int MotorCount = 8;
        public const int Wrist = 5;
        public const int Palm = 6; // and 7

        private static readonly string[] motorNames = { "thumb", "index", "middle", "ring", "little", "wrist", "palm (DK2: wrist)", "palm (DK2: wrist)" };
        private static readonly PositionType[] positions = { PositionType.GloveL, PositionType.GloveR };
        private static volatile bool running, ready, testing, testRequested;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        public static void Start(string appId, string apiKey)
        {
            try
            {
                string path = Path.Combine(Path.GetDirectoryName(typeof(Gloves).Assembly.Location) ?? "", "bhaptics_library.dll");
                if (File.Exists(path)) LoadLibraryW(path);
                int result = BhapticsSDK2.Initialize(appId, apiKey);
                if (result != 0) { MelonLogger.Error("bHaptics initialization failed: " + result); return; }
            }
            catch (Exception e)
            {
                MelonLogger.Error("Could not load bhaptics_library.dll - is it in the Mods folder? " + e.Message);
                return;
            }
            running = true;
            new Thread(Watch) { IsBackground = true }.Start();
        }

        public static void Stop()
        {
            if (!running) return;
            running = false;
            try { BhapticsSDK2.StopAll(); } catch { }
        }

        public static void RequestMotorTest() => testRequested = true;

        public static void Play(int hand, int[] motors)
        {
            if (!ready || testing) return;
            BhapticsSDK2.PlayDot(positions[hand], 100, motors);
        }

        private static void Watch()
        {
            try
            {
                MelonLogger.Msg("bHaptics library " + BhapticsSDK2.Version());
                bool[] tested = new bool[2];
                bool[] connected = new bool[2];
                for (int round = 0; running; round++)
                {
                    ready = BhapticsSDK2.IsConnected();
                    if (round == 30 && !ready) MelonLogger.Warning("No connection to the bHaptics Player yet. Is it running?");
                    if (ready)
                    {
                        bool request = testRequested;
                        testRequested = false;
                        for (int hand = 0; hand < 2; hand++)
                        {
                            bool now = BhapticsSDK2.IsDeviceConnected(positions[hand]);
                            if (now != connected[hand]) MelonLogger.Msg(positions[hand] + (now ? " connected" : " disconnected"));
                            connected[hand] = now;
                            if (request && !now) MelonLogger.Warning(positions[hand] + " is not connected in the bHaptics Player");
                            if (!now || (tested[hand] && !request)) continue;
                            tested[hand] = true;
                            MotorTest(hand);
                        }
                    }
                    Thread.Sleep(500);
                }
            }
            catch (Exception e) { MelonLogger.Warning("bHaptics thread stopped: " + e); }
            finally { testing = false; }
        }

        /// <summary>One motor after the other. Also shows on startup that the mod is working.</summary>
        private static void MotorTest(int hand)
        {
            testing = true;
            MelonLogger.Msg($"Motor test {positions[hand]}: 0 to {MotorCount - 1}, one after the other");
            for (int i = 0; i < MotorCount && running; i++)
            {
                int[] motors = new int[MotorCount];
                motors[i] = 40;
                MelonLogger.Msg($"  motor {i} = {motorNames[i]}");
                BhapticsSDK2.PlayDot(positions[hand], 400, motors);
                Thread.Sleep(700);
            }
            testing = false;
        }
    }
}
