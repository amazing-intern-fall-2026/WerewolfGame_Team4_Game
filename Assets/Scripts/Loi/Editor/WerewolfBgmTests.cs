using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Kiểm thử tích hợp nhạc nền Ma Sói cho cả 10 kịch bản yêu cầu:
/// 1. MainMenu -> 03_Limbo2
/// 2. MainMenu -> Lobby giữ nguyên 03_Limbo2 không phát lại/chồng âm
/// 3. Host và Client cùng ở Lobby -> cùng phát cục bộ 03_Limbo2
/// 4. Lobby -> Game -> Night -> 02_Darkness (Loop)
/// 5. Night -> DayStart -> call_to_adventure_loop (Loop)
/// 6. DayStart -> Event -> Task -> Discussion -> Voting -> giữ nguyên nhạc ban ngày
/// 7. Day -> Night -> quay lại 02_Darkness
/// 8. GameOver -> MainMenu -> trở về 03_Limbo2
/// 9. Host và Client chuyển phase khớp nhạc cục bộ theo từng phase
/// 10. Cập nhật phase lặp lại & bảo vệ singleton không tạo AudioManager/AudioSource trùng lặp
/// </summary>
public class WerewolfBgmTests
{
    private readonly List<Object> createdObjects = new List<Object>();
    private AudioClip limbo2Clip;
    private AudioClip darknessClip;
    private AudioClip callToAdventureClip;

    [SetUp]
    public void SetUp()
    {
        limbo2Clip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.MenuAndLobbyAssetPath);
        darknessClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.NightAssetPath);
        callToAdventureClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.DayAssetPath);

        Assert.NotNull(limbo2Clip, $"Không tìm thấy clip {WerewolfBgmCatalog.MenuAndLobbyAssetPath}");
        Assert.NotNull(darknessClip, $"Không tìm thấy clip {WerewolfBgmCatalog.NightAssetPath}");
        Assert.NotNull(callToAdventureClip, $"Không tìm thấy clip {WerewolfBgmCatalog.DayAssetPath}");
    }

    [TearDown]
    public void TearDown()
    {
        for (int i = createdObjects.Count - 1; i >= 0; i--)
        {
            if (createdObjects[i] != null)
            {
                Object.DestroyImmediate(createdObjects[i]);
            }
        }
        createdObjects.Clear();
    }

    private WerewolfBgmManager CreateTestManager()
    {
        WerewolfBgmManager manager = WerewolfBgmManager.CreateForTesting(
            limbo2Clip,
            darknessClip,
            callToAdventureClip,
            subscribeGlobalSceneEvents: false);
        createdObjects.Add(manager.gameObject);
        return manager;
    }

    [Test]
    public void Bgm01_MainMenu_PlaysLimbo2InLoopWithSingleSource()
    {
        WerewolfBgmManager manager = CreateTestManager();

        manager.NotifySceneChangedForTesting("MainMenu");
        Assert.AreEqual(BgmTrack.MenuAndLobby, manager.CurrentTrack);
        Assert.AreEqual(limbo2Clip, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
        Assert.AreEqual(1, manager.BgmAudioSourceCount);
        Assert.AreEqual(1, manager.PlayInvocationCount);

        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(WerewolfBgmManager.FadeStage.Idle, manager.CurrentFadeStage);
        Assert.AreEqual(manager.TargetVolume, manager.CurrentVolume, 0.001f);
    }

    [Test]
    public void Bgm02_MainMenuToLobby_ContinuesLimbo2WithoutRestartOrOverlap()
    {
        WerewolfBgmManager manager = CreateTestManager();

        manager.NotifySceneChangedForTesting("MainMenu");
        manager.CompleteFadeImmediatelyForTesting();
        int initialPlays = manager.PlayInvocationCount;

        manager.NotifySceneChangedForTesting("Lobby");
        manager.StepFadeForTesting(0.1f, 5);

        Assert.AreEqual(BgmTrack.MenuAndLobby, manager.CurrentTrack);
        Assert.AreEqual(limbo2Clip, manager.ActiveClip);
        Assert.AreEqual(initialPlays, manager.PlayInvocationCount, "Chuyển MainMenu -> Lobby không được phát lại từ đầu");
        Assert.AreEqual(1, manager.BgmAudioSourceCount);
    }

    [Test]
    public void Bgm03_HostAndClientInLobby_BothPlayMenuAndLobbyTrackLocally()
    {
        WerewolfBgmManager hostBgm = CreateTestManager();
        hostBgm.NotifySceneChangedForTesting("Lobby");
        hostBgm.CompleteFadeImmediatelyForTesting();

        // Giải phóng singleton trước khi tạo instance mô phỏng máy Client độc lập
        Object.DestroyImmediate(hostBgm.gameObject);
        WerewolfBgmManager clientBgm = CreateTestManager();
        clientBgm.NotifySceneChangedForTesting("Lobby");
        clientBgm.CompleteFadeImmediatelyForTesting();

        Assert.AreEqual(BgmTrack.MenuAndLobby, clientBgm.CurrentTrack);
        Assert.AreEqual(limbo2Clip, clientBgm.ActiveClip);
        Assert.IsTrue(clientBgm.IsLooping);
    }

    [Test]
    public void Bgm04_LobbyToGameNight_TransitionsSmoothlyToDarknessLoop()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("Lobby");
        manager.CompleteFadeImmediatelyForTesting();

        manager.NotifySceneChangedForTesting("Game", GamePhase.RoleReveal);
        Assert.AreEqual(BgmTrack.None, manager.DesiredTrack);
        Assert.AreEqual(WerewolfBgmManager.FadeStage.FadingOut, manager.CurrentFadeStage);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.None, manager.CurrentTrack);

        manager.HandleConfirmedGamePhase(GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();

        Assert.AreEqual(BgmTrack.Night, manager.CurrentTrack);
        Assert.AreEqual(darknessClip, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
        Assert.AreEqual(manager.TargetVolume, manager.CurrentVolume, 0.001f);
    }

    [Test]
    public void Bgm05_NightToDayStart_TransitionsSmoothlyToCallToAdventureLoop()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(darknessClip, manager.ActiveClip);

        manager.HandleConfirmedGamePhase(GamePhase.DayStart);
        Assert.AreEqual(BgmTrack.Day, manager.DesiredTrack);
        Assert.AreEqual(WerewolfBgmManager.FadeStage.FadingOut, manager.CurrentFadeStage);

        // Giữa lúc fade out vẫn chưa đổi ngay sang bài mới, âm lượng giảm dần mượt mà
        manager.StepFadeForTesting(0.15f, 1);
        Assert.Less(manager.CurrentVolume, manager.TargetVolume);

        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.Day, manager.CurrentTrack);
        Assert.AreEqual(callToAdventureClip, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
        Assert.AreEqual(manager.TargetVolume, manager.CurrentVolume, 0.001f);
    }

    [Test]
    public void Bgm06_DaySubPhases_ContinueDayMusicWithoutRestart()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.DayStart);
        manager.CompleteFadeImmediatelyForTesting();

        int playsAtDayStart = manager.PlayInvocationCount;

        manager.HandleConfirmedGamePhase(GamePhase.Event);
        manager.HandleConfirmedGamePhase(GamePhase.Task);
        manager.HandleConfirmedGamePhase(GamePhase.Discussion);
        manager.HandleConfirmedGamePhase(GamePhase.Voting);
        manager.CompleteFadeImmediatelyForTesting();

        Assert.AreEqual(BgmTrack.Day, manager.CurrentTrack);
        Assert.AreEqual(callToAdventureClip, manager.ActiveClip);
        Assert.AreEqual(playsAtDayStart, manager.PlayInvocationCount,
            "Chuyển qua Event / Task / Discussion / Voting không được restart nhạc ban ngày");
    }

    [Test]
    public void Bgm07_DayToNight_TransitionsBackToDarkness()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("Game", GamePhase.Voting);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(callToAdventureClip, manager.ActiveClip);

        manager.HandleConfirmedGamePhase(GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();

        Assert.AreEqual(BgmTrack.Night, manager.CurrentTrack);
        Assert.AreEqual(darknessClip, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
    }

    [Test]
    public void Bgm08_GameOverToMainMenu_ReturnsToLimbo2()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("Game", GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();

        manager.HandleConfirmedGamePhase(GamePhase.GameOver);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.None, manager.CurrentTrack);
        Assert.IsNull(manager.ActiveClip);

        manager.NotifySceneChangedForTesting("MainMenu");
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.MenuAndLobby, manager.CurrentTrack);
        Assert.AreEqual(limbo2Clip, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
    }

    [Test]
    public void Bgm09_HostAndClientPhaseSync_BothMatchConfirmedPhaseLocally()
    {
        GamePhase[] syncedTimeline =
        {
            GamePhase.Night,
            GamePhase.DayStart,
            GamePhase.Event,
            GamePhase.Task,
            GamePhase.Discussion,
            GamePhase.Voting,
            GamePhase.Night
        };

        var hostResults = new List<BgmTrack>();
        WerewolfBgmManager hostBgm = CreateTestManager();
        hostBgm.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.Setup);
        foreach (GamePhase phase in syncedTimeline)
        {
            hostBgm.HandleConfirmedGamePhase(phase);
            hostBgm.CompleteFadeImmediatelyForTesting();
            hostResults.Add(hostBgm.CurrentTrack);
        }

        Object.DestroyImmediate(hostBgm.gameObject);

        var clientResults = new List<BgmTrack>();
        WerewolfBgmManager clientBgm = CreateTestManager();
        clientBgm.NotifySceneChangedForTesting("OnlineSceneGamePlay", GamePhase.Setup);
        foreach (GamePhase phase in syncedTimeline)
        {
            clientBgm.HandleConfirmedGamePhase(phase);
            clientBgm.CompleteFadeImmediatelyForTesting();
            clientResults.Add(clientBgm.CurrentTrack);
        }

        CollectionAssert.AreEqual(hostResults, clientResults);
        CollectionAssert.AreEqual(
            new[] { BgmTrack.Night, BgmTrack.Day, BgmTrack.Day, BgmTrack.Day, BgmTrack.Day, BgmTrack.Day, BgmTrack.Night },
            clientResults);
    }

    [Test]
    public void Bgm10_RepeatedPhaseUpdatesAndCatalogValidation_NoDuplicatePlaybackOrManagers()
    {
        WerewolfBgmManager manager = CreateTestManager();
        manager.NotifySceneChangedForTesting("Game", GamePhase.Night);
        manager.CompleteFadeImmediatelyForTesting();
        int playCount = manager.PlayInvocationCount;

        // Nhận cùng phase Night liên tục nhiều lần
        for (int i = 0; i < 10; i++)
        {
            manager.HandleConfirmedGamePhase(GamePhase.Night);
        }
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(playCount, manager.PlayInvocationCount, "Không được phát lại khi nhận liên tiếp cùng phase");

        // Thử gắn thêm AudioSource thứ 2 vào GameObject -> EnsureSingleAudioSource phải giữ đúng 1
        manager.gameObject.AddComponent<AudioSource>();
        manager.HandleConfirmedGamePhase(GamePhase.DayStart);
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(1, manager.BgmAudioSourceCount);

        // Kiểm tra CatalogSync đồng bộ đủ 3 file chính xác
        WerewolfBgmCatalog catalog = WerewolfBgmCatalogSync.EnsureCatalogAsset(saveImmediately: false);
        Assert.NotNull(catalog);
        Assert.IsTrue(catalog.HasAllClips);
        Assert.AreEqual(limbo2Clip, catalog.GetClip(BgmTrack.MenuAndLobby));
        Assert.AreEqual(darknessClip, catalog.GetClip(BgmTrack.Night));
        Assert.AreEqual(callToAdventureClip, catalog.GetClip(BgmTrack.Day));
    }
}
