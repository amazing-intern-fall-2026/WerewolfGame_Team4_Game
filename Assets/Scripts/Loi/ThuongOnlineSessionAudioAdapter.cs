using Unity.Netcode;

namespace Thuong.Online
{
    /// <summary>
    /// Cầu nối âm thanh SFX cho ThuongOnlineSession (đặt hoàn toàn trong Assets/Scripts/Loi/):
    /// - Vote / Revote: chỉ phát 1 lần khi lựa chọn phiếu của máy cục bộ được xác nhận thay đổi.
    /// - Win / Loss: chỉ phát 1 lần cho mỗi trận đấu (matchEpoch) dựa trên kết quả tác giả Server trong matchResult.
    /// - Không dùng Update() để poll; 100% hướng sự kiện qua Network Message và Phase/MatchState callbacks.
    /// </summary>
    public sealed partial class ThuongOnlineSession
    {
        private const int AudioNoVoteRecorded = int.MinValue;

        private bool audioHandlersWrapped;
        private GameRoleManager audioObservedGame;
        private WinConditionManager audioObservedWinManager;

        private bool audioTrackedHasVoted;
        private int audioTrackedVoteChoice = AudioNoVoteRecorded;
        private uint audioTrackedVoteEpoch;
        private int audioTrackedVoteDay = -1;

        private bool hasPlayedOnlineOutcomeSfx;
        private uint playedOnlineOutcomeEpoch;

        private void RegisterAudioHooks()
        {
            if (game != null && audioObservedGame != game)
            {
                if (audioObservedGame != null)
                {
                    audioObservedGame.PhaseChanged -= HandleLocalHostPhaseChangedForAudio;
                }
                audioObservedGame = game;
                audioObservedGame.PhaseChanged -= HandleLocalHostPhaseChangedForAudio;
                audioObservedGame.PhaseChanged += HandleLocalHostPhaseChangedForAudio;
            }

            WinConditionManager winMgr = scopedWinManager != null ? scopedWinManager : WinConditionManager.Instance;
            if (winMgr != null && audioObservedWinManager != winMgr)
            {
                if (audioObservedWinManager != null)
                {
                    audioObservedWinManager.MatchStateChanged -= HandleLocalHostMatchStateChangedForVoteAudio;
                }
                audioObservedWinManager = winMgr;
                audioObservedWinManager.MatchStateChanged -= HandleLocalHostMatchStateChangedForVoteAudio;
                audioObservedWinManager.MatchStateChanged += HandleLocalHostMatchStateChangedForVoteAudio;
            }

            CustomMessagingManager messaging = network != null ? network.CustomMessagingManager : null;
            if (messaging != null && !audioHandlersWrapped)
            {
                messaging.UnregisterNamedMessageHandler(ThuongOnlineMessages.Snapshot);
                messaging.RegisterNamedMessageHandler(ThuongOnlineMessages.Snapshot, HandleSnapshotWithAudio);
                messaging.UnregisterNamedMessageHandler(ThuongOnlineMessages.PrivateState);
                messaging.RegisterNamedMessageHandler(ThuongOnlineMessages.PrivateState, HandlePrivateStateWithAudio);
                audioHandlersWrapped = true;
            }
        }

        private void UnregisterAudioHooks()
        {
            if (audioObservedGame != null)
            {
                audioObservedGame.PhaseChanged -= HandleLocalHostPhaseChangedForAudio;
                audioObservedGame = null;
            }

            if (audioObservedWinManager != null)
            {
                audioObservedWinManager.MatchStateChanged -= HandleLocalHostMatchStateChangedForVoteAudio;
                audioObservedWinManager = null;
            }

            audioHandlersWrapped = false;
            ResetLocalVoteAudioTracking();
            ResetOnlineOutcomeAudioTracking();
        }

        private void ResetLocalVoteAudioTracking()
        {
            audioTrackedHasVoted = false;
            audioTrackedVoteChoice = AudioNoVoteRecorded;
        }

        private void ResetOnlineOutcomeAudioTracking()
        {
            hasPlayedOnlineOutcomeSfx = false;
            playedOnlineOutcomeEpoch = 0;
        }

        private void HandleOnlinePhaseAudioChanged(GamePhase previous, GamePhase current)
        {
            if (previous == GamePhase.Voting || current == GamePhase.Voting)
            {
                ResetLocalVoteAudioTracking();
            }

            if (current == GamePhase.Setup || current == GamePhase.RoleReveal)
            {
                ResetOnlineOutcomeAudioTracking();
            }

            if (current == GamePhase.GameOver)
            {
                EvaluateOnlineEndgameAudioIfReady();
            }
        }

        private void HandleLocalHostPhaseChangedForAudio(GamePhase previous, GamePhase current)
        {
            if (network == null || !network.IsServer || !network.IsHost)
            {
                return;
            }

            HandleOnlinePhaseAudioChanged(previous, current);
        }

        private void HandleLocalHostMatchStateChangedForVoteAudio()
        {
            if (network == null || !network.IsServer || !network.IsHost || !matchStarted)
            {
                return;
            }

            if (game == null || game.currentState != GameState.Voting || game.currentPhase != GamePhase.Voting)
            {
                return;
            }

            if (localPlayerId < 0)
            {
                return;
            }

            PlayerData localPlayer = players?.GetplayerByID(localPlayerId);
            if (localPlayer == null)
            {
                return;
            }

            bool hasVotedNow = localPlayer.hasVoted;
            int choiceNow = AudioNoVoteRecorded;
            if (hasVotedNow && VoteManager.Instance != null)
            {
                choiceNow = VoteManager.Instance.VotedNoElimination(localPlayerId)
                    ? -1
                    : VoteManager.Instance.GetVotedTarget(localPlayerId);
            }

            EvaluateLocalVoteAudioChange(hasVotedNow, choiceNow, allowPlay: true);
        }

        private void HandleSnapshotWithAudio(ulong sender, FastBufferReader reader)
        {
            uint prevEpoch = matchEpoch;
            ReceiveSnapshot(sender, reader);

            if (matchEpoch != prevEpoch || matchResult == null)
            {
                hasPlayedOnlineOutcomeSfx = false;
            }

            EvaluateOnlineEndgameAudioIfReady();
        }

        private void HandlePrivateStateWithAudio(ulong sender, FastBufferReader reader)
        {
            bool wasReceivedBefore = privateStateReceived && privateMatchEpoch == matchEpoch;
            ReceivePrivateState(sender, reader);

            bool isReceivedNow = privateStateReceived && privateMatchEpoch == matchEpoch;
            if (!isReceivedNow)
            {
                return;
            }

            bool hasVotedNow = (privateFlags & 2) != 0;
            int choiceNow = hasVotedNow ? localVotedTarget : AudioNoVoteRecorded;
            bool inVoting = visibleState == GameState.Voting && visiblePhase == GamePhase.Voting;
            bool allowPlay = wasReceivedBefore && inVoting;

            EvaluateLocalVoteAudioChange(hasVotedNow, choiceNow, allowPlay);
        }

        private void EvaluateLocalVoteAudioChange(bool hasVotedNow, int currentChoiceNow, bool allowPlay)
        {
            int effectiveDay = network != null && network.IsServer && game != null ? game.currentDay : visibleDay;
            if (audioTrackedVoteEpoch != matchEpoch || audioTrackedVoteDay != effectiveDay)
            {
                audioTrackedVoteEpoch = matchEpoch;
                audioTrackedVoteDay = effectiveDay;
                ResetLocalVoteAudioTracking();
            }

            if (!hasVotedNow)
            {
                ResetLocalVoteAudioTracking();
                return;
            }

            bool changed = !audioTrackedHasVoted || audioTrackedVoteChoice != currentChoiceNow;
            audioTrackedHasVoted = true;
            audioTrackedVoteChoice = currentChoiceNow;

            if (allowPlay && changed)
            {
                WerewolfBgmManager.EnsureInstance().PlayVoteConfirmedSfx();
            }
        }

        private void EvaluateOnlineEndgameAudioIfReady()
        {
            if (matchResult == null)
            {
                return;
            }

            bool isGameOverState = visibleState == GameState.GameOver ||
                (network != null && network.IsServer && game != null && game.currentState == GameState.GameOver);
            if (!isGameOverState)
            {
                return;
            }

            if (hasPlayedOnlineOutcomeSfx && playedOnlineOutcomeEpoch == matchEpoch)
            {
                return;
            }

            hasPlayedOnlineOutcomeSfx = true;
            playedOnlineOutcomeEpoch = matchEpoch;

            if (matchResult.Winner == ThuongWinner.Draw)
            {
                return;
            }

            for (int i = 0; i < matchResult.Players.Count; i++)
            {
                ThuongFinalPlayer player = matchResult.Players[i];
                if (player.Id == localPlayerId)
                {
                    if (player.Won)
                    {
                        WerewolfBgmManager.EnsureInstance().PlayWinSfx();
                    }
                    else
                    {
                        WerewolfBgmManager.EnsureInstance().PlayLossSfx();
                    }
                    return;
                }
            }
        }

        public void ResetLocalVoteAudioForTesting()
        {
            ResetLocalVoteAudioTracking();
        }

        public void EvaluateLocalVoteAudioForTesting(bool hasVotedNow, int currentChoiceNow, bool allowPlay)
        {
            EvaluateLocalVoteAudioChange(hasVotedNow, currentChoiceNow, allowPlay);
        }

        public void SetupOnlineEndgameAudioForTesting(
            bool isDraw,
            int simulatedLocalPlayerId,
            bool localWon,
            uint simulatedEpoch,
            bool resetPlayedFlag = true)
        {
            if (resetPlayedFlag)
            {
                hasPlayedOnlineOutcomeSfx = false;
            }
            matchEpoch = simulatedEpoch;
            localPlayerId = simulatedLocalPlayerId;
            visibleState = GameState.GameOver;
            matchResult = new ThuongMatchResult(
                isDraw ? ThuongWinner.Draw : ThuongWinner.Villagers,
                isDraw ? ThuongWinReason.NobodyAlive : ThuongWinReason.NoThreats,
                2,
                GamePhase.GameOver,
                new[]
                {
                    new ThuongFinalPlayer(
                        simulatedLocalPlayerId,
                        "LocalTester",
                        0,
                        localWon ? RoleType.Seer : RoleType.DogSpirit,
                        localWon ? FactionType.Villager : FactionType.Monster,
                        localWon,
                        false,
                        localWon)
                });
        }

        public void EvaluateOnlineEndgameAudioForTesting()
        {
            EvaluateOnlineEndgameAudioIfReady();
        }
    }
}
