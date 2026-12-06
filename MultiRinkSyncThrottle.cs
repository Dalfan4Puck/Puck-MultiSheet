using System;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Server-side interest throttle (pre-B1213).
    ///
    /// Older Puck exposed Server_ServerTick + Server_GatherSynchronizedObjectData + a
    /// broadcast RPC. This class replaced that tick to send full-rate sync only for the
    /// client's own rink.
    ///
    /// B1213 replaced that surface with Server_Tick → Snapshot.Capture → per-player
    /// SendPlanner (LOD/culling) → Server_SynchronizeObjectsRpc. Until a planner-based
    /// rewrite lands, throttle stays off on current Steam Puck and lets vanilla LOD handle
    /// far objects. Chunk sync (CL_*) remains the correctness path for multi-rink positions.
    /// </summary>
    internal static class MultiRinkSyncThrottle
    {
        private static Harmony harmony;
        private static bool enabled;
        private static bool warnedUnavailable;

        internal static void Enable(MultiRinkConfig config)
        {
            if (enabled) return;
            if (config == null || config.Rinks == null || config.Rinks.Count < 2) return;
            if (config.OffRinkSyncHz <= 0)
            {
                PracticeLog.Info("[PHLPractice] SyncThrottle disabled by config (OffRinkSyncHz=0).");
                return;
            }
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            MethodInfo legacyTick = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_ServerTick");
            MethodInfo gather = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_GatherSynchronizedObjectData");
            if (legacyTick == null || gather == null)
            {
                if (!warnedUnavailable)
                {
                    warnedUnavailable = true;
                    PracticeLog.Info("[PHLPractice] SyncThrottle: B1213 sync surface detected " +
                              "(no Server_ServerTick/Gather). Leaving vanilla per-player LOD active; " +
                              "chunk sync still encodes multi-rink positions.");
                }
                return;
            }

            // Legacy path retained for older Puck.dll — not used on current Steam builds.
            harmony = new Harmony("PHL.PHLPracticeModPack.SyncThrottle");
            try
            {
                harmony.Patch(legacyTick,
                    new HarmonyMethod(typeof(MultiRinkSyncThrottle), nameof(ServerTickPrefixLegacyNoop)));
                enabled = true;
                PracticeLog.Info("[PHLPractice] SyncThrottle: legacy tick present but multi-rink " +
                          "rewrite is Snapshot-based — throttle left as no-op pass-through.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] SyncThrottle install failed: " + ex.Message);
                try { harmony?.UnpatchSelf(); } catch { }
                harmony = null;
            }
        }

        internal static void Disable()
        {
            if (!enabled && harmony == null) return;
            enabled = false;
            try { harmony?.UnpatchSelf(); } catch { }
            harmony = null;
        }

        // Intentionally pass through — keeps Harmony install/test path without replacing the tick.
        private static bool ServerTickPrefixLegacyNoop() => true;
    }
}
