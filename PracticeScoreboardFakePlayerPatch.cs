using HarmonyLib;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Practice servers do not use the vanilla position column. The scoreboard
    /// renders from PlayerRegistry.GetPlayers, which MaxPractice already filters.
    /// </summary>
    [HarmonyPatch(typeof(UIScoreboard), "GetPositionText")]
    internal static class PracticeScoreboardHidePositionPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref string __result)
        {
            if (PracticeFlowClient.IsOnPracticeServer)
                __result = string.Empty;
        }
    }
}
