using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Thuong.Online
{
    public sealed partial class ThuongOnlineSession
    {
        [SerializeField] private ThuongOnlineWinSettings winSettings = new();
        private WinConditionManager scopedWinManager;
        private ThuongMatchResult matchResult;
        private int matchMaxDay = 7;
        private NetworkGameOverManager suspendedGameOverManager;
        private bool restoreGameOverManager;
        private bool onlineOutcomeDirty = true;
        public int RoleInformationVersion => HashCode.Combine(roomRules.mode, winSettings.specialWinVillageLimit,
            winSettings.eliminationWin, winSettings.minimumPlayersForParity, matchMaxDay, lobby.Count);

        public string LocalWinObjective
        {
            get
            {
                if (privateRole == RoleType.Madman) return "Bị vote loại trong ngày 1 để thắng riêng. Bị giết bằng cách khác không đạt điều kiện này.";
                if (privateRole == RoleType.FoxSpirit) return "Thắng riêng khi bạn còn sống, đã mê hoặc ít nhất 2 người và toàn bộ người đã mê hoặc đều còn sống.";
                if (privateRole == RoleType.Killer) return $"Thắng riêng khi còn sống, hết Ma Sói / Bạch Khuyển thức tỉnh đối địch và còn tối đa {winSettings.specialWinVillageLimit} dân.";
                if (privateRole == RoleType.WhiteHound || privateRole == RoleType.WhiteWolf)
                    return $"Trước thức tỉnh: thắng cùng Dân Làng. Sau thức tỉnh: thắng riêng khi hết Ma Sói / Sát nhân đối địch và còn tối đa {winSettings.specialWinVillageLimit} dân.";
                string team = privateFaction == FactionType.Monster
                    ? "Thắng khi hết ngày quy định mà phe vẫn còn sống và nhiệm vụ chưa đủ 100%." +
                      (winSettings.eliminationWin ? " Hoặc loại hết những người ngoài phe." : "") +
                      (winSettings.eliminationWin && lobby.Count >= Mathf.Max(ThuongOnlineWinSettings.MinimumPlayersForParity, winSettings.minimumPlayersForParity)
                          ? " Hoặc đạt thế cân bằng quân số khi không còn phe tấn công đối địch." : "")
                    : privateFaction == FactionType.Villager
                        ? "Thắng khi tổng nhiệm vụ đạt 100%." + (winSettings.eliminationWin ? " Hoặc loại hết Ma Sói, Sát nhân và Bạch Khuyển thức tỉnh." : "")
                        : "Thực hiện điều kiện thắng riêng của vai trò.";
                return team + $" Ván giới hạn {matchMaxDay} ngày. Đồng đội đã bị loại vẫn thắng cùng phe.\n" +
                    "Nếu là một trong hai người yêu nhau cuối cùng còn sống, cặp đôi thắng riêng.";
            }
        }

        public RoleInfoData LocalRoleInformation()
        {
            var info = RoleInfoDatabase.GetRoleInfo(privateRole);
            if (!HasLocalRole) return info;
            if ((privateRole == RoleType.WhiteHound || privateRole == RoleType.WhiteWolf) && (privateFlags & 128) != 0)
            {
                info.DisplayName = "Bạch Khuyển thức tỉnh";
                info.FactionName = "Phe riêng · Bạch Khuyển thức tỉnh";
                info.Faction = FactionType.Neutral;
                info.SkillName = "Tấn công ban đêm";
                info.SkillDescription = "Đã thức tỉnh: chọn một người còn sống để tấn công trong đêm. Ma Sói là phe đối địch.";
            }
            if (privateRole == RoleType.Killer)
                info.Restrictions = "Chỉ tấn công vào các đêm chẵn. " + LocalWinObjective;
            else if (privateRole == RoleType.FoxSpirit || privateRole is RoleType.WhiteHound or RoleType.WhiteWolf or RoleType.Madman)
                info.Restrictions = LocalWinObjective;
            if (privateRole == RoleType.Hunter)
            {
                info.SkillName = "Phát bắn trả thù";
                info.SkillDescription = $"Khi bị loại, có {GameRoleManager.HunterRevengeSeconds:0} giây để chọn người còn sống và bắn trả thù. Trận chờ lượt bắn này trước khi chuyển tiếp.";
                info.Restrictions = "Một phát mỗi ván. Hết giờ mà không chọn sẽ mất lượt. Phát bắn có hiệu lực ngay sau khi host xác nhận.";
            }
            if (roomRules.mode == ThuongMatchMode.RealtimeProximity && privateRole != RoleType.Villager)
            {
                info.SkillDescription = "Trong ban đêm, đứng gần mục tiêu, bảo đảm không có tường chắn rồi nhấn E để dùng kỹ năng. Có hiệu lực ngay sau khi host xác nhận.";
                if (privateRole == RoleType.VillageGuardian)
                {
                    info.SkillDescription += " Có thể bảo vệ bản thân; giữ E để chọn khi có nhiều tương tác.";
                    info.Restrictions = "Một lần mỗi đêm. Không bảo vệ cùng một người, kể cả bản thân, trong hai đêm liên tiếp.";
                }
            }
            return info;
        }

        private void WriteWinSettings(FastBufferWriter writer)
        {
            matchMaxDay = scopedWinManager != null ? scopedWinManager.MaxDay : matchMaxDay;
            writer.WriteValueSafe(winSettings.eliminationWin);
            writer.WriteValueSafe(winSettings.minimumPlayersForParity);
            writer.WriteValueSafe(winSettings.specialWinVillageLimit);
            writer.WriteValueSafe(matchMaxDay);
        }

        private void ReadWinSettings(FastBufferReader reader)
        {
            reader.ReadValueSafe(out winSettings.eliminationWin);
            reader.ReadValueSafe(out winSettings.minimumPlayersForParity);
            reader.ReadValueSafe(out winSettings.specialWinVillageLimit);
            reader.ReadValueSafe(out matchMaxDay);
        }

        private void PrepareOnlineWinRules()
        {
            // NetworkManager moves this runtime root to DontDestroyOnLoad.
            // Scope by the gameplay manager's scene, not the runtime root's scene.
            if (game == null || game.gameObject.scene.name != ThuongOnlineBootstrap.SceneName) return;
            game.EnableHunterRevengeWindow = true;
            winSettings ??= new ThuongOnlineWinSettings();
            winSettings.minimumPlayersForParity = Mathf.Max(ThuongOnlineWinSettings.MinimumPlayersForParity, winSettings.minimumPlayersForParity);
            winSettings.specialWinVillageLimit = Mathf.Max(0, winSettings.specialWinVillageLimit);
            scopedWinManager = SceneComponent<WinConditionManager>();
            if (scopedWinManager != null)
            {
                scopedWinManager.InstallMatchEvaluator(game, EvaluateOnlineWin);
                scopedWinManager.MatchStateChanged -= MarkOnlineOutcomeDirty;
                scopedWinManager.MatchStateChanged += MarkOnlineOutcomeDirty;
                onlineOutcomeDirty = true;
            }
            // main's legacy manager auto-installs globally and evaluates its own
            // rules. Suspend it before Start while this scene owns the match.
            suspendedGameOverManager = NetworkGameOverManager.Instance;
            restoreGameOverManager = suspendedGameOverManager.enabled;
            suspendedGameOverManager.enabled = false;
            suspendedGameOverManager.ResetUIState();
        }

        private void RestoreOtherGameOverManager()
        {
            if (suspendedGameOverManager != null && restoreGameOverManager)
                suspendedGameOverManager.enabled = true;
            suspendedGameOverManager = null;
            restoreGameOverManager = false;
        }

        private void LateUpdate()
        {
            if (!onlineOutcomeDirty || matchResult != null || !matchStarted) return;
            // Submitted night attacks are still pending. A charm must not win
            // before an attack that kills its owner has been resolved.
            if (game != null && game.currentState == GameState.Night) return;
            // Standalone abilities, faction changes, tasks and death chains have
            // completed their synchronous work by this point. Phase resolutions
            // also call this evaluator explicitly before advancing the day.
            EvaluateOnlineWin(false);
        }

        private void MarkOnlineOutcomeDirty() { onlineOutcomeDirty = true; nextPrivateTime = 0; }

        private void RemoveOnlineWinRules()
        {
            if (game != null) game.EnableHunterRevengeWindow = false;
            if (scopedWinManager == null) return;
            scopedWinManager.MatchStateChanged -= MarkOnlineOutcomeDirty;
            scopedWinManager.RemoveMatchEvaluator(game, EvaluateOnlineWin);
        }

        private void EvaluateOnlineWin(bool dayFinished)
        {
            if (WinConditionTestConfig.IsWinConditionDisabled)
            {
                onlineOutcomeDirty = false;
                return;
            }
            if (network == null || !network.IsServer || !matchStarted || matchResult != null ||
                game == null || game.currentState == GameState.GameOver || players == null ||
                scopedWinManager == null || !scopedWinManager.HasMatchEvaluator(game)) return;
            if (game.MustWaitForHunterRevenge) return;
            onlineOutcomeDirty = false;
            var state = new List<ThuongWinPlayer>();
            foreach (var player in players.players)
            {
                if (player == null) continue;
                var member = serverPlayers.Values.FirstOrDefault(item => item.PlayerId == player.playerID);
                bool foxQualified = roles != null && roles.playerRoles.TryGetValue(player.playerID, out BaseRole role) &&
                    role is FoxSpiritRole fox && fox.HasWon;
                state.Add(new ThuongWinPlayer(player.playerID, player.DisplayName, member?.CharacterIndex ?? 0,
                    player.roleType, player.faction, player.isAlive, player.wasVotedOut,
                    player.loverID, player.isWhiteHoundAwakened, foxQualified,
                    player.hasDeathRecord, player.lastDeathCause, player.lastDeathSourceID,
                    player.faction == FactionType.Neutral && player.roleDefinition?.neutralWinRule != null &&
                        player.roleDefinition.neutralWinRule.IsSatisfied(player, players.players)
                            ? player.roleDefinition.neutralWinRule.BuildWinMessage(player) : null));
            }
            matchResult = ThuongMatchOutcome.Evaluate(state, winSettings, game.currentDay, game.currentPhase,
                tasks != null ? tasks.progress : 0, scopedWinManager.MaxDay, dayFinished);
            if (matchResult == null) return;

            ResetMinigames();
            foreach (var member in serverPlayers.Values) member.Input = Vector2.zero;
            game.FinishEvaluatedMatch(matchResult.WinnerId);
            status = "Ván chơi đã kết thúc. Xem kết quả thắng / thua của bạn.";
            localActionFeedback = string.Empty;
            privateFeedback.Clear();
            SendAllPrivateStates();
            BroadcastSnapshot();
            PublishJournalAfterMatch();
        }

        private void BalanceOnlineOpeningRoles()
        {
            if (!winSettings.eliminationWin) return;
            // Preserve the attacking Dog Spirit; avoid a 2-wolf / 2-villager
            // opening in a four-player room when parity wins are enabled.
            int cap = Mathf.Max(1, (players.players.Count - 1) / 2);
            var wolves = players.players.Where(player => player.faction == FactionType.Monster && !player.isWhiteHoundAwakened)
                .OrderBy(player => player.roleType == RoleType.DogSpirit).ThenBy(player => player.playerID).ToArray();
            for (int i = 0; i < wolves.Length - cap; i++)
            {
                PlayerData player = wolves[i];
                BaseRole replacement = RoleCatalog.Create(RoleType.Villager, player);
                player.roleType = RoleType.Villager;
                player.faction = FactionType.Villager;
                player.roleDefinition = roles.roleDefinitions != null ? roles.roleDefinitions.Find(RoleType.Villager) : null;
                roles.playerRoles[player.playerID] = replacement;
                replacement.OnGameStart();
                player.NotifyChanged();
            }
        }

        private void WriteMatchResult(FastBufferWriter writer)
        {
            bool finished = matchResult != null && game != null && game.currentState == GameState.GameOver;
            writer.WriteValueSafe(finished);
            if (!finished) return;
            writer.WriteValueSafe((byte)matchResult.Winner);
            writer.WriteValueSafe((byte)matchResult.Reason);
            writer.WriteValueSafe(matchResult.Day);
            writer.WriteValueSafe((byte)matchResult.Phase);
            writer.WriteValueSafe(Fixed64(matchResult.NeutralWinnerLabel));
            writer.WriteValueSafe((ushort)matchResult.Players.Count);
            foreach (var player in matchResult.Players)
            {
                writer.WriteValueSafe(player.Id);
                writer.WriteValueSafe(Fixed64(player.Name));
                writer.WriteValueSafe(player.CharacterIndex);
                writer.WriteValueSafe((byte)player.Role);
                writer.WriteValueSafe((byte)player.Faction);
                writer.WriteValueSafe(player.Alive);
                writer.WriteValueSafe(player.Awakened);
                writer.WriteValueSafe(player.Won);
                writer.WriteValueSafe(player.HasDeathRecord);
                writer.WriteValueSafe((byte)player.DeathCause);
                writer.WriteValueSafe(player.DeathSourceID);
            }
        }

        private void ReadMatchResult(FastBufferReader reader)
        {
            reader.ReadValueSafe(out bool finished);
            if (!finished) return;
            reader.ReadValueSafe(out byte winner);
            reader.ReadValueSafe(out byte reason);
            reader.ReadValueSafe(out int day);
            reader.ReadValueSafe(out byte phase);
            reader.ReadValueSafe(out FixedString64Bytes neutralLabel);
            reader.ReadValueSafe(out ushort count);
            if (visibleState != GameState.GameOver || count > MaxPlayers)
                throw new InvalidOperationException("Invalid Thuong match result.");
            var finalPlayers = new List<ThuongFinalPlayer>(count);
            for (int i = 0; i < count; i++)
            {
                reader.ReadValueSafe(out int id);
                reader.ReadValueSafe(out FixedString64Bytes name);
                reader.ReadValueSafe(out int character);
                reader.ReadValueSafe(out byte role);
                reader.ReadValueSafe(out byte faction);
                reader.ReadValueSafe(out bool alive);
                reader.ReadValueSafe(out bool awakened);
                reader.ReadValueSafe(out bool won);
                reader.ReadValueSafe(out bool hasDeathRecord);
                reader.ReadValueSafe(out byte deathCause);
                reader.ReadValueSafe(out int deathSourceID);
                finalPlayers.Add(new ThuongFinalPlayer(id, name.ToString(), character, (RoleType)role,
                    (FactionType)faction, alive, awakened, won, hasDeathRecord, (DeathCause)deathCause, deathSourceID));
            }
            // A match has one immutable result, even if another snapshot repeats it.
            matchResult ??= new ThuongMatchResult((ThuongWinner)winner, (ThuongWinReason)reason, day, (GamePhase)phase, finalPlayers, neutralLabel.ToString());
        }
    }
}
