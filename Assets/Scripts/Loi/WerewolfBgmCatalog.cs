using UnityEngine;
using UnityEngine.Scripting;

public enum BgmTrack
{
    None = 0,
    MenuAndLobby = 1,
    Night = 2,
    Day = 3
}

/// <summary>
/// Lưu 3 clip nhạc nền cho menu, đêm và ban ngày để Unity tự đóng gói qua Resources.
/// </summary>
[Preserve]
[CreateAssetMenu(fileName = "WerewolfBgmCatalog", menuName = "Werewolf/Audio/BGM Catalog")]
public class WerewolfBgmCatalog : ScriptableObject
{
    public const string ResourcesLoadPath = "Audio/WerewolfBgmCatalog";
    public const string CatalogAssetPath = "Assets/Resources/Audio/WerewolfBgmCatalog.asset";

    public const string MenuAndLobbyAssetPath = "Assets/Audio/DarknessAndDemonFields/Music/03_Limbo2.wav";
    public const string NightAssetPath = "Assets/Audio/DarknessAndDemonFields/Music/02_Darkness.wav";
    public const string DayAssetPath = "Assets/Audio/WhatSoundsNice/Adventure Music & SFX/Music/Loops/call_to_adventure_loop.wav";

    [Header("Background Music Clips")]
    [Preserve, SerializeField] private AudioClip menuAndLobbyClip;
    [Preserve, SerializeField] private AudioClip nightClip;
    [Preserve, SerializeField] private AudioClip dayClip;

    public AudioClip MenuAndLobbyClip => menuAndLobbyClip;
    public AudioClip NightClip => nightClip;
    public AudioClip DayClip => dayClip;

    public bool HasAllClips => menuAndLobbyClip != null && nightClip != null && dayClip != null;

    public AudioClip GetClip(BgmTrack track)
    {
        return track switch
        {
            BgmTrack.MenuAndLobby => menuAndLobbyClip,
            BgmTrack.Night => nightClip,
            BgmTrack.Day => dayClip,
            _ => null
        };
    }

    public static string GetExpectedAssetPath(BgmTrack track)
    {
        return track switch
        {
            BgmTrack.MenuAndLobby => MenuAndLobbyAssetPath,
            BgmTrack.Night => NightAssetPath,
            BgmTrack.Day => DayAssetPath,
            _ => string.Empty
        };
    }

    public void SetClips(AudioClip menuAndLobby, AudioClip night, AudioClip day)
    {
        menuAndLobbyClip = menuAndLobby;
        nightClip = night;
        dayClip = day;
    }
}
