using System;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Server-side interest throttle.
    ///
    /// A client gets the game's normal send rate for objects on the rink their body
    /// is standing on. Other rinks that have a human on them are sent no faster than
    /// OffRinkSyncHz. A rink with no human body is sent at 1 Hz. Clients with no
    /// spawned body (still in the MOTD) use those same caps.
    ///
    /// The pre-B1213 build did this by replacing SynchronizedObjectManager.Server_ServerTick.
    /// Current Puck plans each send in SynchronizedObjectSendPlanner.PlanSend, so the
    /// cap is applied to the LOD divisor before that method decides whether this tick
    /// includes the object.
    /// </summary>
    internal static class MultiRinkSyncThrottle
    {
        private static Harmony harmony;
        private static bool enabled;
        private static bool warnedUnavailable;

        private static MultiRinkConfig config;
        private const int EmptyRinkHz = 1;

        private static int offRinkHz = 10;
        private static int playerRink = -1;
        private static byte offRinkDivisor = 1;
        private static byte emptyRinkDivisor = 1;
        private const int OccupancyRefreshTicks = 25;
        private const int UnknownRink = -2;

        private static uint occupancyTick = uint.MaxValue;
        private static int occupiedMask;
        private static int[] occupancyCounts = new int[0];

        // Plan runs once per player against the same snapshot each tick, so an
        // object's rink is resolved once per tick and shared by every player.
        private static uint rinkCacheTick = uint.MaxValue;
        private static int[] rinkByIndex = new int[0];
        private static uint currentTick;
        private static int objectRink = UnknownRink;
        private static AccessTools.FieldRef<SynchronizedObjectSendPlanner, uint> PlannerTickCount;

        internal static void Enable(MultiRinkConfig cfg)
        {
            if (enabled) return;
            if (cfg == null || cfg.Rinks == null || cfg.Rinks.Count < 2) return;
            if (cfg.OffRinkSyncHz <= 0)
            {
                Debug.Log("[PHLPractice] SyncThrottle disabled by config (OffRinkSyncHz=0).");
                return;
            }

            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            MethodInfo plan = AccessTools.Method(typeof(SynchronizedObjectSendPlanner), "Plan");
            MethodInfo planObject = AccessTools.Method(typeof(SynchronizedObjectSendPlanner), "PlanObject");
            MethodInfo planSend = AccessTools.Method(typeof(SynchronizedObjectSendPlanner), "PlanSend");
            if (plan == null || planObject == null || planSend == null)
            {
                if (!warnedUnavailable)
                {
                    warnedUnavailable = true;
                    Debug.LogWarning("[PHLPractice] SyncThrottle: Plan/PlanObject/PlanSend not found. Off-rink sync left at the game rate.");
                }
                return;
            }

            try { PlannerTickCount = AccessTools.FieldRefAccess<SynchronizedObjectSendPlanner, uint>("tickCount"); }
            catch { PlannerTickCount = null; }
            if (PlannerTickCount == null)
                Debug.LogWarning("[PHLPractice] SyncThrottle: planner tickCount not found. Off-rink sends will not be staggered.");

            config = cfg;
            offRinkHz = Mathf.Max(1, cfg.OffRinkSyncHz);
            harmony = new Harmony("PHL.PHLPracticeModPack.SyncThrottle");
            try
            {
                harmony.Patch(plan, prefix: new HarmonyMethod(typeof(MultiRinkSyncThrottle), nameof(PlanPrefix)));
                harmony.Patch(planObject, prefix: new HarmonyMethod(typeof(MultiRinkSyncThrottle), nameof(PlanObjectPrefix)));
                harmony.Patch(planSend,
                    prefix: new HarmonyMethod(typeof(MultiRinkSyncThrottle), nameof(PlanSendPrefix)),
                    finalizer: new HarmonyMethod(typeof(MultiRinkSyncThrottle), nameof(PlanSendFinalizer)));
                enabled = true;
                Debug.Log("[PHLPractice] SyncThrottle enabled: own rink at the game rate, occupied rinks at " +
                          offRinkHz + " Hz, empty rinks at " + EmptyRinkHz + " Hz (" + cfg.Rinks.Count + " rinks).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] SyncThrottle install failed: " + ex.Message);
                try { harmony?.UnpatchSelf(); } catch { }
                harmony = null;
                enabled = false;
            }
        }

        internal static void Disable()
        {
            if (!enabled && harmony == null) return;
            enabled = false;
            config = null;
            playerRink = -1;
            offRinkDivisor = 1;
            emptyRinkDivisor = 1;
            occupancyTick = uint.MaxValue;
            occupiedMask = 0;
            rinkCacheTick = uint.MaxValue;
            objectRink = UnknownRink;
            try { harmony?.UnpatchSelf(); } catch { }
            harmony = null;
        }

        private static void PlanPrefix(SynchronizedPlayerState playerState, uint tickCount, int tickRate)
        {
            int rate = Mathf.Max(1, tickRate);
            offRinkDivisor = ToDivisor(rate, offRinkHz);
            emptyRinkDivisor = ToDivisor(rate, EmptyRinkHz);
            RefreshOccupancy(tickCount);
            currentTick = tickCount;

            playerRink = -1;
            objectRink = UnknownRink;
            Player player = playerState != null ? playerState.Player : null;
            if (player != null && player.PlayerBody != null)
                playerRink = RinkLocator.NearestRink(config, player.PlayerBody.transform.position);
        }

        // Packet positions are chunk-local by the time PlanSend runs. Nearest-rink on
        // those coordinates puts every sheet on rink 1, so a player on rink 5 was
        // throttled to the empty-sheet rate. The snapshot still has the world pose.
        private static void PlanObjectPrefix(SynchronizedObjectSnapshot snapshot, int index)
        {
            objectRink = UnknownRink;
            if (snapshot == null || index < 0)
                return;

            if (rinkCacheTick != currentTick)
            {
                rinkCacheTick = currentTick;
                int count = snapshot.Count;
                if (rinkByIndex.Length < count)
                    rinkByIndex = new int[count + 16];
                for (int i = 0; i < count; i++)
                    rinkByIndex[i] = UnknownRink;
            }

            if (index >= rinkByIndex.Length)
            {
                objectRink = RinkLocator.NearestRink(config, snapshot.GetPosition(index));
                return;
            }

            int rink = rinkByIndex[index];
            if (rink == UnknownRink)
            {
                rink = RinkLocator.NearestRink(config, snapshot.GetPosition(index));
                rinkByIndex[index] = rink;
            }
            objectRink = rink;
        }

        // PlanSend gates on tickCount % divisor and refreshes reliably once tickRate
        // ticks have passed. With a raised divisor every throttled object passes that
        // gate on the same tick and is also due its reliable refresh there, so all
        // off-rink objects went out as one reliable burst once a second. Each object
        // is phase-shifted by its id for the duration of PlanSend so the sends spread
        // over the whole interval. The shift is constant per object and divisor, so
        // LastFullSendTick stays consistent between calls.
        private static void PlanSendPrefix(SynchronizedObjectSendPlanner __instance,
            SynchronizedObjectData synchronizedObjectData, ref SynchronizedObjectSendState sendState,
            out uint __state)
        {
            __state = 0;
            if (!enabled || config == null || objectRink == UnknownRink || PlannerTickCount == null)
                return;

            if (playerRink >= 0 && objectRink == playerRink)
                return;

            byte cap = RinkHasHuman(objectRink) ? offRinkDivisor : emptyRinkDivisor;
            if (cap <= 1)
                return;

            SynchronizedObjectLodSelection selection = sendState.LodSelection;
            if (selection.TickRateDivisor < cap)
            {
                selection.TickRateDivisor = cap;
                sendState.LodSelection = selection;
            }

            uint divisor = selection.TickRateDivisor;
            uint phase = (divisor - synchronizedObjectData.NetworkObjectId % divisor) % divisor;
            if (phase == 0)
                return;

            ref uint tick = ref PlannerTickCount(__instance);
            __state = phase;
            tick += phase;
        }

        private static void PlanSendFinalizer(SynchronizedObjectSendPlanner __instance, uint __state)
        {
            if (__state == 0 || PlannerTickCount == null)
                return;
            PlannerTickCount(__instance) -= __state;
        }

        private static byte ToDivisor(int tickRate, int hz)
        {
            int divisor = Mathf.RoundToInt(tickRate / (float)Mathf.Max(1, hz));
            if (divisor < 1) divisor = 1;
            if (divisor > 255) divisor = 255;
            return (byte)divisor;
        }

        private static void RefreshOccupancy(uint tickCount)
        {
            if (occupancyTick != uint.MaxValue && tickCount - occupancyTick < OccupancyRefreshTicks)
                return;
            occupancyTick = tickCount;

            int needed = Mathf.Max(config.Rinks.Count, 1);
            if (occupancyCounts.Length != needed)
                occupancyCounts = new int[needed];
            RinkMotdService.CountPlayersPerRink(config, occupancyCounts);

            int mask = 0;
            int limit = occupancyCounts.Length < 31 ? occupancyCounts.Length : 31;
            for (int i = 0; i < limit; i++)
            {
                if (occupancyCounts[i] > 0)
                    mask |= 1 << i;
            }
            occupiedMask = mask;
        }

        private static bool RinkHasHuman(int rink)
        {
            if (rink < 0 || rink >= 31)
                return true;
            return (occupiedMask & (1 << rink)) != 0;
        }
    }
}
