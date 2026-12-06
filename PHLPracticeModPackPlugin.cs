using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    public sealed class PHLPracticeModPackPlugin : IPuckPlugin
    {
        private const string HarmonyId = "PHL.PHLPracticeModPack";
        private static PHLPracticeModPackPlugin instance;
        private Harmony harmony;
        private GameObject runtimeObject;
        private MyMod.Class1 flamiePrac;
        private bool flamieAttempted;
        private bool sessionStarted;

        public bool OnEnable()
        {
            try
            {
                instance = this;
                flamieAttempted = false;
                sessionStarted = false;
                ModRuntimeContext.Initialize();

                if (ModRuntimeContext.IsDedicatedGameServer)
                    return EnableFull(createRuntime: true);

                // Locker room: no Harmony, no Flamie bundle, no LargeLevel.
                // Those hitch the main thread (~1.5s) and leave menu patches running.
                runtimeObject = new GameObject("PHLPracticeModPackRuntime");
                runtimeObject.AddComponent<PHLPracticeModPackRuntime>();
                UnityEngine.Object.DontDestroyOnLoad(runtimeObject);
                Debug.Log("[PHLPractice] Client boot deferred (Harmony/Flamie/LargeLevel wait for a session).");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[PHLPractice] Enable failed: " + ex);
                return false;
            }
        }

        internal static void TickLazySession()
        {
            instance?.EnsureClientSessionStarted();
        }

        private void EnsureClientSessionStarted()
        {
            if (sessionStarted || ModRuntimeContext.IsDedicatedGameServer)
                return;

            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsClient)
                return;

            sessionStarted = true;
            try
            {
                EnableFull(createRuntime: false);
            }
            catch (Exception ex)
            {
                Debug.LogError("[PHLPractice] Deferred session enable failed: " + ex);
            }
        }

        private bool EnableFull(bool createRuntime)
        {
            harmony = new Harmony(HarmonyId);
            RinkScoreboardTab.ResetForEnable();
            ModPatchInstaller.InstallAll(harmony);

            MultiRinkConfig.LoadServerConfig();
            TrainingObjectManager.SkipAutoStartForMultiRink = MultiRinkConfig.Current.EnableMultiRink;
            PracticeLog.Verbose = MultiRinkConfig.Current.VerboseLogging;
            FlamieLog.Verbose = PracticeLog.Verbose;
            MultiSheetClientSettings.Load();
            MultiSheetClientSettings.ApplyLoadedPreferences();
            FlamiePracFeatures.RadioServerDrivenOnly = true;
            FlamiePracFeatures.IsSlidablePhysicsLocked = RinkStripModeUtil.IsSlidablePhysicsLocked;
            RadioHudUI.ShouldSuppressStandalone = () => true;
            LargeLevelHost.TryEnable(harmony);
            RinkMotdService.Initialize();
            RinkStripVote.Initialize();
            GoaliePracticeLookTarget.Initialize();
            NapSleepSync.Initialize();

            if (createRuntime)
            {
                runtimeObject = new GameObject("PHLPracticeModPackRuntime");
                runtimeObject.AddComponent<PHLPracticeModPackRuntime>();
                UnityEngine.Object.DontDestroyOnLoad(runtimeObject);
            }

            PremiumMembersAnnouncer.Install(runtimeObject);
            if (ModRuntimeContext.ShouldInstallClientPresentation())
            {
                if (runtimeObject.GetComponent<StockPuckHider>() == null)
                    runtimeObject.AddComponent<StockPuckHider>();
                CptThinSkaterOverride.Apply();
            }

            TryEnableFlamie();

            string buildStamp = System.IO.File.GetLastWriteTime(
                typeof(PHLPracticeModPackPlugin).Assembly.Location).ToString("yyyy-MM-dd HH:mm:ss");
            var commandList = new System.Collections.Generic.List<string>();
            foreach (RinkSlot slot in MultiRinkConfig.Current.Rinks)
            {
                if (slot != null && !string.IsNullOrEmpty(slot.Command)) commandList.Add(slot.Command);
            }
            Debug.Log($"[PHLPractice] Enabled role={ModRuntimeContext.RoleLabel} patches={ModPatchInstaller.InstalledCount} " +
                      $"(build {buildStamp}, {commandList.Count} rinks, flamie={(flamiePrac != null)}). Commands: " +
                      string.Join(" ", commandList) + " /rinks /ep /multirink-dump");
            return true;
        }

        private void TryEnableFlamie()
        {
            if (flamiePrac != null || flamieAttempted)
                return;

            flamieAttempted = true;
            flamiePrac = new MyMod.Class1();
            if (!flamiePrac.OnEnable())
            {
                Debug.LogError("[PHLPractice] FlamiePrac failed to enable — MultiSheet continues without training props.");
                flamiePrac = null;
                return;
            }

            Debug.Log("[PHLPractice] FlamiePrac enabled.");
        }

        public bool OnDisable()
        {
            try
            {
                instance = null;
                flamieAttempted = false;
                sessionStarted = false;
                ModSessionTeardown.OnModDisable();

                if (flamiePrac != null)
                {
                    try { flamiePrac.OnDisable(); }
                    catch (Exception ex) { Debug.LogWarning("[PHLPractice] FlamiePrac disable failed: " + ex.Message); }
                    flamiePrac = null;
                }

                RinkMotdService.Teardown();
                PremiumMembersAnnouncer.Teardown();
                RinkStripVote.Teardown();
                GoaliePracticeLookTarget.Teardown();
                NapSleepSync.Teardown();
                NapIdleService.Teardown();
                FlamiePracFeatures.RadioServerDrivenOnly = false;
                FlamiePracFeatures.IsSlidablePhysicsLocked = null;
                RadioHudUI.ShouldSuppressStandalone = null;
                LargeLevelHost.Disable();
                PracticeFlowClient.Reset();
                PracticeFlowServer.Reset();
                ModRuntimeContext.Reset();

                try { harmony?.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[PHLPractice] UnpatchSelf failed: " + ex.Message); }
                harmony = null;

                if (runtimeObject != null)
                {
                    UnityEngine.Object.Destroy(runtimeObject);
                    runtimeObject = null;
                }

                PracticeLog.Info("[PHLPractice] Disabled.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[PHLPractice] Disable failed: " + ex);
                return false;
            }
        }
    }
}
