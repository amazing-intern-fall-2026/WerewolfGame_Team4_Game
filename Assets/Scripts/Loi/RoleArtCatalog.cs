using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Scripting;

/// <summary>
/// Lưu toàn bộ Sprite thẻ bài của các vai trò để Unity đóng gói vào bản build qua Resources.
/// </summary>
[Preserve]
[CreateAssetMenu(fileName = "RoleArtCatalog", menuName = "Werewolf/Role Art Catalog")]
public class RoleArtCatalog : ScriptableObject
{
    public const string ResourcesLoadPath = "RoleArtCatalog";
    public const string CatalogAssetPath = "Assets/Resources/RoleArtCatalog.asset";

    [Serializable]
    public class RoleArtEntry
    {
        public RoleType role;
        public Sprite sprite;
    }

    [SerializeField]
    public List<RoleArtEntry> entries = new List<RoleArtEntry>();

    public Sprite GetSprite(RoleType role)
    {
        if (entries == null) return null;
        var entry = entries.Find(e => e != null && e.role == role);
        return entry?.sprite;
    }

    public void SetSprite(RoleType role, Sprite sprite)
    {
        if (sprite == null) return;
        if (entries == null) entries = new List<RoleArtEntry>();
        var entry = entries.Find(e => e != null && e.role == role);
        if (entry != null)
        {
            entry.sprite = sprite;
        }
        else
        {
            entries.Add(new RoleArtEntry { role = role, sprite = sprite });
        }
    }
}
