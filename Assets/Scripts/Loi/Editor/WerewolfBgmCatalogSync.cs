using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tự động đồng bộ menu, đêm và ngày vào catalog nhạc nền cho Editor và bản build.
/// </summary>
[InitializeOnLoad]
public static class WerewolfBgmCatalogSync
{
    static WerewolfBgmCatalogSync()
    {
        EditorApplication.delayCall += EnsureCatalogOnStartup;
    }

    private static void EnsureCatalogOnStartup()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
            return;

        EnsureCatalogAsset(saveImmediately: false);
    }

    [MenuItem("Tools/Audio/Sync Werewolf BGM Catalog")]
    public static void SyncCatalogMenu()
    {
        WerewolfBgmCatalog catalog = EnsureCatalogAsset(saveImmediately: true);
        if (catalog != null && catalog.HasAllClips)
        {
            Debug.Log("[WerewolfBgmCatalogSync] Đã đồng bộ đủ 3 file BGM vào " + WerewolfBgmCatalog.CatalogAssetPath);
        }
        else
        {
            Debug.LogWarning("[WerewolfBgmCatalogSync] Không tìm thấy đủ các clip nhạc nền được cấu hình trong catalog.");
        }
    }

    public static WerewolfBgmCatalog EnsureCatalogAsset(bool saveImmediately = true)
    {
        EnsureMobileBgmImportSettings(WerewolfBgmCatalog.MenuAndLobbyAssetPath, saveImmediately);
        EnsureMobileBgmImportSettings(WerewolfBgmCatalog.NightAssetPath, saveImmediately);
        EnsureMobileBgmImportSettings(WerewolfBgmCatalog.DayAssetPath, saveImmediately);

        AudioClip menuClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.MenuAndLobbyAssetPath);
        AudioClip nightClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.NightAssetPath);
        AudioClip dayClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.DayAssetPath);

        WerewolfBgmCatalog catalog = AssetDatabase.LoadAssetAtPath<WerewolfBgmCatalog>(WerewolfBgmCatalog.CatalogAssetPath);
        bool created = false;
        if (catalog == null)
        {
            string dir = Path.GetDirectoryName(WerewolfBgmCatalog.CatalogAssetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            catalog = ScriptableObject.CreateInstance<WerewolfBgmCatalog>();
            AssetDatabase.CreateAsset(catalog, WerewolfBgmCatalog.CatalogAssetPath);
            created = true;
        }

        bool changed = created ||
                       catalog.MenuAndLobbyClip != menuClip ||
                       catalog.NightClip != nightClip ||
                       catalog.DayClip != dayClip;

        if (changed)
        {
            catalog.SetClips(menuClip, nightClip, dayClip);
            EditorUtility.SetDirty(catalog);
            if (saveImmediately)
            {
                AssetDatabase.SaveAssets();
            }
        }

        return catalog;
    }

    public static void EnsureMobileBgmImportSettings(string assetPath, bool saveImmediately = false)
    {
        EnsureMobileAudioImportSettings(
            assetPath,
            AudioClipLoadType.Streaming,
            AudioCompressionFormat.Vorbis,
            0.7f,
            AudioSampleRateSetting.OptimizeSampleRate,
            preloadAudioData: true,
            saveImmediately: saveImmediately);
    }

    public static void EnsureMobileAudioImportSettings(
        string assetPath,
        AudioClipLoadType loadType,
        AudioCompressionFormat compressionFormat,
        float quality,
        AudioSampleRateSetting sampleRateSetting,
        bool preloadAudioData,
        bool saveImmediately = false)
    {
        if (string.IsNullOrEmpty(assetPath)) return;
        AudioImporter importer = AssetImporter.GetAtPath(assetPath) as AudioImporter;
        if (importer == null) return;

        bool changed = false;
        AudioImporterSampleSettings def = importer.defaultSampleSettings;
        if (def.loadType != loadType ||
            def.compressionFormat != compressionFormat ||
            Mathf.Abs(def.quality - quality) > 0.01f ||
            def.sampleRateSetting != sampleRateSetting ||
            def.preloadAudioData != preloadAudioData)
        {
            def.loadType = loadType;
            def.compressionFormat = compressionFormat;
            def.quality = quality;
            def.sampleRateSetting = sampleRateSetting;
            def.preloadAudioData = preloadAudioData;
            importer.defaultSampleSettings = def;
            changed = true;
        }

        AudioImporterSampleSettings androidSettings = importer.GetOverrideSampleSettings("Android");
        if (!importer.ContainsSampleSettingsOverride("Android") ||
            androidSettings.loadType != loadType ||
            androidSettings.compressionFormat != compressionFormat ||
            Mathf.Abs(androidSettings.quality - quality) > 0.01f ||
            androidSettings.sampleRateSetting != sampleRateSetting ||
            androidSettings.preloadAudioData != preloadAudioData)
        {
            androidSettings.loadType = loadType;
            androidSettings.compressionFormat = compressionFormat;
            androidSettings.quality = quality;
            androidSettings.sampleRateSetting = sampleRateSetting;
            androidSettings.preloadAudioData = preloadAudioData;
            importer.SetOverrideSampleSettings("Android", androidSettings);
            changed = true;
        }

        if (changed && saveImmediately)
        {
            importer.SaveAndReimport();
        }
    }
}
