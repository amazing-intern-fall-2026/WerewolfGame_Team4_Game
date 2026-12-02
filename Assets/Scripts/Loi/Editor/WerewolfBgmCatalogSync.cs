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
}
