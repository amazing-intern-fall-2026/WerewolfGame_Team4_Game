using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using Thuong.Online;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Kiểm thử tích hợp âm thanh SFX cho 4 sự kiện chính và đảm bảo không ảnh hưởng BGM / AudioManager:
/// 1. Host bỏ phiếu (Vote) -> phát đúng 1 SFX Vote.
/// 2. Client bỏ phiếu (Vote) -> phát đúng 1 SFX Vote, tách biệt Host/Client.
/// 3. Revote (đổi phiếu / vòng bỏ phiếu mới) -> phát SFX khi xác nhận phiếu mới; chọn trùng hoặc không hợp lệ không phát.
/// 4. Host chỉnh số lượng Role trong Lobby của Thương -> phát SFX UI; thao tác không hợp lệ không phát.
/// 5. Host bật/tắt & lưu cấu hình Role -> phát SFX xác nhận khi hợp lệ, chặn khi sai số lượng/thiếu sói.
/// 6. Client nhận đồng bộ Role từ Host -> không phát SFX thao tác.
/// 7. Phe/người chơi thắng -> phát SFX Win.
/// 8. Phe/người chơi thua -> phát SFX Loss (không nhầm Win/Loss; Hòa không phát nhầm).
/// 9. GameOver cập nhật nhiều lần -> không phát trùng lặp Win/Loss.
/// 10. BGM tiếp tục phát bình thường khi SFX hoạt động.
/// 11. Chuyển Scene không tạo AudioManager hoặc AudioSource trùng lặp + kiểm tra SFX Catalog.
/// </summary>
public class WerewolfSfxTests
{
    private readonly List<Object> createdObjects = new List<Object>();
    private AudioClip limbo2Clip;
    private AudioClip darknessClip;
    private AudioClip dayClip;

    private AudioClip voteClip;
    private AudioClip winClip;
    private AudioClip lossClip;
    private AudioClip roleStepClip;
    private AudioClip roleConfirmClip;

    [SetUp]
    public void SetUp()
    {
        limbo2Clip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.MenuAndLobbyAssetPath);
        darknessClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.NightAssetPath);
        dayClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.DayAssetPath);

        voteClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.VoteConfirmedAssetPath);
        winClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchWinAssetPath);
        lossClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchLossAssetPath);
        roleStepClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigStepAssetPath);
        roleConfirmClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigConfirmAssetPath);

        Assert.NotNull(limbo2Clip, $"Không tìm thấy clip {WerewolfBgmCatalog.MenuAndLobbyAssetPath}");
        Assert.NotNull(darknessClip, $"Không tìm thấy clip {WerewolfBgmCatalog.NightAssetPath}");
        Assert.NotNull(dayClip, $"Không tìm thấy clip {WerewolfBgmCatalog.DayAssetPath}");

        Assert.NotNull(voteClip, $"Không tìm thấy clip {WerewolfSfxCatalog.VoteConfirmedAssetPath}");
        Assert.NotNull(winClip, $"Không tìm thấy clip {WerewolfSfxCatalog.MatchWinAssetPath}");
        Assert.NotNull(lossClip, $"Không tìm thấy clip {WerewolfSfxCatalog.MatchLossAssetPath}");
        Assert.NotNull(roleStepClip, $"Không tìm thấy clip {WerewolfSfxCatalog.RoleConfigStepAssetPath}");
        Assert.NotNull(roleConfirmClip, $"Không tìm thấy clip {WerewolfSfxCatalog.RoleConfigConfirmAssetPath}");
    }

    [TearDown]
    public void TearDown()
    {
        ThuongOnlineRoleConfigDialog.HideDialog();
        if (ThuongOnlineRoleConfigDialog.Instance != null)
        {
            createdObjects.Add(ThuongOnlineRoleConfigDialog.Instance.gameObject);
        }
        if (ThuongOnlineRoleConfigAdapter.Instance != null)
        {
            createdObjects.Add(ThuongOnlineRoleConfigAdapter.Instance.gameObject);
        }

        for (int i = createdObjects.Count - 1; i >= 0; i--)
        {
            if (createdObjects[i] != null)
            {
                Object.DestroyImmediate(createdObjects[i]);
            }
        }
        createdObjects.Clear();
    }

    private WerewolfBgmManager CreateTestAudioManager()
    {
        if (WerewolfBgmManager.Instance != null)
        {
            Object.DestroyImmediate(WerewolfBgmManager.Instance.gameObject);
        }

        WerewolfBgmManager manager = WerewolfBgmManager.CreateForTesting(
            limbo2Clip,
            darknessClip,
            dayClip,
            subscribeGlobalSceneEvents: false);
        manager.InjectSfxClipsForTesting(voteClip, winClip, lossClip, roleStepClip, roleConfirmClip);
        manager.ResetSfxDiagnosticsForTesting();
        createdObjects.Add(manager.gameObject);
        return manager;
    }

    [Test]
    public void Sfx01_CatalogSync_HasAllValidAudioClipsFromProject()
    {
        WerewolfSfxCatalog catalog = WerewolfSfxCatalogSync.EnsureCatalogAsset(saveImmediately: false);
        Assert.NotNull(catalog);
        Assert.IsTrue(catalog.HasAllClips);
        Assert.AreEqual(voteClip, catalog.GetClip(SfxCue.VoteConfirmed));
        Assert.AreEqual(winClip, catalog.GetClip(SfxCue.MatchWin));
        Assert.AreEqual(lossClip, catalog.GetClip(SfxCue.MatchLoss));
        Assert.AreEqual(roleStepClip, catalog.GetClip(SfxCue.RoleConfigStep));
        Assert.AreEqual(roleConfirmClip, catalog.GetClip(SfxCue.RoleConfigConfirm));
    }

    [Test]
    public void Sfx02_HostAndClientVoteAndRevote_PlaysVoteSfxOncePerValidConfirmedChange()
    {
        WerewolfBgmManager audio = CreateTestAudioManager();
        var sessionGo = new GameObject("TestThuongSessionVote");
        createdObjects.Add(sessionGo);
        var session = sessionGo.AddComponent<ThuongOnlineSession>();

        // 1. Host / Client xác nhận phiếu bầu đầu tiên cho Player 2 -> phát đúng 1 lần
        session.EvaluateLocalVoteAudioForTesting(true, 2, true);
        Assert.AreEqual(1, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.VoteConfirmed, audio.LastPlayedSfxCue);

        // 2. Nhận gói sync lặp lại cùng target 2 -> không phát trùng
        session.EvaluateLocalVoteAudioForTesting(true, 2, true);
        Assert.AreEqual(1, audio.SfxPlayCount);

        // 3. Revote: đổi phiếu sang Player 3 -> phát thêm 1 lần
        session.EvaluateLocalVoteAudioForTesting(true, 3, true);
        Assert.AreEqual(2, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.VoteConfirmed, audio.LastPlayedSfxCue);

        // 4. Revote sang Không loại ai (-1) -> phát thêm 1 lần
        session.EvaluateLocalVoteAudioForTesting(true, -1, true);
        Assert.AreEqual(3, audio.SfxPlayCount);

        // 5. Sang vòng Revote / Ngày mới reset phiếu -> bỏ phiếu lại cho target -1 vẫn phát
        session.ResetLocalVoteAudioForTesting();
        session.EvaluateLocalVoteAudioForTesting(true, -1, true);
        Assert.AreEqual(4, audio.SfxPlayCount);

        // 6. Trạng thái từ Reconnect hoặc ngoài phase Voting (allowPlay = false) -> không phát
        session.ResetLocalVoteAudioForTesting();
        session.EvaluateLocalVoteAudioForTesting(true, 1, false);
        Assert.AreEqual(4, audio.SfxPlayCount);
    }

    [Test]
    public void Sfx03_HostRoleConfigDialog_StepSaveAndValidationGuards()
    {
        WerewolfBgmManager audio = CreateTestAudioManager();
        ThuongOnlineRoleConfigAdapter.EnsureInstance();
        ThuongOnlineRoleConfigAdapter.Instance.ResetCaches();
        ThuongOnlineRoleConfigDialog.EnsureInstance();

        var initial = ThuongOnlineRoleConfigAdapter.GetDefaultRolesForPlayerCount(4);
        ThuongOnlineRoleConfigDialog.ShowDialog(
            isHost: true,
            initialConfig: initial,
            playerCount: 4,
            onSave: cfg => ThuongOnlineRoleConfigAdapter.Instance.HostSaveConfig(cfg));

        var dialog = ThuongOnlineRoleConfigDialog.Instance;
        Assert.NotNull(dialog);

        MethodInfo changeRole = typeof(ThuongOnlineRoleConfigDialog).GetMethod(
            "ChangeRoleAmount",
            BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo saveClicked = typeof(ThuongOnlineRoleConfigDialog).GetMethod(
            "OnSaveClicked",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(changeRole);
        Assert.NotNull(saveClicked);

        // Host tăng số lượng Seer (0 -> 1, bật role) -> phát RoleConfigStep 1 lần
        changeRole.Invoke(dialog, new object[] { RoleType.Seer, 1 });
        Assert.AreEqual(1, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.RoleConfigStep, audio.LastPlayedSfxCue);

        // Lưu khi tổng vai trò (5) != số người chơi (4) -> không hợp lệ -> KHÔNG phát RoleConfigConfirm
        saveClicked.Invoke(dialog, null);
        Assert.AreEqual(1, audio.SfxPlayCount);
        Assert.IsTrue(ThuongOnlineRoleConfigDialog.IsShowing);

        // Host giảm Villager xuống 1 để tổng = 4 -> phát RoleConfigStep
        changeRole.Invoke(dialog, new object[] { RoleType.Villager, -1 });
        Assert.AreEqual(2, audio.SfxPlayCount);

        // Thử giảm Seer từ 1 -> 0 rồi giảm tiếp xuống -1 -> lần đầu phát (tắt role), lần âm bị chặn không phát
        changeRole.Invoke(dialog, new object[] { RoleType.Seer, -1 });
        Assert.AreEqual(3, audio.SfxPlayCount);
        changeRole.Invoke(dialog, new object[] { RoleType.Seer, -1 });
        Assert.AreEqual(3, audio.SfxPlayCount, "Giảm dưới 0 không hợp lệ, không được phát SFX");

        // Tăng lại Seer 1 -> tổng = 4 và có sói -> Lưu thành công -> phát RoleConfigConfirm
        changeRole.Invoke(dialog, new object[] { RoleType.Seer, 1 });
        Assert.AreEqual(4, audio.SfxPlayCount);

        saveClicked.Invoke(dialog, null);
        Assert.AreEqual(5, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.RoleConfigConfirm, audio.LastPlayedSfxCue);
        Assert.IsFalse(ThuongOnlineRoleConfigDialog.IsShowing);
    }

    [Test]
    public void Sfx04_ClientRoleSync_DoesNotPlayHostRoleEditSfx()
    {
        WerewolfBgmManager audio = CreateTestAudioManager();
        ThuongOnlineRoleConfigAdapter.EnsureInstance();
        ThuongOnlineRoleConfigDialog.EnsureInstance();

        var initial = ThuongOnlineRoleConfigAdapter.GetDefaultRolesForPlayerCount(4);
        ThuongOnlineRoleConfigDialog.ShowDialog(
            isHost: false,
            initialConfig: initial,
            playerCount: 4,
            onSave: null);

        var dialog = ThuongOnlineRoleConfigDialog.Instance;
        var updatedFromHost = new Dictionary<RoleType, int>(initial)
        {
            [RoleType.Seer] = 1,
            [RoleType.Villager] = 1
        };

        // Client nhận đồng bộ cấu hình mới từ Host -> không phát SFX
        dialog.UpdateSynchronizedConfig(updatedFromHost, 4);
        Assert.AreEqual(0, audio.SfxPlayCount);

        // Client cố gọi thao tác chỉnh sửa trực tiếp -> bị chặn hoàn toàn, không phát SFX
        MethodInfo changeRole = typeof(ThuongOnlineRoleConfigDialog).GetMethod(
            "ChangeRoleAmount",
            BindingFlags.Instance | BindingFlags.NonPublic);
        changeRole.Invoke(dialog, new object[] { RoleType.Hunter, 1 });
        Assert.AreEqual(0, audio.SfxPlayCount);
    }

    [Test]
    public void Sfx05_WinAndLossOutcomeResolution_AccurateAndDeduplicatedPerMatch()
    {
        // Kiểm tra ánh xạ phe thắng / thua chính xác cho từng vai trò
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Villagers", RoleType.Villager, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Villagers", RoleType.WhiteHound, false));
        Assert.AreEqual(SfxCue.MatchLoss, NetworkGameOverManager.ResolveLocalOutcomeCue("Villagers", RoleType.DogSpirit, false));
        Assert.AreEqual(SfxCue.MatchLoss, NetworkGameOverManager.ResolveLocalOutcomeCue("Villagers", RoleType.WhiteHound, true));

        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Werewolves", RoleType.DogSpirit, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Werewolves", RoleType.WhiteHound, true));
        Assert.AreEqual(SfxCue.MatchLoss, NetworkGameOverManager.ResolveLocalOutcomeCue("Werewolves", RoleType.Seer, false));

        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("White Wolf", RoleType.WhiteHound, true));
        Assert.AreEqual(SfxCue.MatchLoss, NetworkGameOverManager.ResolveLocalOutcomeCue("White Wolf", RoleType.DogSpirit, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Killer", RoleType.Killer, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Madman", RoleType.Madman, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Fox Spirit", RoleType.FoxSpirit, false));
        Assert.AreEqual(SfxCue.MatchWin, NetworkGameOverManager.ResolveLocalOutcomeCue("Lovers", RoleType.Villager, false, isLoverWinner: true));
        Assert.AreEqual(SfxCue.MatchLoss, NetworkGameOverManager.ResolveLocalOutcomeCue("Lovers", RoleType.Villager, false, isLoverWinner: false));
        Assert.AreEqual(SfxCue.None, NetworkGameOverManager.ResolveLocalOutcomeCue("Draw", RoleType.Villager, false));

        // Kiểm tra chống phát trùng lặp trong ThuongOnlineSession khi nhận GameOver snapshot nhiều lần
        WerewolfBgmManager audio = CreateTestAudioManager();
        var sessionGo = new GameObject("TestThuongSessionEndgame");
        createdObjects.Add(sessionGo);
        var session = sessionGo.AddComponent<ThuongOnlineSession>();

        session.SetupOnlineEndgameAudioForTesting(
            isDraw: false,
            simulatedLocalPlayerId: 0,
            localWon: true,
            simulatedEpoch: 1u,
            resetPlayedFlag: true);

        // Gọi lặp lại 5 lần liên tiếp -> chỉ phát Win đúng 1 lần
        for (int i = 0; i < 5; i++)
        {
            session.EvaluateOnlineEndgameAudioForTesting();
        }
        Assert.AreEqual(1, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.MatchWin, audio.LastPlayedSfxCue);

        // Sang trận mới (matchEpoch = 2) với vai trò thua -> phát Loss đúng 1 lần
        session.SetupOnlineEndgameAudioForTesting(
            isDraw: false,
            simulatedLocalPlayerId: 1,
            localWon: false,
            simulatedEpoch: 2u,
            resetPlayedFlag: true);

        session.EvaluateOnlineEndgameAudioForTesting();
        session.EvaluateOnlineEndgameAudioForTesting();
        Assert.AreEqual(2, audio.SfxPlayCount);
        Assert.AreEqual(SfxCue.MatchLoss, audio.LastPlayedSfxCue);

        // Sang trận hòa (Draw) -> không phát Win hay Loss
        session.SetupOnlineEndgameAudioForTesting(
            isDraw: true,
            simulatedLocalPlayerId: 0,
            localWon: false,
            simulatedEpoch: 3u,
            resetPlayedFlag: true);
        session.EvaluateOnlineEndgameAudioForTesting();
        Assert.AreEqual(2, audio.SfxPlayCount);
    }

    [Test]
    public void Sfx06_BgmRemainsUninterruptedAndNoDuplicateAudioSourcesAcrossSceneChanges()
    {
        WerewolfBgmManager manager = CreateTestAudioManager();

        manager.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.Voting);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.Day, manager.CurrentTrack);
        Assert.AreEqual(dayClip, manager.ActiveClip);
        int bgmPlaysBefore = manager.PlayInvocationCount;

        // Phát chồng nhiều SFX trong lúc nhạc Day đang chạy
        Assert.IsTrue(manager.PlayVoteConfirmedSfx());
        Assert.IsTrue(manager.PlayRoleConfigStepSfx());
        Assert.IsTrue(manager.PlayWinSfx());

        // BGM không bị dừng, đổi clip, hoặc restart
        Assert.AreEqual(BgmTrack.Day, manager.CurrentTrack);
        Assert.AreEqual(dayClip, manager.ActiveClip);
        Assert.AreEqual(bgmPlaysBefore, manager.PlayInvocationCount);
        Assert.IsTrue(manager.IsLooping);

        // Chuyển scene qua lại nhiều lần -> không bao giờ tạo thêm AudioSource BGM hay SFX trùng lặp
        manager.NotifySceneChangedForTesting("MainMenu");
        manager.CompleteFadeImmediatelyForTesting();
        manager.NotifySceneChangedForTesting("Lobby");
        manager.CompleteFadeImmediatelyForTesting();
        manager.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();

        Assert.AreEqual(1, manager.BgmAudioSourceCount);
        Assert.AreEqual(1, manager.SfxAudioSourceCount);
        Assert.AreEqual(BgmTrack.Night, manager.CurrentTrack);
        Assert.AreEqual(darknessClip, manager.ActiveClip);
    }
}
