using System.Reflection;
using HarmonyLib;
using Unity.Netcode;

namespace PHLPracticeModPack
{
    /// <summary>Block /v on rink-strip votes from players not standing on the target rink.</summary>
    [HarmonyPatch(typeof(VoteManager), nameof(VoteManager.Server_CastVote))]
    internal static class RinkStripVoteCastVotePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(int voteId, Player voter, bool inFavour)
        {
            if (!inFavour || voter == null)
                return true;
            if (!VoteRegistry.TryGetVote(voteId, out VoteState state))
                return true;
            if (state.Name.ToString() != RinkStripVote.VoteName)
                return true;
            return RinkStripVote.TryAllowStripVoteCast(voter.SteamId, state.Data.ToString());
        }
    }

    /// <summary>
    /// Server_StartVote registers every player on the proposal teams. Keep only
    /// the humans standing on the rink named in the vote data, so the majority
    /// is that rink and not the whole server.
    /// </summary>
    [HarmonyPatch(typeof(VoteManager), "Server_AddVoters")]
    internal static class RinkStripVoteRestrictVotersPatch
    {
        private static readonly FieldInfo VotersField =
            typeof(VoteManager).GetField("voteVoters", BindingFlags.Instance | BindingFlags.NonPublic);

        [HarmonyPostfix]
        private static void Postfix(VoteManager __instance, Vote vote)
        {
            if (vote == null || vote.Name != RinkStripVote.VoteName)
                return;
            if (!RinkStripModeUtil.TryParseVoteKey(vote.Data, out int rinkIndex, out _))
                return;
            if (!(VotersField?.GetValue(__instance) is NetworkList<VoteVoter> voters))
                return;

            MultiRinkConfig cfg = MultiRinkConfig.Current;
            for (int i = voters.Count - 1; i >= 0; i--)
            {
                VoteVoter voter = voters[i];
                if (voter.VoteId != vote.Id)
                    continue;
                Player player = PlayerRegistry.GetPlayerBySteamId(voter.SteamId.ToString());
                if (player != null && RinkMotdService.IsHumanPlayerOnRink(player, cfg, rinkIndex))
                    continue;
                voters.RemoveAt(i);
            }
        }
    }
}
