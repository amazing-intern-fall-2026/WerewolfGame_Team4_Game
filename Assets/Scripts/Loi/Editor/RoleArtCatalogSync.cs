using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Tự động đồng bộ toàn bộ hình ảnh thẻ vai trò từ Assets/Art/ vào Assets/Resources/RoleArtCatalog.asset
/// để bản build APK/Standalone hiển thị đúng hình vai trò như trong Unity Editor.
/// </summary>
[InitializeOnLoad]
public class RoleArtCatalogSync : IPreprocessBuildWithReport
{
    public int callbackOrder => 0;

    static RoleArtCatalogSync()
    {
        EditorApplication.delayCall += EnsureCatalogOnStartup;
    }

    private static void EnsureCatalogOnStartup()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
            return;

        EnsureCatalogAsset(saveImmediately: false);
    }

    public void OnPreprocessBuild(BuildReport report)
    {
        EnsureCatalogAsset(saveImmediately: true);
    }

    [MenuItem("Tools/Role Art/Sync Role Art Catalog")]
    public static void SyncCatalogMenu()
    {
        RoleArtCatalog catalog = EnsureCatalogAsset(saveImmediately: true);
        int count = catalog != null && catalog.entries != null ? catalog.entries.Count : 0;
        Debug.Log($"[RoleArtCatalogSync] Đã đồng bộ {count} ảnh vai trò vào {RoleArtCatalog.CatalogAssetPath}");
    }

    public static RoleArtCatalog EnsureCatalogAsset(bool saveImmediately = true)
    {
        RoleArtCatalog catalog = AssetDatabase.LoadAssetAtPath<RoleArtCatalog>(RoleArtCatalog.CatalogAssetPath);
        bool created = false;
        if (catalog == null)
        {
            string dir = Path.GetDirectoryName(RoleArtCatalog.CatalogAssetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            catalog = ScriptableObject.CreateInstance<RoleArtCatalog>();
            AssetDatabase.CreateAsset(catalog, RoleArtCatalog.CatalogAssetPath);
            created = true;
        }

        bool changed = created;
        foreach (var kvp in RoleInfoDatabase.EditorArtPaths)
        {
            Sprite expected = RoleInfoDatabase.LoadEditorSprite(kvp.Value);
            if (expected != null && catalog.GetSprite(kvp.Key) != expected)
            {
                catalog.SetSprite(kvp.Key, expected);
                changed = true;
            }
        }

        if (changed)
        {
            EditorUtility.SetDirty(catalog);
            if (saveImmediately)
            {
                AssetDatabase.SaveAssets();
            }
            RoleInfoDatabase.ClearSpriteCache();
        }

        return catalog;
    }
}
