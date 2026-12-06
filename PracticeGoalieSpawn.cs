using System;
using System.Collections;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Goalie crease poses copied from the level's PlayerPosition markers (rink 1),
    /// then offset onto whichever sheet the player selected.
    /// </summary>
    internal static class PracticeGoalieSpawn
    {
        private static Vector3 blueLocalPos;
        private static Quaternion blueLocalRot = Quaternion.identity;
        private static Vector3 redLocalPos;
        private static Quaternion redLocalRot = Quaternion.identity;
        private static bool cached;

        internal static void Reset()
        {
            cached = false;
        }

        internal static PlayerTeam ResolveGoalieTeam(RinkSlot slot, ulong clientId)
        {
            if (slot == null) return PlayerTeam.Blue;
            if (HasHumanGoalieOnRink(slot, PlayerTeam.Blue, clientId))
                return PlayerTeam.Red;
            return PlayerTeam.Blue;
        }

        internal static bool HasHumanGoalieOnRink(RinkSlot slot, PlayerTeam team, ulong excludeClientId)
        {
            MultiRinkConfig cfg = MultiRinkConfig.Current;
            if (cfg?.Rinks == null || slot == null) return false;

            try
            {
                PlayerManager pm = PuckSingletons.Get<PlayerManager>();
                if (pm == null) return false;

                foreach (Player player in PlayerRegistry.GetPlayers())
                {
                    if (player == null || player.OwnerClientId == excludeClientId) continue;
                    if (player.IsReplay) continue;
                    if (player.Role != PlayerRole.Goalie || player.Team != team) continue;

                    string assigned = MultiRinkService.GetActiveRinkId(player.OwnerClientId);
                    if (assigned != null && assigned == slot.Id) return true;

                    if (player.PlayerBody != null)
                    {
                        int rink = RinkLocator.NearestRink(cfg, player.PlayerBody.transform.position);
                        if (rink >= 0 && rink < cfg.Rinks.Count
                            && cfg.Rinks[rink] != null
                            && cfg.Rinks[rink].Id == slot.Id)
                            return true;
                    }
                }
            }
            catch { }

            return false;
        }

        internal static bool TryGetGoaliePose(RinkSlot slot, PlayerTeam team, out Vector3 position, out Quaternion rotation)
        {
            position = default(Vector3);
            rotation = Quaternion.identity;
            if (slot == null) return false;

            EnsureCached();
            Vector3 local = team == PlayerTeam.Red ? redLocalPos : blueLocalPos;
            rotation = team == PlayerTeam.Red ? redLocalRot : blueLocalRot;

            position = slot.Origin + new Vector3(local.x, 0f, local.z);
            position.y = slot.Origin.y + VanillaRinkCloner.IceSurfaceY + 0.9f;
            return true;
        }

        private static void EnsureCached()
        {
            if (cached) return;
            cached = true;

            // Markers are cached as an offset from rink 1 and then re-based onto whichever
            // sheet the player picked, so only rink 1's own markers may be used. Anything
            // further out belongs to another sheet (or to a clone) and would throw the
            // goalie onto the wrong rink entirely.
            Vector3 primaryOrigin = PrimaryRinkOrigin();

            try
            {
                PlayerPosition[] positions = UnityEngine.Object.FindObjectsByType<PlayerPosition>(FindObjectsSortMode.None);
                for (int i = 0; i < positions.Length; i++)
                {
                    PlayerPosition pp = positions[i];
                    if (pp == null || pp.Role != PlayerRole.Goalie) continue;
                    if (IsUnderCloneRoot(pp.transform)) continue;

                    Vector3 local = pp.transform.position - primaryOrigin;
                    local.y = 0f;
                    if (Mathf.Abs(local.x) > 30f || Mathf.Abs(local.z) > 60f) continue;

                    if (pp.Team == PlayerTeam.Blue)
                    {
                        blueLocalPos = local;
                        blueLocalRot = pp.transform.rotation;
                    }
                    else if (pp.Team == PlayerTeam.Red)
                    {
                        redLocalPos = local;
                        redLocalRot = pp.transform.rotation;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Goalie marker scan failed: " + ex.Message);
            }

            if (blueLocalPos == Vector3.zero && redLocalPos == Vector3.zero)
            {
                blueLocalPos = new Vector3(0f, 0f, 40.2f);
                redLocalPos = new Vector3(0f, 0f, -40.2f);
                blueLocalRot = Quaternion.LookRotation(Vector3.back, Vector3.up);
                redLocalRot = Quaternion.LookRotation(Vector3.forward, Vector3.up);
                Debug.LogWarning("[PHLPractice] Goalie PlayerPosition markers not found — using NetZ fallback.");
            }

            PracticeLog.Info("[PHLPractice] Goalie crease offsets: blue=" + blueLocalPos.ToString("F2") +
                      " red=" + redLocalPos.ToString("F2") +
                      " (rink1 origin " + primaryOrigin.ToString("F1") + ").");
        }

        private static Vector3 PrimaryRinkOrigin()
        {
            MultiRinkConfig cfg = MultiRinkConfig.Current;
            RinkSlot primary = cfg?.Rinks != null && cfg.Rinks.Count > 0 ? cfg.Rinks[0] : null;
            return primary != null ? primary.Origin : Vector3.zero;
        }

        /// <summary>True when the transform lives under one of our spawned clone roots.</summary>
        private static bool IsUnderCloneRoot(Transform t)
        {
            while (t != null)
            {
                if (t.name.StartsWith("PHL_VanillaMultiRink", System.StringComparison.Ordinal) ||
                    t.name.StartsWith("PHLMultiRink", System.StringComparison.Ordinal))
                    return true;
                t = t.parent;
            }
            return false;
        }

        /// <summary>
        /// Body spawn can run while Role is still None, and a later marker claim can
        /// rewrite it to Attacker. Either way the goalie prefab keeps its skater mesh.
        /// Put Role back to Goalie once the body exists so clients re-run cosmetics.
        /// </summary>
        internal static void AffirmSpawnedGoalie(Player player)
        {
            if (player == null || !IsNpcGoalie(player)) return;
            try
            {
                if (player.Role != PlayerRole.Goalie)
                    player.Server_SetGameState(role: PlayerRole.Goalie);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] NPC goalie role affirm failed: " + ex.Message);
            }

            try { player.PlayerBody?.ApplyCustomizations(); }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] NPC goalie body cosmetics failed: " + ex.Message);
            }

            try { player.Stick?.ApplyCustomizations(); }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] NPC goalie stick cosmetics failed: " + ex.Message);
            }

            // Stick angle starts at (0, 0), which holds the stick straight out to the side.
            // The AI writes ServerValue on the server only; clients pose from that value
            // and never hear it unless we send the same RPC a human owner would.
            try
            {
                if (player.PlayerInput != null
                    && player.PlayerInput.StickRaycastOriginAngleInput.ServerValue.sqrMagnitude < 1f)
                {
                    player.PlayerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(30f, 0f);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] NPC goalie stick pose failed: " + ex.Message);
            }

            try { GoaliePoseRelay.Attach(player); }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] NPC goalie pose relay failed: " + ex.Message);
            }
        }

        private static bool IsNpcGoalie(Player player)
        {
            if (player == null || player.IsReplay) return false;
            ulong id = player.OwnerClientId;
            return MaxPractice.GoalieAIManager.IsAIGoalieClientId(id)
                || PuckChasers.GoalieAIManager.IsAIGoalieClientId(id)
                || ComputerGoaliesMode.IsClientId(id);
        }

        private static bool IsGoaliePrefab(PlayerBody body)
        {
            return body != null && body.name.IndexOf("Goalie", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Player ResolvePlayer(PlayerBody body)
        {
            if (body == null) return null;
            if (body.Player != null) return body.Player;
            try
            {
                Player found = PlayerRegistry.GetPlayerByClientId(body.OwnerClientId);
                if (found == null) return null;
                body.Player = found;
                if (found.PlayerBody == null) found.PlayerBody = body;
                return found;
            }
            catch
            {
                return null;
            }
        }

        private static void DressGoalie(PlayerBody body, Player player)
        {
            if (body == null || player == null) return;
            if (player.Role == PlayerRole.Goalie && player.Team != PlayerTeam.None)
            {
                body.ApplyCustomizations();
                if (player.Stick != null) player.Stick.ApplyCustomizations();
                SnapPadsIdle(body);
                return;
            }

            PlayerMesh mesh = body.PlayerMesh;
            if (mesh == null) return;
            mesh.SetLegPadsActive(true);
            if (player.Team == PlayerTeam.None) return;

            PlayerLoadout loadout = player.CustomizationState.GetLoadout(player.Team, PlayerRole.Goalie);
            mesh.SetHeadgearID(loadout.HeadgearID, PlayerRole.Goalie);
            mesh.SetJerseyID(loadout.JerseyID, player.Team);
            if (player.Stick != null)
            {
                player.Stick.SetSkinID(loadout.StickSkinID, player.Team);
                player.Stick.SetShaftTapeID(loadout.StickShaftTapeID);
                player.Stick.SetBladeTapeID(loadout.StickBladeTapeID);
            }
            Debug.Log("[PHLPractice] NPC goalie " + player.OwnerClientId
                + " spawned as " + player.Role + "; forced goalie pads and mask.");
            SnapPadsIdle(body);
        }

        private static void SnapPadsIdle(PlayerBody body)
        {
            PlayerMesh mesh = body != null ? body.PlayerMesh : null;
            if (mesh == null) return;
            // The goalie prefab is authored in the bind pose. Pad state only leaves
            // that pose when slide changes, so a goalie who has not slid yet stays T-posed.
            if (mesh.PlayerLegPadLeft != null)
                mesh.PlayerLegPadLeft.State = PlayerLegPadState.Idle;
            if (mesh.PlayerLegPadRight != null)
                mesh.PlayerLegPadRight.State = PlayerLegPadState.Idle;
        }

        /// <summary>Runs on the server after the goalie prefab is spawned, including when stick spawn threw.</summary>
        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnCharacter))]
        internal static class GoalieNpcAffirmPatch
        {
            [HarmonyFinalizer]
            private static Exception Finalizer(Player __instance, PlayerRole role, Exception __exception)
            {
                if (role != PlayerRole.Goalie || __instance == null) return __exception;
                try { AffirmSpawnedGoalie(__instance); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] NPC goalie affirm failed: " + ex.Message);
                }
                return __exception;
            }
        }

        /// <summary>
        /// Late joiners can spawn the body before the player record exists, so the
        /// first ApplyCustomizations is skipped and the prefab stays in its skater default.
        /// </summary>
        [HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
        internal static class GoalieNpcDressPatch
        {
            [HarmonyPostfix]
            private static void Postfix(PlayerBody __instance)
            {
                if (!IsGoaliePrefab(__instance)) return;
                NetworkManager network = NetworkManager.Singleton;
                if (network == null || !network.IsClient) return;
                __instance.StartCoroutine(DressWhenReady(__instance));
            }

            private static IEnumerator DressWhenReady(PlayerBody body)
            {
                for (int i = 0; i < 45; i++)
                {
                    if (body == null) yield break;
                    Player player = ResolvePlayer(body);
                    if (player != null && player.Team != PlayerTeam.None && IsNpcGoalie(player))
                    {
                        // Role replicates a frame or two after the body. Dressing on the
                        // Attacker default skips the goalie pad pose and leaves the bind pose.
                        if (player.Role != PlayerRole.Goalie && i < 44)
                        {
                            yield return null;
                            continue;
                        }
                        try { DressGoalie(body, player); }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[PHLPractice] NPC goalie dress failed: " + ex.Message);
                        }
                        yield break;
                    }
                    yield return null;
                }
            }
        }

        /// <summary>
        /// A later role write to Attacker re-runs cosmetics and hides the pads again.
        /// NPC goalies on the goalie prefab stay dressed as goalies.
        /// </summary>
        [HarmonyPatch(typeof(PlayerBody), nameof(PlayerBody.ApplyCustomizations))]
        internal static class GoalieNpcCosmeticLockPatch
        {
            [HarmonyPostfix]
            private static void Postfix(PlayerBody __instance)
            {
                if (!IsGoaliePrefab(__instance)) return;
                Player player = __instance.Player;
                if (player == null || player.IsReplay || player.Role == PlayerRole.Goalie) return;
                if (!IsNpcGoalie(player)) return;
                try { DressGoalie(__instance, player); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] NPC goalie cosmetic lock failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// A marker claim or the join auto-team writes Attacker onto the bot. Clients
        /// then skip the goalie pad pose and the mesh stays in the bind pose.
        /// </summary>
        [HarmonyPatch(typeof(Player), nameof(Player.Server_SetGameState))]
        internal static class GoalieNpcRoleLockPatch
        {
            private static bool reentry;

            [HarmonyPostfix]
            private static void Postfix(Player __instance)
            {
                if (reentry || __instance == null || __instance.IsReplay) return;
                if (!IsNpcGoalie(__instance) || __instance.Role == PlayerRole.Goalie) return;
                reentry = true;
                try { __instance.Server_SetGameState(role: PlayerRole.Goalie); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] NPC goalie role lock failed: " + ex.Message);
                }
                finally { reentry = false; }
            }
        }

        /// <summary>
        /// Stock Move() only adds force once velocity is already along that axis.
        /// A goalie standing in the crease never gets the stick-nudge a skater does,
        /// so holding forward leaves them at rest.
        /// </summary>
        [HarmonyPatch(typeof(Movement), "Move")]
        internal static class GoalieMoveFromRestPatch
        {
            private const float StartAcceleration = 4.5f;

            [HarmonyPostfix]
            private static void Postfix(Movement __instance)
            {
                if (__instance == null || __instance.Rigidbody == null || __instance.MovementDirection == null)
                    return;
                if (__instance.Hover != null && !__instance.Hover.IsGrounded)
                    return;
                if (!__instance.MoveForwards && !__instance.MoveBackwards)
                    return;

                PlayerBody body = __instance.GetComponent<PlayerBody>();
                if (body == null || !IsNpcGoalie(body.Player))
                    return;

                Vector3 local = __instance.MovementDirection.InverseTransformVector(__instance.Rigidbody.linearVelocity);
                if (Mathf.Abs(local.z) > 0.15f)
                    return;

                Vector3 force = __instance.MoveForwards
                    ? __instance.MovementDirection.forward
                    : -__instance.MovementDirection.forward;
                __instance.Rigidbody.AddForce(force * StartAcceleration, ForceMode.Acceleration);
            }
        }

        /// <summary>
        /// Copies the goalie's stick and look angles to every client. The AI writes
        /// ServerValue on the server; StickPositioner on each client reads that field
        /// and otherwise stays at (0, 0).
        /// </summary>
        internal sealed class GoaliePoseRelay : MonoBehaviour
        {
            private Player player;
            private Vector2 lastStick;
            private Vector2 lastLook;
            private bool sent;

            internal static void Attach(Player player)
            {
                if (player == null || player.PlayerBody == null) return;
                GoaliePoseRelay relay = player.PlayerBody.GetComponent<GoaliePoseRelay>();
                if (relay == null)
                    relay = player.PlayerBody.gameObject.AddComponent<GoaliePoseRelay>();
                relay.player = player;
                relay.sent = false;
            }

            private void LateUpdate()
            {
                if (player == null || player.PlayerInput == null) return;
                NetworkManager network = NetworkManager.Singleton;
                if (network == null || !network.IsServer) return;

                PlayerInput input = player.PlayerInput;
                Vector2 stick = input.StickRaycastOriginAngleInput.ServerValue;
                Vector2 look = input.LookAngleInput.ServerValue;
                if (sent
                    && (stick - lastStick).sqrMagnitude < 0.04f
                    && (look - lastLook).sqrMagnitude < 0.04f)
                    return;

                sent = true;
                lastStick = stick;
                lastLook = look;
                try
                {
                    short stickX = NetworkUtils.CompressFloatToShort(
                        stick.x, input.MinimumStickRaycastOriginAngle.x, input.MaximumStickRaycastOriginAngle.x);
                    short stickY = NetworkUtils.CompressFloatToShort(
                        stick.y, input.MinimumStickRaycastOriginAngle.y, input.MaximumStickRaycastOriginAngle.y);
                    input.Server_RaycastOriginAngleInputRpc(stickX, stickY, input.RpcTarget.Everyone);

                    short lookX = NetworkUtils.CompressFloatToShort(
                        look.x, input.MinimumLookAngle.x, input.MaximumLookAngle.x);
                    short lookY = NetworkUtils.CompressFloatToShort(
                        look.y, input.MinimumLookAngle.y, input.MaximumLookAngle.y);
                    input.Server_LookAngleInputRpc(lookX, lookY, input.RpcTarget.Everyone);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] NPC goalie pose relay failed: " + ex.Message);
                }
            }
        }
    }
}
