using System;
using System.Collections.Generic;
using MaxPractice;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Per-rink shootaround: one AI goalie in each net. Uses the same GoalieAI as the
    /// rink 1 training goalie, with that rink's own net pinned so it does not walk home
    /// to rink 1. Client ids are not the training or puck-chasers ids.
    /// </summary>
    internal static class ComputerGoaliesMode
    {
        internal const ulong IdBase = 9211100;
        internal const ulong IdLimit = 9211120;

        private static readonly Vector3 RedNetLocal = new Vector3(-0.38f, 0f, -41.02f);
        private static readonly Vector3 BlueNetLocal = new Vector3(-0.38f, 0f, 41.02f);
        private static readonly Vector3 RedCreaseLocal = new Vector3(-0.38f, 0f, -39.17f);
        private static readonly Vector3 BlueCreaseLocal = new Vector3(-0.38f, 0f, 39.17f);

        private static readonly Dictionary<int, Player> redByRink = new Dictionary<int, Player>();
        private static readonly Dictionary<int, Player> blueByRink = new Dictionary<int, Player>();

        internal static bool IsClientId(ulong clientId)
        {
            return clientId >= IdBase && clientId < IdLimit;
        }

        internal static bool IsGoalie(Player player)
        {
            if (player == null) return false;
            foreach (Player red in redByRink.Values)
                if (red == player) return true;
            foreach (Player blue in blueByRink.Values)
                if (blue == player) return true;
            return false;
        }

        internal static bool IsRunningOnRink(int rinkIndex)
        {
            if (redByRink.TryGetValue(rinkIndex, out Player red) && IsAlive(red))
                return true;
            if (blueByRink.TryGetValue(rinkIndex, out Player blue) && IsAlive(blue))
                return true;
            return false;
        }

        internal static void Apply(int rinkIndex, RinkStripMode mode)
        {
            if (mode == RinkStripMode.ComputerGoalies)
                StartOnRink(rinkIndex);
            else
                StopOnRink(rinkIndex);
        }

        internal static void StopAll()
        {
            int[] rinks = new int[redByRink.Count + blueByRink.Count];
            int n = 0;
            foreach (int rink in redByRink.Keys)
                rinks[n++] = rink;
            foreach (int rink in blueByRink.Keys)
            {
                bool seen = false;
                for (int i = 0; i < n; i++)
                    if (rinks[i] == rink) seen = true;
                if (!seen && n < rinks.Length)
                    rinks[n++] = rink;
            }
            for (int i = 0; i < n; i++)
                StopOnRink(rinks[i]);
        }

        private static void StartOnRink(int rinkIndex)
        {
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            EmptyRinkSimulation.Wake(rinkIndex);
            if (!TryGetRinkOrigin(rinkIndex, out Vector3 origin))
            {
                PracticeLog.Info("[ComputerGoalies] Cannot start — missing rink " + (rinkIndex + 1));
                return;
            }

            SpawnOne(rinkIndex, origin, red: true);
            SpawnOne(rinkIndex, origin, red: false);
            PracticeLog.Info("[ComputerGoalies] Both nets filled on rink " + (rinkIndex + 1));
        }

        private static void StopOnRink(int rinkIndex)
        {
            DespawnOne(rinkIndex, red: true);
            DespawnOne(rinkIndex, red: false);
        }

        private static void SpawnOne(int rinkIndex, Vector3 origin, bool red)
        {
            Dictionary<int, Player> table = red ? redByRink : blueByRink;
            if (table.TryGetValue(rinkIndex, out Player existing) && IsAlive(existing))
                return;
            if (existing != null)
                DespawnOne(rinkIndex, red);

            ulong clientId = IdBase + (ulong)(rinkIndex * 2) + (red ? 0UL : 1UL);
            PlayerTeam team = red ? PlayerTeam.Red : PlayerTeam.Blue;
            Vector3 net = origin + (red ? RedNetLocal : BlueNetLocal);
            Vector3 crease = origin + (red ? RedCreaseLocal : BlueCreaseLocal);
            crease.y = 0f;
            net.y = 0f;
            Quaternion rot = Quaternion.LookRotation(red ? Vector3.forward : Vector3.back);

            try
            {
                Player player = PlayerRegistry.GetPlayerByClientId(clientId);
                if (player != null && !IsAlive(player) && player.PlayerBody == null)
                {
                    bool spawned = false;
                    try { spawned = player.NetworkObject != null && player.NetworkObject.IsSpawned; }
                    catch { }
                    if (!spawned) player = null;
                }
                if (player == null)
                {
                    player = PuckApiCompat.SpawnPlayer(
                        clientId,
                        new PlayerGameState
                        {
                            Phase = PlayerPhase.Play,
                            Team = team,
                            Role = PlayerRole.Goalie
                        },
                        StockGoalieCosmetics(),
                        PlayerHandedness.Right,
                        "cg" + clientId,
                        red ? "CPU Red" : "CPU Blue",
                        red ? 31 : 30,
                        0,
                        0,
                        false,
                        false);
                }

                if (player == null)
                {
                    Debug.LogError("[ComputerGoalies] Failed to spawn " + (red ? "red" : "blue")
                        + " on rink " + (rinkIndex + 1));
                    return;
                }

                MaxPracticePlugin.FakePlayers.Add(player);
                table[rinkIndex] = player;

                if (player.PlayerBody == null)
                    player.Server_SpawnCharacter(crease, rot, PlayerRole.Goalie);

                if (player.PlayerBody == null)
                {
                    Debug.LogError("[ComputerGoalies] No body for " + clientId);
                    return;
                }

                GoalieAI ai = player.PlayerBody.GetComponent<GoalieAI>();
                if (ai == null)
                    ai = player.PlayerBody.gameObject.AddComponent<GoalieAI>();
                ai.controlledPlayer = player;
                ai.team = team;
                ai.PinNet(net);
            }
            catch (Exception ex)
            {
                Debug.LogError("[ComputerGoalies] Spawn failed on rink " + (rinkIndex + 1)
                    + ": " + ex.Message);
            }
        }

        private static void DespawnOne(int rinkIndex, bool red)
        {
            Dictionary<int, Player> table = red ? redByRink : blueByRink;
            if (!table.TryGetValue(rinkIndex, out Player player))
                return;
            table.Remove(rinkIndex);
            if (player == null) return;

            try { MaxPracticePlugin.FakePlayers.Remove(player); } catch { }
            try
            {
                if (player.PlayerBody != null)
                    player.Server_DespawnCharacter();
                if (player.NetworkObject != null && player.NetworkObject.IsSpawned)
                    player.NetworkObject.Despawn();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ComputerGoalies] Despawn failed: " + ex.Message);
            }
        }

        private static bool IsAlive(Player player)
        {
            try
            {
                return player != null
                    && player.NetworkObject != null
                    && player.NetworkObject.IsSpawned
                    && player.PlayerBody != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetRinkOrigin(int rinkIndex, out Vector3 origin)
        {
            origin = Vector3.zero;
            MultiRinkConfig cfg = MultiRinkConfig.Current;
            if (cfg?.Rinks == null || rinkIndex < 0 || rinkIndex >= cfg.Rinks.Count)
                return false;
            RinkSlot slot = cfg.Rinks[rinkIndex];
            if (slot == null) return false;
            origin = slot.Origin;
            return true;
        }

        private static PlayerCustomizationState StockGoalieCosmetics()
        {
            return new PlayerCustomizationState
            {
                FlagID = -1,
                MustacheID = -1,
                BeardID = -1,
                HeadgearIDBlueAttacker = 513,
                HeadgearIDRedAttacker = 513,
                HeadgearIDBlueGoalie = 526,
                HeadgearIDRedGoalie = 526,
                JerseyIDBlueAttacker = 2048,
                JerseyIDRedAttacker = 2048,
                JerseyIDBlueGoalie = 2048,
                JerseyIDRedGoalie = 2048,
                StickSkinIDBlueAttacker = 2621,
                StickSkinIDRedAttacker = 2621,
                StickSkinIDBlueGoalie = 2621,
                StickSkinIDRedGoalie = 2621,
                StickShaftTapeIDBlueAttacker = -1,
                StickShaftTapeIDRedAttacker = -1,
                StickShaftTapeIDBlueGoalie = -1,
                StickShaftTapeIDRedGoalie = -1,
                StickBladeTapeIDBlueAttacker = -1,
                StickBladeTapeIDRedAttacker = -1,
                StickBladeTapeIDBlueGoalie = -1,
                StickBladeTapeIDRedGoalie = -1,
            };
        }
    }
}
