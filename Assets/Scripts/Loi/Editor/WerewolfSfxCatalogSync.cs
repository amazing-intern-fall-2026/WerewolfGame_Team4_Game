using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tự động tạo và đồng bộ Assets/Resources/Audio/WerewolfSfxCatalog.asset
/// trỏ tới các file SFX sẵn có trong project để hoạt động cả trong Editor lẫn bản build.
/// </summary>
[InitializeOnLoad]
public static class WerewolfSfxCatalogSync
{
    static WerewolfSfxCatalogSync()
    {
        EditorApplication.delayCall += EnsureCatalogOnStartup;
    }

    private static void EnsureCatalogOnStartup()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
            return;

        EnsureCatalogAsset(saveImmediately: false);
    }

    [MenuItem("Tools/Audio/Sync Werewolf SFX Catalog")]
    public static void SyncCatalogMenu()
    {
        WerewolfSfxCatalog catalog = EnsureCatalogAsset(saveImmediately: true);
        if (catalog != null && catalog.HasAllClips)
        {
            Debug.Log("[WerewolfSfxCatalogSync] Đã đồng bộ đủ 5 file SFX vào " + WerewolfSfxCatalog.CatalogAssetPath);
        }
        else
        {
            Debug.LogWarning("[WerewolfSfxCatalogSync] Không tìm thấy đủ các file SFX trong project.");
        }
    }

    public static WerewolfSfxCatalog EnsureCatalogAsset(bool saveImmediately = true)
    {
        EnsureMobileSfxImportSettings(WerewolfSfxCatalog.VoteConfirmedAssetPath, saveImmediately);
        EnsureMobileSfxImportSettings(WerewolfSfxCatalog.MatchWinAssetPath, saveImmediately);
        EnsureMobileSfxImportSettings(WerewolfSfxCatalog.MatchLossAssetPath, saveImmediately);
        EnsureMobileSfxImportSettings(WerewolfSfxCatalog.RoleConfigStepAssetPath, saveImmediately);
        EnsureMobileSfxImportSettings(WerewolfSfxCatalog.RoleConfigConfirmAssetPath, saveImmediately);

        AudioClip voteClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.VoteConfirmedAssetPath);
        AudioClip winClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchWinAssetPath);
        AudioClip lossClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchLossAssetPath);
        AudioClip roleStepClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigStepAssetPath);
        AudioClip roleConfirmClip = AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigConfirmAssetPath);

        WerewolfSfxCatalog catalog = AssetDatabase.LoadAssetAtPath<WerewolfSfxCatalog>(WerewolfSfxCatalog.CatalogAssetPath);
        bool created = false;
        if (catalog == null)
        {
            string dir = Path.GetDirectoryName(WerewolfSfxCatalog.CatalogAssetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            catalog = ScriptableObject.CreateInstance<WerewolfSfxCatalog>();
            AssetDatabase.CreateAsset(catalog, WerewolfSfxCatalog.CatalogAssetPath);
            created = true;
        }

        bool changed = created ||
                       catalog.VoteConfirmedClip != voteClip ||
                       catalog.MatchWinClip != winClip ||
                       catalog.MatchLossClip != lossClip ||
                       catalog.RoleConfigStepClip != roleStepClip ||
                       catalog.RoleConfigConfirmClip != roleConfirmClip;

        if (changed)
        {
            catalog.SetClips(voteClip, winClip, lossClip, roleStepClip, roleConfirmClip);
            EditorUtility.SetDirty(catalog);
            if (saveImmediately)
            {
                AssetDatabase.SaveAssets();
            }
        }

        return catalog;
    }

    public static void EnsureMobileSfxImportSettings(string assetPath, bool saveImmediately = false)
    {
        WerewolfBgmCatalogSync.EnsureMobileAudioImportSettings(
            assetPath,
            AudioClipLoadType.DecompressOnLoad,
            AudioCompressionFormat.Vorbis,
            0.85f,
            AudioSampleRateSetting.PreserveSampleRate,
            preloadAudioData: true,
            saveImmediately: saveImmediately);
    }
}
