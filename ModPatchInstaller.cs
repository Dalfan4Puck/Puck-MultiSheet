using System;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Role-scoped Harmony install — replaces blanket PatchAll.
    /// </summary>
    internal static class ModPatchInstaller
    {
        private static int installedCount;
        private static Harmony installedHarmony;
        private static bool ctuCompatInstalled;
        private static float nextCtuProbeUnscaled;

        internal static int InstalledCount => installedCount;

        internal static void InstallAll(Harmony harmony)
        {
            if (harmony == null) throw new ArgumentNullException(nameof(harmony));

            installedHarmony = harmony;
            installedCount = 0;
            ctuCompatInstalled = false;
            nextCtuProbeUnscaled = 0f;
            ModRuntimeContext.Initialize();

            PatchTypes(harmony, SharedPatchTypes);
            TryInstallDeferredCtuCompat(harmony);

            // Server sim patches: dedicated always; joinable clients keep them for host / no-op prefixes.
            if (ModRuntimeContext.IsDedicatedGameServer || ModRuntimeContext.ShouldInstallClientPatches())
                PatchServerManual(harmony);

            if (ModRuntimeContext.ShouldInstallClientPatches())
            {
                PatchTypes(harmony, ClientPatchTypes);
                InstallClientPresentation(harmony);
            }

            PracticeLog.Info("[PHLPractice] Patch install: role=" + ModRuntimeContext.RoleLabel +
                      " dedicated=" + ModRuntimeContext.IsDedicatedGameServer +
                      " count=" + installedCount);
        }

        internal static void InstallClientPresentation(Harmony harmony)
        {
            if (!ModRuntimeContext.ShouldInstallClientPresentation()) return;

            if (!MultiSheetClientSettings.SkipMinimap)
                MinimapRinkView.InstallPatch(harmony);

            PatchNestedTypes(harmony, typeof(MinimapSessionOverride), "BlockShowWhileSuppressedPatch");

            if (MultiSheetClientSettings.AllowRinkChanges)
                TrlReskinBridge.SetHarmony(harmony);
        }

        /// <summary>
        /// CTU loads after MultiSheet on dedicated servers — retry until its assembly is present.
        /// Goal-frame meshes are authored in rink-1 world space; without these patches every
        /// offset clone draws its net/frame on rink 1.
        /// </summary>
        internal static bool TryInstallDeferredCtuCompat(Harmony harmony)
        {
            if (ctuCompatInstalled) return true;
            harmony = harmony ?? installedHarmony;
            if (harmony == null) return false;

            // AccessTools.TypeByName falls back to scanning every type in every assembly
            // when the name is missing (~200 ms). This runs every second while CTU is
            // absent, so use the per-assembly hash lookup instead.
            if (PuckApiCompat.ResolveType("CompetitivePuckTweaks.src.ArenaUniformScaleRuntimeSync") == null)
                return false;

            if (ModRuntimeContext.IsDedicatedGameServer)
                InstallCtuMultiRinkCompatDedicated(harmony);
            else
                InstallCtuMultiRinkCompat(harmony);

            ctuCompatInstalled = true;
            // Unconditional — PracticeLog.Info is Verbose-gated and this must be visible on VPS boots.
            Debug.Log("[PHLPractice] CTU multi-rink compat patches installed (deferred"
                      + (ModRuntimeContext.IsDedicatedGameServer ? ", dedicated skip-clone-apply" : "")
                      + ").");
            return true;
        }

        internal static void TickDeferredInstalls()
        {
            if (ctuCompatInstalled) return;

            // CTU may load after MultiSheet (client locker, dedicated plugin order).
            float now = Time.unscaledTime;
            if (now < nextCtuProbeUnscaled)
                return;
            nextCtuProbeUnscaled = now + 1f;

            if (ModRuntimeContext.IsDedicatedGameServer)
            {
                TryInstallDeferredCtuCompat(installedHarmony);
                return;
            }

            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || (!nm.IsClient && !nm.IsServer))
                return;

            TryInstallDeferredCtuCompat(installedHarmony);
        }

        private static void InstallCtuMultiRinkCompat(Harmony harmony)
        {
            PatchNestedTypes(
                harmony,
                typeof(CtuArenaMultiRinkCompat),
                "ResolveCenterIcePatch",
                "GetCenterIcePatch",
                "ScalePointFromCenterPatch",
                "ApplyScaledWorldTransformPatch",
                "ApplyFromConfigPostfixPatch",
                "ScaleGeometryRootsPatch",
                "BuildScaledLocalMeshPatch",
                "CtuVisualProxyLateUpdateSkipPatch",
                "VisualProxyApplyPatch",
                "GoalApplyFromConfigPatch",
                "GetOpeningTowardCenterWorldPatch",
                "GoalFrameBundledMeshPatch");
        }

        /// <summary>
        /// Dedicated needs the clone-goal skip / per-rink opening so puck-vs-post
        /// colliders stay on each sheet. Do not install ApplyAllGoals (boot wedge).
        /// </summary>
        private static void InstallCtuMultiRinkCompatDedicated(Harmony harmony)
        {
            PatchNestedTypes(
                harmony,
                typeof(CtuArenaMultiRinkCompat),
                "ResolveCenterIcePatch",
                "GetCenterIcePatch",
                "ScalePointFromCenterPatch",
                "ApplyScaledWorldTransformPatch",
                "ScaleGeometryRootsPatch",
                "GoalApplyFromConfigPatch",
                "GetOpeningTowardCenterWorldPatch",
                "GoalFrameBundledMeshPatch");
        }

        private static void PatchServerManual(Harmony harmony)
        {
            PracticeFlowServer.InstallSpawnPatch(harmony);
            PatchTypes(harmony, ServerPatchTypes);
            PatchNestedTypes(harmony, typeof(CptSpawnCompat), "MovementStartClaimPrefixPatch", "MovementStartCompatPatch", "MovementStartNreFinalizerPatch", "PlayerBodyPostSpawnCompatPatch");
        }

        private static readonly Type[] SharedPatchTypes =
        {
            typeof(RinkCommands),
        };

        private static readonly Type[] ServerPatchTypes =
        {
            typeof(PracticePhaseLockPatch),
            typeof(PracticeWarmupTimerPatch),
            typeof(PracticePositionSelectTogglePatch),
            typeof(PracticeBlockPositionRolePatch),
            typeof(PracticeGoalieSpawn.GoalieNpcAffirmPatch),
            typeof(PracticeGoalieSpawn.GoalieNpcRoleLockPatch),
            typeof(PracticeGoalieSpawn.GoalieMoveFromRestPatch),
            typeof(RinkStripVoteCastVotePatch),
            typeof(RinkStripVoteRestrictVotersPatch),
            typeof(NapSleepSync_ToggleNapPatch),
            typeof(NapSleepSync_StandUpPatch),
            typeof(NapSleepSync_ClearClientPatch),
            typeof(NapIdleService_StandUpPatch),
            typeof(NapIdleService_ClearClientPatch),
        };

        private static readonly Type[] ClientPatchTypes =
        {
            typeof(GoalieTrackPuckPatch),
            typeof(PracticeGoalieSpawn.GoalieNpcDressPatch),
            typeof(PracticeGoalieSpawn.GoalieNpcCosmeticLockPatch),
            typeof(PracticeSelectScreenShowPatch),
            typeof(PracticeTeamSelectHidePatch),
            typeof(PracticeTeamSelectHiddenPatch),
            typeof(PracticeManualTeamSelectPatch),
            typeof(PracticePauseSelectTeamPatch),
            typeof(PracticePauseSelectPositionPatch),
            typeof(PracticeClockPatch),
            typeof(PracticePhaseLabelPatch),
            typeof(LocalBodyShadowHidePatch),
            typeof(LocalBodyShadowShowPatch),
            typeof(PracticeScoreboardHidePositionPatch),
            typeof(RinkScoreboardTabInitializePatch),
            typeof(RinkScoreboardTabShowPatch),
            typeof(RinkScoreboardTabHidePatch),
            typeof(RinkScoreboardTabHiddenPatch),
            typeof(PracticeScoreboardTabTogglePatch),
            typeof(PracticeScoreboardTabCancelPatch),
            typeof(RinkMotdPausePatch),
        };

        private static void PatchTypes(Harmony harmony, Type[] types)
        {
            if (types == null) return;
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i] == null) continue;
                try
                {
                    harmony.CreateClassProcessor(types[i]).Patch();
                    installedCount++;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] Patch failed for " + types[i].Name + ": " + ex.Message);
                }
            }
        }

        private static void PatchNestedTypes(Harmony harmony, Type outer, params string[] nestedNames)
        {
            if (outer == null || nestedNames == null) return;
            for (int i = 0; i < nestedNames.Length; i++)
            {
                Type nested = outer.GetNestedType(nestedNames[i], BindingFlags.NonPublic);
                if (nested == null)
                {
                    Debug.LogWarning("[PHLPractice] Nested patch type not found: " + outer.Name + "+" + nestedNames[i]);
                    continue;
                }
                try
                {
                    harmony.CreateClassProcessor(nested).Patch();
                    installedCount++;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] Nested patch failed for " + nestedNames[i] + ": " + ex.Message);
                }
            }
        }
    }
}
