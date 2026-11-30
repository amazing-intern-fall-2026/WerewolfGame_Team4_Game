using System;
using System.Collections.Generic;
using UnityEngine;

public readonly struct AbilityResolution
{
    public PlayerData Actor { get; }
    public PlayerData Target { get; }
    public bool Succeeded { get; }
    public string Message { get; }
    public AbilityResolution(PlayerData actor, PlayerData target, bool succeeded, string message)
    { Actor = actor; Target = target; Succeeded = succeeded; Message = message; }
}

public sealed class AbilitySystem : MonoBehaviour
{
    public static AbilitySystem Instance;
    public GameRoleManager phaseController;
    public NightManager nightSystem;
    public bool MatchIsRunning { get; private set; }
    private readonly Dictionary<int, int> uses = new();
    private readonly Dictionary<int, (int night, int target)> lastNightTargets = new();
    public event Action<AbilityResolution> AbilityResolved;
    private void Awake() => Instance = this;
    private void OnDestroy() { if (Instance == this) Instance = null; }
    public void SetMatchRunning(bool running)
    {
        MatchIsRunning = running;
        if (!running)
        {
            uses.Clear();
            lastNightTargets.Clear();
            if (RoleManager.Instance?.playerRoles != null)
            {
                foreach (var role in RoleManager.Instance.playerRoles.Values)
                {
                    if (role is GuardianRole guardianRole)
                        guardianRole.ResetProtectionHistory();
                }
            }
        }
    }
    public void BeginPhase(GamePhase phase) { uses.Clear(); }
    public int GetEffectiveNightNumber()
    {
        if (nightSystem == null) return 0;
        int effective = nightSystem.CurrentEffectiveNightNumber();
        return effective > 0 ? effective : nightSystem.CurrentNightNumber;
    }
    public int GetBlockedConsecutiveNightTargetId(PlayerData actor)
    {
        if (actor?.roleDefinition == null || !actor.roleDefinition.forbidConsecutiveNightTarget || nightSystem == null)
            return -1;
        if (!lastNightTargets.TryGetValue(actor.playerID, out var previous))
            return -1;
        return GetEffectiveNightNumber() == previous.night + 1 ? previous.target : -1;
    }
    public bool IsConsecutiveNightTargetBlocked(PlayerData actor, PlayerData target)
    {
        if (actor == null || target == null) return false;
        int blockedTargetId = GetBlockedConsecutiveNightTargetId(actor);
        return blockedTargetId >= 0 && blockedTargetId == target.playerID;
    }
    public ActionValidationResult ValidateActor(PlayerData actor)
    {
        var result = Validate(actor, null);
        return result.FailureReason == ActionFailureReason.TargetMissing ? ActionValidationResult.Success() : result;
    }
    public ActionValidationResult Validate(PlayerData actor, PlayerData target)
    {
        if (phaseController == null || nightSystem == null)
            return ActionValidationResult.Fail(ActionFailureReason.MatchNotRunning, "Chưa nối hệ thống điều phối kỹ năng.");
        // UI and submission must both read the registered instances, including their current faction/life state.
        if (actor != null && PlayerManager.Instance?.GetplayerByID(actor.playerID) != actor)
            return ActionValidationResult.Fail(ActionFailureReason.ActorMissing, "Người dùng không thuộc trận hiện tại.");
        if (target != null && PlayerManager.Instance?.GetplayerByID(target.playerID) != target)
            return ActionValidationResult.Fail(ActionFailureReason.TargetMissing, "Mục tiêu không thuộc trận hiện tại.");
        uses.TryGetValue(actor?.playerID ?? -1, out int used);
        var result = AbilityValidator.Validate(MatchIsRunning, phaseController.currentPhase, actor, target, used);
        bool isPackKill = result.IsValid && actor?.roleDefinition != null &&
                          actor.roleDefinition.abilityType == AbilityType.Kill &&
                          (actor.roleDefinition.sharedNightKill || NightManager.IsMonsterPackMember(actor));
        if (isPackKill && target != null && nightSystem != null &&
            !nightSystem.IsDogSpiritDecisionActive &&
            nightSystem.GetMonsterVotedTarget(actor.playerID) == target.playerID)
        {
            return ActionValidationResult.Fail(ActionFailureReason.RepeatedTarget,
                $"Bạn đã bỏ phiếu cho P{target.playerID + 1:00} rồi.");
        }
        if (result.IsValid && IsConsecutiveNightTargetBlocked(actor, target))
            return ActionValidationResult.Fail(ActionFailureReason.RepeatedTarget, "Không thể bảo vệ cùng một người trong hai đêm liên tiếp.");
        return result;
    }
    public ActionValidationResult TryUseAbility(PlayerData actor, PlayerData target)
    {
        var result = Validate(actor, target);
        if (!result.IsValid) return result;
        uses.TryGetValue(actor.playerID, out int used);
        uses[actor.playerID] = used + 1;
        if (actor.roleDefinition.usablePhase == GamePhase.Night)
        {
            int nightNum = GetEffectiveNightNumber();
            lastNightTargets[actor.playerID] = (nightNum, target.playerID);
            if (actor.roleType == RoleType.VillageGuardian &&
                RoleManager.Instance?.playerRoles != null &&
                RoleManager.Instance.playerRoles.TryGetValue(actor.playerID, out BaseRole assignedRole) &&
                assignedRole is GuardianRole guardianRole)
            {
                guardianRole.RecordProtectedTarget(target.playerID, nightNum);
            }
        }
        actor.hasUseNightAction = true;
        if (actor.roleDefinition.usablePhase == GamePhase.Night)
            nightSystem.QueueAbility(actor, target, actor.roleDefinition);
        else
            nightSystem.ResolveAbility(actor, target, actor.roleDefinition);
        actor.NotifyChanged();
        return ActionValidationResult.Success(actor.roleDefinition.usablePhase == GamePhase.Night
            ? "Hành động đã ghi nhận; xử lý ở NightResolution." : "Kỹ năng đã thực hiện.");
    }
    public void Publish(AbilityResolution result) => AbilityResolved?.Invoke(result);
}
