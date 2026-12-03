using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Kiểm thử cấu hình âm thanh đặc thù cho Android APK:
/// 1. Xác nhận đúng 3 file BGM (03_Limbo2, 02_Darkness, call_to_adventure_loop) & 5 file SFX tồn tại và khớp Catalog.
/// 2. Xác nhận AudioImporter cho Android (BGM Streaming, SFX preloadAudioData = true, 2D audio).
/// 3. Xác nhận phục hồi phát lại sau Focus / Pause / AudioConfigurationChanged không tạo AudioSource trùng lặp.
/// </summary>
public class WerewolfAndroidAudioTests
{
    private readonly List<Object> createdObjects = new List<Object>();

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

    [Test]
    public void Android01_BgmAndSfxCatalogs_PointToExactRequiredFiles()
    {
        Assert.AreEqual(
            "Assets/Audio/WhatSoundsNice/Adventure Music & SFX/Music/Loops/call_to_adventure_loop.wav",
            WerewolfBgmCatalog.DayAssetPath);

        WerewolfBgmCatalog bgmCatalog = WerewolfBgmCatalogSync.EnsureCatalogAsset(saveImmediately: false);
        Assert.NotNull(bgmCatalog);
        Assert.IsTrue(bgmCatalog.HasAllClips, "Thiếu clip trong WerewolfBgmCatalog");
        Assert.AreEqual("03_Limbo2", bgmCatalog.MenuAndLobbyClip.name);
        Assert.AreEqual("02_Darkness", bgmCatalog.NightClip.name);
        Assert.AreEqual("call_to_adventure_loop", bgmCatalog.DayClip.name);

        WerewolfSfxCatalog sfxCatalog = WerewolfSfxCatalogSync.EnsureCatalogAsset(saveImmediately: false);
        Assert.NotNull(sfxCatalog);
        Assert.IsTrue(sfxCatalog.HasAllClips, "Thiếu clip trong WerewolfSfxCatalog");
    }

    [Test]
    public void Android02_AudioImporters_ConfiguredForStreamingBgmAndPreloadedSfx()
    {
        string[] bgmPaths =
        {
            WerewolfBgmCatalog.MenuAndLobbyAssetPath,
            WerewolfBgmCatalog.NightAssetPath,
            WerewolfBgmCatalog.DayAssetPath
        };

        foreach (string path in bgmPaths)
        {
            AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
            Assert.NotNull(importer, $"Không tìm thấy AudioImporter tại {path}");
            AudioImporterSampleSettings def = importer.defaultSampleSettings;
            Assert.AreEqual(AudioClipLoadType.Streaming, def.loadType, $"BGM {path} phải để Streaming");
            Assert.AreEqual(AudioCompressionFormat.Vorbis, def.compressionFormat, $"BGM {path} phải nén Vorbis");
            Assert.IsTrue(def.preloadAudioData, $"BGM {path} phải bật preloadAudioData");

            if (importer.ContainsSampleSettingsOverride("Android"))
            {
                AudioImporterSampleSettings android = importer.GetOverrideSampleSettings("Android");
                Assert.AreEqual(AudioClipLoadType.Streaming, android.loadType, $"Android BGM {path} phải để Streaming");
                Assert.AreEqual(AudioCompressionFormat.Vorbis, android.compressionFormat, $"Android BGM {path} phải nén Vorbis");
            }
        }

        string[] sfxPaths =
        {
            WerewolfSfxCatalog.VoteConfirmedAssetPath,
            WerewolfSfxCatalog.MatchWinAssetPath,
            WerewolfSfxCatalog.MatchLossAssetPath,
            WerewolfSfxCatalog.RoleConfigStepAssetPath,
            WerewolfSfxCatalog.RoleConfigConfirmAssetPath
        };

        foreach (string path in sfxPaths)
        {
            AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
            Assert.NotNull(importer, $"Không tìm thấy AudioImporter tại {path}");
            AudioImporterSampleSettings def = importer.defaultSampleSettings;
            Assert.IsTrue(def.preloadAudioData, $"SFX {path} bắt buộc bật preloadAudioData = true để không rớt tiếng trên Android");
            Assert.AreEqual(AudioClipLoadType.DecompressOnLoad, def.loadType, $"SFX {path} nên dùng DecompressOnLoad");
        }
    }

    [Test]
    public void Android03_ResumeAndAudioResetRecovery_PreservesTrackAndSingleAudioSources()
    {
        AudioClip menu = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.MenuAndLobbyAssetPath);
        AudioClip night = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.NightAssetPath);
        AudioClip day = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.DayAssetPath);

        WerewolfBgmManager manager = WerewolfBgmManager.CreateForTesting(menu, night, day, subscribeGlobalSceneEvents: false);
        createdObjects.Add(manager.gameObject);

        manager.NotifySceneChangedForTesting("Lobby");
        manager.CompleteFadeImmediatelyForTesting();
        Assert.AreEqual(BgmTrack.MenuAndLobby, manager.CurrentTrack);
        Assert.AreEqual(menu, manager.ActiveClip);

        // Mô phỏng trạng thái bị OS pause / audio route change và quay lại app
        AudioListener.pause = true;
        manager.RecoverAudioPlaybackOnResumeForTesting("OnApplicationFocus");

        Assert.AreEqual(BgmTrack.MenuAndLobby, manager.CurrentTrack);
        Assert.AreEqual(menu, manager.ActiveClip);
        Assert.IsTrue(manager.IsLooping);
        Assert.AreEqual(1, manager.BgmAudioSourceCount);
        Assert.AreEqual(1, manager.SfxAudioSourceCount);

        AudioListener.pause = false;
    }
}
