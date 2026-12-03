using UnityEngine;
using UnityEngine.Scripting;

public enum SfxCue
{
    None = 0,
    VoteConfirmed = 1,
    MatchWin = 2,
    MatchLoss = 3,
    RoleConfigStep = 4,
    RoleConfigConfirm = 5
}

/// <summary>
/// Lưu tham chiếu trực tiếp đến các file SFX có sẵn trong project
/// để đóng gói qua Resources cùng bản build mà không tải thêm hay nhân bản file âm thanh.
/// </summary>
[Preserve]
[CreateAssetMenu(fileName = "WerewolfSfxCatalog", menuName = "Werewolf/Audio/SFX Catalog")]
public class WerewolfSfxCatalog : ScriptableObject
{
    public const string ResourcesLoadPath = "Audio/WerewolfSfxCatalog";
    public const string CatalogAssetPath = "Assets/Resources/Audio/WerewolfSfxCatalog.asset";

    public const string VoteConfirmedAssetPath = "Assets/Minigames/Fruit Collect/catch 3.wav";
    public const string MatchWinAssetPath = "Assets/Minigames/Fruit Collect/catch 1.wav";
    public const string MatchLossAssetPath = "Assets/Minigames/Chop Wood/freesound_community-wood-crack-1-105890.mp3";
    public const string RoleConfigStepAssetPath = "Assets/Minigames/Chop Wood/jerryblessed-heavy-impact-crack-on-wooden-shield-540337_01.wav";
    public const string RoleConfigConfirmAssetPath = "Assets/Minigames/Fruit Collect/catch 4.wav";

    [Header("SFX Clips (Existing Project Audio Files Only)")]
    [Preserve, SerializeField] private AudioClip voteConfirmedClip;
    [Preserve, SerializeField] private AudioClip matchWinClip;
    [Preserve, SerializeField] private AudioClip matchLossClip;
    [Preserve, SerializeField] private AudioClip roleConfigStepClip;
    [Preserve, SerializeField] private AudioClip roleConfigConfirmClip;

    public AudioClip VoteConfirmedClip => voteConfirmedClip;
    public AudioClip MatchWinClip => matchWinClip;
    public AudioClip MatchLossClip => matchLossClip;
    public AudioClip RoleConfigStepClip => roleConfigStepClip;
    public AudioClip RoleConfigConfirmClip => roleConfigConfirmClip;

    public bool HasAllClips =>
        voteConfirmedClip != null &&
        matchWinClip != null &&
        matchLossClip != null &&
        roleConfigStepClip != null &&
        roleConfigConfirmClip != null;

    public AudioClip GetClip(SfxCue cue)
    {
        return cue switch
        {
            SfxCue.VoteConfirmed => voteConfirmedClip,
            SfxCue.MatchWin => matchWinClip,
            SfxCue.MatchLoss => matchLossClip,
            SfxCue.RoleConfigStep => roleConfigStepClip,
            SfxCue.RoleConfigConfirm => roleConfigConfirmClip,
            _ => null
        };
    }

    public static string GetExpectedAssetPath(SfxCue cue)
    {
        return cue switch
        {
            SfxCue.VoteConfirmed => VoteConfirmedAssetPath,
            SfxCue.MatchWin => MatchWinAssetPath,
            SfxCue.MatchLoss => MatchLossAssetPath,
            SfxCue.RoleConfigStep => RoleConfigStepAssetPath,
            SfxCue.RoleConfigConfirm => RoleConfigConfirmAssetPath,
            _ => string.Empty
        };
    }

    public void SetClips(
        AudioClip voteConfirmed,
        AudioClip matchWin,
        AudioClip matchLoss,
        AudioClip roleConfigStep,
        AudioClip roleConfigConfirm)
    {
        voteConfirmedClip = voteConfirmed;
        matchWinClip = matchWin;
        matchLossClip = matchLoss;
        roleConfigStepClip = roleConfigStep;
        roleConfigConfirmClip = roleConfigConfirm;
    }
}
