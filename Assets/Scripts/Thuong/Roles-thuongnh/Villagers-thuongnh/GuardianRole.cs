using UnityEngine;

public class GuardianRole:BaseRole
{
    public int lastTarget = -1;
    public int lastProtectedNight = -1;

    public GuardianRole(PlayerData owner) : base(owner)
    {
        roleType = RoleType.VillageGuardian;
        faction = FactionType.Villager;
    }

    public override void OnGameStart()
    {
        base.OnGameStart();
        ResetProtectionHistory();
    }

    public void ResetProtectionHistory()
    {
        lastTarget = -1;
        lastProtectedNight = -1;
    }

    public void RecordProtectedTarget(int targetID, int nightNumber)
    {
        lastTarget = targetID;
        lastProtectedNight = nightNumber;
    }

    public int GetBlockedConsecutiveTargetId(int currentNight)
    {
        if (lastTarget < 0)
            return -1;
        if (currentNight <= 0 || lastProtectedNight <= 0)
            return lastTarget;
        return currentNight == lastProtectedNight + 1 ? lastTarget : -1;
    }

    public override void UseNightAbility(int TargetID)
    {
        TryUseNightAbility(TargetID, out _);
    }

    public override bool TryUseNightAbility(int targetID, out string feedback)
    {
        int currentNight = NightManager.Instance != null
            ? NightManager.Instance.CurrentEffectiveNightNumber()
            : 0;

        if (GetBlockedConsecutiveTargetId(currentNight) == targetID)
        {
            feedback = "Không thể bảo vệ cùng một người trong hai đêm liên tiếp.";
            return false;
        }
        if (NightManager.Instance == null)
        {
            feedback = "Không tìm thấy hệ thống xử lý ban đêm.";
            return false;
        }
        if (PlayerManager.Instance != null)
        {
            PlayerData target = PlayerManager.Instance.GetplayerByID(targetID);
            if (target == null || !target.isAlive)
            {
                feedback = "Mục tiêu không hợp lệ hoặc đã chết.";
                return false;
            }
        }

        NightManager.Instance.SetProtectedTarget(targetID);
        RecordProtectedTarget(targetID, currentNight);
        feedback = $"Đã chọn bảo vệ Player {targetID + 1}.";
        return true;
    }
}
