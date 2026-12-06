using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Per-rink votes to toggle PHL training tools.
    /// Server admins: any tool change passes instantly.
    /// Empty rink (0 humans): any player may flip tools instantly.
    /// Occupied rink: only players standing on that rink may vote; threshold is
    /// majority of humans on that rink. Solo on rink = instant.
    /// </summary>
    internal static class RinkStripVote
    {
        internal const string VoteName = "rink-strip";
        private const string Channel = "multisheet-stripvote-v1";
        private const string ProgressChannel = "multisheet-stripvote-progress-v1";
        private const float VoteTimeoutSeconds = 30f;
        private const float VoteStartCooldownSeconds = 5f;
        private const int MaxKeyBytes = 64;

        private static NetworkManager registeredManager;
        private static CustomMessagingManager registeredMessaging;
        private static bool listeningVotes;
        private static EventListener voteEvents;
        private static float voteOpenedAt = -1f;
        private static float lastVoteStartedAt = -999f;
        private static bool suppressExpireAnnounce;
        private static bool defaultsApplied;
        private static float nextDefaultRetry;
        private static float nextReconcileAt;

        private static readonly List<RinkStripMode> serverModes = new List<RinkStripMode>();

        internal static RinkStripVoteProgress CurrentProgress = RinkStripVoteProgress.None;

        internal static void Initialize()
        {
            EnsureVoteListener();
            Tick();
        }

        internal static void Tick()
        {
            EnsureVoteListener();
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != registeredManager)
            {
                DetachNetwork();
                if (manager != null) AttachNetwork(manager);
            }
            if (manager != null) TryRegisterMessaging(manager);
            EnforceVoteTimeout();
            TryApplyServerDefaults();
            TryReconcileStripSpawns();
            RinkPracticeDrills.TickReconcile();
            PuckChasersMode.Tick();
        }

        internal static void Teardown()
        {
            try
            {
                NetworkManager nm = NetworkManager.Singleton;
                if (nm != null && nm.IsServer)
                {
                    VoteManager votes = PuckSingletons.Get<VoteManager>();
                    if (votes != null) CancelOpenVote(votes, announce: false);
                }
            }
            catch { }

            DetachNetwork();
            if (listeningVotes)
            {
                try { voteEvents?.Dispose(); } catch { }
                voteEvents = null;
                listeningVotes = false;
            }

            CurrentProgress = RinkStripVoteProgress.None;
            voteOpenedAt = -1f;
            lastVoteStartedAt = -999f;
            suppressExpireAnnounce = false;
            defaultsApplied = false;
            nextDefaultRetry = 0f;
            nextReconcileAt = 0f;
            serverModes.Clear();
            RinkPracticeDrills.StopAll();
            PuckChasersMode.StopAll();
            ComputerGoaliesMode.StopAll();
        }

        internal static RinkStripMode GetServerMode(int rinkIndex)
        {
            if (rinkIndex < 0 || rinkIndex >= serverModes.Count)
                return rinkIndex == 0 ? RinkStripMode.PhlTools : RinkStripMode.Empty;
            return serverModes[rinkIndex];
        }

        internal static void CopyModesTo(List<RinkStripMode> into)
        {
            if (into == null) return;
            into.Clear();
            for (int i = 0; i < serverModes.Count; i++)
                into.Add(serverModes[i]);
        }

        /// <summary>When the last real player leaves, clear practice modes on rinks 2–6.</summary>
        internal static void OnServerEmptied()
        {
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer)
                return;
            if (FakePlayerDetector.CountRealConnectedClients() > 0)
                return;

            MultiRinkConfig cfg = MultiRinkConfig.Current;
            if (cfg?.Rinks == null || !cfg.EnableMultiRink)
                return;

            int count = cfg.Rinks.Count;
            if (count <= 1)
                return;

            EnsureModeListSize(count);

            const int firstResetIndex = 1;
            const int lastResetIndex = 5;
            bool changed = false;
            for (int i = firstResetIndex; i <= lastResetIndex && i < count; i++)
            {
                if (serverModes[i] == RinkStripMode.Empty)
                    continue;
                ApplyStripMode(i, RinkStripMode.Empty, announce: false);
                changed = true;
            }

            if (!changed)
                return;

            try
            {
                VoteManager votes = PuckSingletons.Get<VoteManager>();
                if (votes != null)
                    CancelOpenVote(votes, announce: false);
            }
            catch { }

            CurrentProgress = RinkStripVoteProgress.None;
            RinkMotdUI.ApplyStripVoteProgress(RinkStripVoteProgress.None);
            RinkScoreboardTab.ApplyStripVoteProgress(RinkStripVoteProgress.None);

            FlamieLog.ServerSync("[PHLPractice] Server empty — reset rinks 2–6 to Empty.");
            RinkMotdService.BroadcastStatus();
        }

        /// <summary>Client: start or cast a strip vote for the given rink + mode.</summary>
        internal static void ClientRequestVote(int rinkIndex, RinkStripMode mode)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsConnectedClient) return;
                CustomMessagingManager messaging = manager.CustomMessagingManager;
                if (messaging == null) return;

                string key = RinkStripModeUtil.ToVoteKey(rinkIndex, mode);
                byte[] bytes = Encoding.UTF8.GetBytes(key);
                using (FastBufferWriter writer = new FastBufferWriter(4 + bytes.Length, Allocator.Temp))
                {
                    writer.WriteValueSafe((uint)bytes.Length);
                    writer.WriteBytesSafe(bytes);
                    messaging.SendNamedMessage(
                        Channel,
                        NetworkManager.ServerClientId,
                        writer,
                        NetworkDelivery.Reliable);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Strip vote request failed: " + ex.Message);
            }
        }

        internal static bool TryAllowStripVoteCast(string steamId, string voteData)
        {
            if (!RinkStripModeUtil.TryParseVoteKey(voteData, out int rinkIndex, out _))
                return true;

            MultiRinkConfig cfg = MultiRinkConfig.Current;
            if (RinkMotdService.CountHumanPlayersOnRink(cfg, rinkIndex) <= 0)
                return true;

            Player player = FindHumanPlayerBySteamId(steamId);
            if (player == null) return true;

            if (RinkMotdService.IsHumanPlayerOnRink(player, cfg, rinkIndex))
                return true;

            QueuePrivate(
                player.OwnerClientId,
                "Only players on Rink " + (rinkIndex + 1) + " can vote on this.");
            return false;
        }

        internal static void ServerHandleVoteRequest(Player player, int rinkIndex, RinkStripMode mode)
        {
            if (player == null) return;
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            if (FakePlayerDetector.IsAnyFakePlayer(player)) return;

            EnsureModeListSize(rinkIndex + 1);
            if (RinkStripModeUtil.IsStripModeLocked(rinkIndex))
            {
                if (mode != RinkStripMode.PhlTools)
                {
                    QueuePrivate(player.OwnerClientId, RinkStripModeUtil.StripModeLockedMessage(rinkIndex));
                    return;
                }
                QueuePrivate(player.OwnerClientId, RinkStripModeUtil.StripModeLockedMessage(rinkIndex));
                return;
            }

            if (GetServerMode(rinkIndex) == mode)
            {
                QueuePrivate(player.OwnerClientId,
                    "Rink " + (rinkIndex + 1) + " already uses " + RinkStripModeUtil.DisplayName(mode) + ".");
                return;
            }

            if (mode == RinkStripMode.PuckChasers
                && TryGetChasersOccupiedRink(rinkIndex, out int chasersRink))
            {
                QueuePrivate(player.OwnerClientId, RinkStripModeUtil.ChasersBlockedMessage(chasersRink));
                return;
            }

            VoteManager votes = PuckSingletons.Get<VoteManager>();
            if (votes == null)
            {
                QueuePrivate(player.OwnerClientId, "Voting is unavailable right now.");
                return;
            }

            string steamId = player.SteamId;
            if (string.IsNullOrEmpty(steamId))
            {
                QueuePrivate(player.OwnerClientId, "Missing Steam ID; cannot vote.");
                return;
            }

            string voteKey = RinkStripModeUtil.ToVoteKey(rinkIndex, mode);

            // Admins bypass votes and rink occupancy gates.
            if (RinkMotdService.IsAdminPlayer(player))
            {
                if (TryFindOpenStripVote(out _)) CancelOpenVote(votes, announce: false);
                ApplyStripMode(rinkIndex, mode, announce: true);
                RinkMotdService.BroadcastStatus();
                return;
            }

            MultiRinkConfig cfg = MultiRinkConfig.Current;
            int eligible = RinkMotdService.CountHumanPlayersOnRink(cfg, rinkIndex);

            // Nobody on target rink — any player may flip tools without a vote.
            if (eligible == 0)
            {
                ApplyStripMode(rinkIndex, mode, announce: true);
                RinkMotdService.BroadcastStatus();
                return;
            }

            if (!RinkMotdService.IsHumanPlayerOnRink(player, cfg, rinkIndex))
            {
                QueuePrivate(
                    player.OwnerClientId,
                    "Only players on Rink " + (rinkIndex + 1) +
                    " can change tools while someone is there.");
                return;
            }

            if (TryFindOpenStripVote(out VoteState existing))
            {
                string existingKey = existing.Data.ToString();
                if (string.Equals(existingKey, voteKey, StringComparison.OrdinalIgnoreCase))
                {
                    VoteCastResult cast = votes.Server_CastVote(existing.Id, player, true);
                    if (cast == VoteCastResult.AlreadyVoted)
                    {
                        QueuePrivate(
                            player.OwnerClientId,
                            "You already voted for " + RinkStripModeUtil.DisplayName(mode) +
                            " on Rink " + (rinkIndex + 1) + ". " + FormatSecondsLeft() +
                            " left (or pick another option to replace).");
                    }
                    if (TryFindOpenStripVote(out VoteState stillOpen))
                        PublishProgressFromState(stillOpen);
                    return;
                }

                if (!TryConsumeStartCooldown(player.OwnerClientId))
                    return;

                CancelOpenVote(votes, announce: false);
            }
            else if (!TryConsumeStartCooldown(player.OwnerClientId))
            {
                return;
            }

            StartNewVote(votes, player, rinkIndex, mode, voteKey);
        }

        private static void TryApplyServerDefaults()
        {
            if (defaultsApplied) return;
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            if (Time.unscaledTime < nextDefaultRetry) return;
            nextDefaultRetry = Time.unscaledTime + 1f;

            if (TrainingObjectManager.Instance == null) return;
            if (!MultiRinkConfig.Current.EnableMultiRink) return;

            // Multi-rink geometry must exist before tools spawn — early spawns get wiped
            // when VanillaRinkCloner finishes and leave serverModes stuck on "tools".
            if (!VanillaRinkCloner.LayoutReady) return;

            int count = MultiRinkConfig.Current.Rinks?.Count ?? 0;
            if (count <= 0) count = 6;

            EnsureModeListSize(count);
            RinkMotdService.EnsureLandingZoneSlidableDefaults();
            for (int i = 0; i < count; i++)
            {
                RinkStripMode mode = i == 0 ? RinkStripMode.PhlTools : RinkStripMode.Empty;
                serverModes[i] = mode;
                ApplyStripMode(i, mode, announce: false);
            }

            defaultsApplied = true;
            FlamieLog.ServerSync("[PHLPractice] Strip defaults applied (Rink 1 = PHL Tools, others Empty).");
            RinkMotdService.BroadcastStatus();
        }

        /// <summary>
        /// Re-spawn when strip mode says tools but live hive was lost (layout race / stale refs).
        /// </summary>
        private static void TryReconcileStripSpawns()
        {
            if (!defaultsApplied) return;
            if (Time.unscaledTime < nextReconcileAt) return;

            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            TrainingObjectManager mgr = TrainingObjectManager.Instance;
            if (mgr == null) return;

            nextReconcileAt = Time.unscaledTime + 2f;

            if (RinkStripModeUtil.IsStripModeLocked(0) && serverModes[0] != RinkStripMode.PhlTools)
                ApplyStripMode(0, RinkStripMode.PhlTools, announce: false);

            for (int i = 0; i < serverModes.Count; i++)
            {
                if (serverModes[i] != RinkStripMode.PhlTools)
                    continue;

                if (mgr.HasLiveToolsOnRink(i))
                    continue;

                FlamieLog.ServerSync("[PHLPractice] Rink " + (i + 1) +
                    " marked PHL Tools but hive empty — re-spawning strip layout.");
                mgr.SetRinkToolsEnabled(i, true);
            }
        }

        private static void ApplyStripMode(int rinkIndex, RinkStripMode mode, bool announce)
        {
            EnsureModeListSize(rinkIndex + 1);

            if (RinkStripModeUtil.IsStripModeLocked(rinkIndex))
                mode = RinkStripMode.PhlTools;

            if (mode == RinkStripMode.PuckChasers
                && TryGetChasersOccupiedRink(rinkIndex, out int chasersRink))
            {
                if (announce)
                {
                    BroadcastChat(
                        "Puck Chasers vote failed — " +
                        RinkStripModeUtil.ChasersBlockedMessage(chasersRink),
                        "#95a5a6");
                }
                return;
            }

            serverModes[rinkIndex] = mode;

            TrainingObjectManager manager = TrainingObjectManager.Instance;
            if (manager != null)
                manager.SetRinkToolsEnabled(rinkIndex, mode == RinkStripMode.PhlTools);

            RinkPracticeDrills.ApplyMode(rinkIndex, mode);
            PuckChasersMode.Apply(rinkIndex, mode);
            ComputerGoaliesMode.Apply(rinkIndex, mode);

            if (announce)
            {
                string label = mode == RinkStripMode.Empty
                    ? "cleared"
                    : RinkStripModeUtil.DisplayName(mode);
                BroadcastChat(
                    "Rink " + (rinkIndex + 1) + " practice mode " + label + ".",
                    "#e67e22");
            }
        }

        private static bool TryGetChasersOccupiedRink(int exceptRinkIndex, out int occupiedRinkIndex)
        {
            return RinkStripModeUtil.TryGetChasersOccupiedRink(serverModes, exceptRinkIndex, out occupiedRinkIndex);
        }

        private static void EnsureModeListSize(int count)
        {
            while (serverModes.Count < count)
                serverModes.Add(RinkStripMode.Empty);
        }

        private static bool TryConsumeStartCooldown(ulong clientId)
        {
            float elapsed = Time.realtimeSinceStartup - lastVoteStartedAt;
            if (elapsed < VoteStartCooldownSeconds)
            {
                int left = Mathf.CeilToInt(VoteStartCooldownSeconds - elapsed);
                if (left < 1) left = 1;
                QueuePrivate(clientId, "Wait " + left + "s before starting another tools vote.");
                return false;
            }
            return true;
        }

        private static void StartNewVote(
            VoteManager votes,
            Player player,
            int rinkIndex,
            RinkStripMode mode,
            string voteKey)
        {
            int eligible = RinkMotdService.CountHumanPlayersOnRink(MultiRinkConfig.Current, rinkIndex);
            if (eligible <= 1)
            {
                ApplyStripMode(rinkIndex, mode, announce: true);
                RinkMotdService.BroadcastStatus();
                return;
            }

            string title = "Rink " + (rinkIndex + 1) + ": " + RinkStripModeUtil.DisplayName(mode);
            PlayerTeam[] teams = { PlayerTeam.Blue, PlayerTeam.Red };
            VoteCastResult started = votes.Server_StartVote(
                player,
                new VoteProposal(
                    VoteName,
                    title,
                    "Rinks tab or /v · 30s",
                    "Switch this rink's tools?",
                    teams,
                    () => { },
                    voteKey));
            if (started == VoteCastResult.NotEligible)
            {
                QueuePrivate(player.OwnerClientId, "Join Blue or Red before starting a tools vote.");
                return;
            }

            voteOpenedAt = Time.realtimeSinceStartup;
            lastVoteStartedAt = voteOpenedAt;
            if (!TryFindOpenStripVote(out VoteState created))
                return;

            PublishProgressFromState(created);
            int yes = VoteRegistry.CountBallots(created.Id, VoteBallot.InFavour);
            int required = VoteRegistry.GetRequiredVotes(created.Id);
            BroadcastChat(
                FormatVoterLabel(player) + " voted for " + RinkStripModeUtil.DisplayName(mode) +
                " on Rink " + (rinkIndex + 1) + ". Open Rinks tab or type /v (" + yes + "/" + required + ").",
                "#e67e22");
        }

        private static string FormatVoterLabel(Player player)
        {
            string name = "Someone";
            try
            {
                string n = player.Username;
                if (!string.IsNullOrWhiteSpace(n)) name = n.Trim();
            }
            catch { }

            try
            {
                int number = player.Number;
                if (number > 0) return "#" + number + " " + name;
            }
            catch { }
            return name;
        }

        private static string FormatSecondsLeft()
        {
            if (voteOpenedAt < 0f) return "under 30s";
            float left = VoteTimeoutSeconds - (Time.realtimeSinceStartup - voteOpenedAt);
            if (left < 1f) left = 1f;
            return Mathf.CeilToInt(left) + "s";
        }

        private static void CancelOpenVote(VoteManager votes, bool announce)
        {
            if (votes == null) return;
            if (!TryFindOpenStripVote(out _))
            {
                voteOpenedAt = -1f;
                return;
            }

            suppressExpireAnnounce = !announce;
            try { votes.Server_CancelVotes(VoteName); }
            finally
            {
                suppressExpireAnnounce = false;
                voteOpenedAt = -1f;
            }
        }

        private static void EnforceVoteTimeout()
        {
            try
            {
                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;

                VoteManager votes = PuckSingletons.Get<VoteManager>();
                if (votes == null) return;

                if (!TryFindOpenStripVote(out _))
                {
                    voteOpenedAt = -1f;
                    return;
                }

                if (voteOpenedAt < 0f)
                {
                    CancelOpenVote(votes, announce: true);
                    return;
                }

                if (Time.realtimeSinceStartup - voteOpenedAt < VoteTimeoutSeconds)
                    return;

                CancelOpenVote(votes, announce: true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Strip vote timeout failed: " + ex.Message);
            }
        }

        private static int CountHumanVoters(PlayerManager pm)
        {
            int count = 0;
            try
            {
                foreach (Player p in PlayerRegistry.GetPlayers())
                {
                    if (p == null) continue;
                    if (FakePlayerDetector.IsAnyFakePlayer(p)) continue;
                    try
                    {
                        if (FakePlayerDetector.IsAnyFakeClientId(p.OwnerClientId)) continue;
                    }
                    catch { }
                    try { if (p.IsReplay) continue; } catch { }
                    count++;
                }
            }
            catch { }
            return count;
        }

        private static Player FindHumanPlayerBySteamId(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return null;
            try
            {
                PlayerManager pm = PuckSingletons.Get<PlayerManager>();
                if (pm == null) return null;
                foreach (Player player in PlayerRegistry.GetPlayers())
                {
                    if (player == null) continue;
                    if (FakePlayerDetector.IsAnyFakePlayer(player)) continue;
                    try
                    {
                        if (player.SteamId == steamId)
                            return player;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static void EnsureVoteListener()
        {
            if (listeningVotes) return;
            try
            {
                voteEvents = new EventListener();
                voteEvents.Subscribe<VoteStarted>(OnVoteStarted);
                voteEvents.Subscribe<VoteBallotAdded>(OnVoteBallotAdded);
                voteEvents.Subscribe<VoteEnded>(OnVoteEnded);
                listeningVotes = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Could not listen for strip votes: " + ex.Message);
            }
        }

        private static bool TryFindOpenStripVote(out VoteState state)
        {
            state = default;
            IReadOnlyList<VoteState> open = VoteRegistry.Votes;
            if (open == null) return false;
            for (int i = 0; i < open.Count; i++)
            {
                VoteState candidate = open[i];
                if (candidate.Name.ToString() != VoteName) continue;
                if (candidate.Outcome != VoteOutcome.None) continue;
                state = candidate;
                return true;
            }
            return false;
        }

        private static void OnVoteStarted(VoteStarted message)
        {
            try
            {
                if (message.Vote.Name.ToString() != VoteName) return;
                PublishProgressFromState(message.Vote);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Strip vote add sync failed: " + ex.Message);
            }
        }

        private static void OnVoteBallotAdded(VoteBallotAdded message)
        {
            try
            {
                if (message.Vote.Name.ToString() != VoteName) return;
                PublishProgressFromState(message.Vote);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Strip vote progress sync failed: " + ex.Message);
            }
        }

        private static void PublishProgressFromState(VoteState vote)
        {
            if (!RinkStripModeUtil.TryParseVoteKey(vote.Data.ToString(), out int rinkIndex, out RinkStripMode mode))
                return;

            RinkStripVoteProgress progress = new RinkStripVoteProgress
            {
                Active = true,
                RinkIndex = rinkIndex,
                Mode = mode,
                InFavour = VoteRegistry.CountBallots(vote.Id, VoteBallot.InFavour),
                Required = VoteRegistry.GetRequiredVotes(vote.Id)
            };
            ApplyAndBroadcastProgress(progress);
        }

        private static void ClearProgress()
        {
            ApplyAndBroadcastProgress(RinkStripVoteProgress.None);
        }

        private static void ApplyAndBroadcastProgress(RinkStripVoteProgress progress)
        {
            CurrentProgress = progress;
            RinkMotdUI.ApplyStripVoteProgress(progress);
            RinkScoreboardTab.ApplyStripVoteProgress(progress);

            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager?.CustomMessagingManager;
            if (manager == null || !manager.IsServer || messaging == null) return;
            if (manager.ConnectedClientsIds == null) return;

            string key = progress.Active
                ? RinkStripModeUtil.ToVoteKey(progress.RinkIndex, progress.Mode)
                : "";
            byte[] keyBytes = Encoding.UTF8.GetBytes(key ?? "");
            if (keyBytes.Length > MaxKeyBytes) return;

            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (FakePlayerDetector.IsAnyFakeClientId(clientId)) continue;
                if (clientId == manager.LocalClientId) continue;
                try
                {
                    using (FastBufferWriter writer = new FastBufferWriter(
                        1 + 4 + 4 + 4 + 4 + keyBytes.Length, Allocator.Temp))
                    {
                        writer.WriteValueSafe(progress.Active ? (byte)1 : (byte)0);
                        writer.WriteValueSafe(progress.RinkIndex);
                        writer.WriteValueSafe(progress.InFavour);
                        writer.WriteValueSafe(progress.Required);
                        writer.WriteValueSafe((uint)keyBytes.Length);
                        if (keyBytes.Length > 0) writer.WriteBytesSafe(keyBytes);
                        messaging.SendNamedMessage(
                            ProgressChannel,
                            clientId,
                            writer,
                            NetworkDelivery.Reliable);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] Strip progress sync failed for " + clientId + ": " + ex.Message);
                }
            }
        }

        private static void OnVoteEnded(VoteEnded message)
        {
            try
            {
                VoteState vote = message.Vote;
                if (vote.Name.ToString() != VoteName) return;

                voteOpenedAt = -1f;
                ClearProgress();

                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;

                if (vote.Outcome != VoteOutcome.Passed)
                {
                    if (!suppressExpireAnnounce)
                        BroadcastChat("Tools strip vote ended (timed out or failed).", "#95a5a6");
                    return;
                }

                if (!RinkStripModeUtil.TryParseVoteKey(vote.Data.ToString(), out int rinkIndex, out RinkStripMode mode))
                    return;

                ApplyStripMode(rinkIndex, mode, announce: true);
                RinkMotdService.BroadcastStatus();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Strip vote apply failed: " + ex.Message);
            }
        }

        private static void QueuePrivate(ulong clientId, string message)
        {
            string payload = $"<size=70%><color=#FFFFFF>{message}</color></size>";
            ulong id = clientId;
            ChatOutbound.Enqueue(() =>
            {
                try
                {
                    ChatManager chat = PuckSingletons.Get<ChatManager>()
                        ?? UnityEngine.Object.FindFirstObjectByType<ChatManager>();
                    chat?.Server_SendChatMessage(payload, null, new[] { id });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] Strip vote private chat failed: " + ex.Message);
                }
            });
        }

        private static void BroadcastChat(string message, string color)
        {
            ChatOutbound.Enqueue(() =>
            {
                try
                {
                    ChatManager chat = PuckSingletons.Get<ChatManager>()
                        ?? UnityEngine.Object.FindFirstObjectByType<ChatManager>();
                    chat?.Server_BroadcastChatMessage(message, color);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[PHLPractice] Strip vote chat failed: " + ex.Message);
                }
            });
        }

        private static void AttachNetwork(NetworkManager manager)
        {
            registeredManager = manager;
            TryRegisterMessaging(manager);
        }

        private static void TryRegisterMessaging(NetworkManager manager)
        {
            CustomMessagingManager messaging = manager?.CustomMessagingManager;
            if (messaging == null || ReferenceEquals(messaging, registeredMessaging)) return;
            try { messaging.UnregisterNamedMessageHandler(Channel); } catch { }
            try { messaging.UnregisterNamedMessageHandler(ProgressChannel); } catch { }
            messaging.RegisterNamedMessageHandler(Channel, OnClientMessage);
            messaging.RegisterNamedMessageHandler(ProgressChannel, OnProgressSyncReceived);
            registeredMessaging = messaging;
        }

        private static void DetachNetwork()
        {
            CustomMessagingManager messaging = registeredMessaging;
            registeredMessaging = null;
            registeredManager = null;
            try
            {
                messaging?.UnregisterNamedMessageHandler(Channel);
                messaging?.UnregisterNamedMessageHandler(ProgressChannel);
            }
            catch { }
        }

        private static void OnClientMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;
                if (FakePlayerDetector.IsAnyFakeClientId(senderClientId)) return;

                reader.ReadValueSafe(out uint length);
                if (length == 0 || length > MaxKeyBytes) return;
                byte[] bytes = new byte[(int)length];
                reader.ReadBytesSafe(ref bytes, (int)length);
                string key = Encoding.UTF8.GetString(bytes);
                if (!RinkStripModeUtil.TryParseVoteKey(key, out int rinkIndex, out RinkStripMode mode))
                    return;

                PlayerManager pm = PuckSingletons.Get<PlayerManager>();
                Player player = pm != null ? PlayerRegistry.GetPlayerByClientId(senderClientId) : null;
                if (player == null) return;
                ServerHandleVoteRequest(player, rinkIndex, mode);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Bad strip vote message: " + ex.Message);
            }
        }

        private static void OnProgressSyncReceived(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsClient) return;
                if (senderClientId != NetworkManager.ServerClientId) return;

                reader.ReadValueSafe(out byte active);
                reader.ReadValueSafe(out int rinkIndex);
                reader.ReadValueSafe(out int inFavour);
                reader.ReadValueSafe(out int required);
                reader.ReadValueSafe(out uint length);
                if (length > MaxKeyBytes) return;

                RinkStripVoteProgress progress = RinkStripVoteProgress.None;
                if (active != 0)
                {
                    RinkStripMode mode = RinkStripMode.Empty;
                    if (length > 0)
                    {
                        byte[] bytes = new byte[(int)length];
                        reader.ReadBytesSafe(ref bytes, (int)length);
                        RinkStripModeUtil.TryParseVoteKey(Encoding.UTF8.GetString(bytes), out rinkIndex, out mode);
                    }
                    progress = new RinkStripVoteProgress
                    {
                        Active = true,
                        RinkIndex = rinkIndex,
                        Mode = mode,
                        InFavour = inFavour,
                        Required = required
                    };
                }

                CurrentProgress = progress;
                RinkMotdUI.ApplyStripVoteProgress(progress);
                RinkScoreboardTab.ApplyStripVoteProgress(progress);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PHLPractice] Bad strip progress sync: " + ex.Message);
            }
        }
    }
}
