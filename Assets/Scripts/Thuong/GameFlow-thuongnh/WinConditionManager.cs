using UnityEngine;
public class WinConditionManager : MonoBehaviour
{
    public static WinConditionManager Instance;
    public event System.Action MatchStateChanged;
    public void NotifyMatchStateChanged() => MatchStateChanged?.Invoke();
    [SerializeField, Min(1)] private int maxDay = 7;
    public int MaxDay => maxDay;
    [SerializeField] private bool useEliminationWin = false;
    private GameRoleManager matchEvaluatorOwner;
    private System.Action<bool> matchEvaluator;
    public bool HasMatchEvaluator(GameRoleManager owner) => owner != null && matchEvaluatorOwner == owner && matchEvaluator != null;
    public void InstallMatchEvaluator(GameRoleManager owner, System.Action<bool> evaluator)
    {
        if (owner == null || owner.gameObject.scene != gameObject.scene)
            throw new System.ArgumentException("The match evaluator must belong to this gameplay scene.");
        matchEvaluatorOwner = owner;
        matchEvaluator = evaluator;
    }
    public void RemoveMatchEvaluator(GameRoleManager owner, System.Action<bool> evaluator)
    {
        if (matchEvaluatorOwner != owner || matchEvaluator != evaluator) return;
        matchEvaluatorOwner = null;
        matchEvaluator = null;
    }
    private void Awake() { Instance = this; }
    private void OnDestroy() { if (Instance == this) Instance = null; }
    public void CheckWinCondition() { CheckWinCondition(false); }
    public void CheckWinCondition(bool dayFinished)
    {
        if (WinConditionTestConfig.IsWinConditionDisabled) return;
        var game = GameRoleManager.Instance;
        if (game == null || game.currentState == GameState.GameOver) return;
        if (NetworkGameOverManager.HasPendingHunterDeathShot()) return;
        if (HasMatchEvaluator(game)) { matchEvaluator(dayFinished); return; }
        EvaluateSharedMatch(game, dayFinished);
    }

    private void EvaluateSharedMatch(GameRoleManager game, bool dayFinished)
    {
        var roster = PlayerManager.Instance?.players;
        if (roster == null) return;

        bool integratedRules = game.manualLogicPrototype || game.HasIntegratedLogic;
        var state = new System.Collections.Generic.List<Thuong.Online.ThuongWinPlayer>(roster.Count);
        foreach (var player in roster)
        {
            if (player == null) continue;
            var rule = player.roleDefinition?.neutralWinRule;
            bool foxQualified = RoleManager.Instance != null &&
                RoleManager.Instance.playerRoles.TryGetValue(player.playerID, out var role) &&
                role is FoxSpiritRole fox && fox.HasWon;
            string neutralWinnerLabel = player.faction == FactionType.Neutral && rule != null &&
                rule.IsSatisfied(player, roster) ? rule.BuildWinMessage(player) : null;
            state.Add(new Thuong.Online.ThuongWinPlayer(player.playerID, player.DisplayName, 0,
                player.roleType, player.faction, player.isAlive && !player.isDisconnected, player.wasVotedOut,
                player.loverID, player.isWhiteHoundAwakened, foxQualified, player.hasDeathRecord,
                player.lastDeathCause, player.lastDeathSourceID, neutralWinnerLabel));
        }

        var settings = new Thuong.Online.ThuongOnlineWinSettings
        {
            eliminationWin = integratedRules || useEliminationWin,
            minimumPlayersForParity = Thuong.Online.ThuongOnlineWinSettings.MinimumPlayersForParity,
            specialWinVillageLimit = 2
        };
        float progress = game.manualLogicPrototype ? 0 : TaskManager.Instance != null ? TaskManager.Instance.progress : 0;
        var outcome = Thuong.Online.ThuongMatchOutcome.Evaluate(state, settings, game.currentDay,
            game.currentPhase, progress, maxDay, dayFinished || game.currentPhase == GamePhase.DayResolution);
        if (outcome != null) game.FinishLocalMatch(outcome.WinnerId);
    }

    public bool FoxSpiritHasWon()
    {
        if (RoleManager.Instance == null)
            return false;

        foreach (BaseRole role in RoleManager.Instance.playerRoles.Values)
            if (role is FoxSpiritRole foxSpirit && foxSpirit.HasWon)
                return true;

        return false;
    }
}


