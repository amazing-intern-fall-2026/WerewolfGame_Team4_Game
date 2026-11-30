using System;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;

[DefaultExecutionOrder(-50)]
public class NetworkRoleActionBridge : MonoBehaviour
{
    public static NetworkRoleActionBridge Instance { get; private set; }

    private bool phaseInitialized;
    private GamePhase lastPhase;

    // Đảm bảo Role Lobby chỉ được áp dụng một lần
    private bool lobbyRolesApplied;
    public bool LobbyRolesApplied => lobbyRolesApplied;

    private int lastNotifiedDogSpiritNightCycle = -1;
    private int lastNotifiedDogSpiritVictimId = -1;
    private readonly HashSet<int> bittenWhiteHoundPlayerIds = new HashSet<int>();

    public bool HasWhiteHoundBeenBittenTonight(int playerId)
    {
        return bittenWhiteHoundPlayerIds.Contains(playerId);
    }

    public void RecordWhiteHoundBitten(int playerId)
    {
        bittenWhiteHoundPlayerIds.Add(playerId);
    }

    public void ClearBittenWhiteHounds()
    {
        bittenWhiteHoundPlayerIds.Clear();
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    public void ResetForNewMatch()
    {
        lobbyRolesApplied = false;
        phaseInitialized = false;
        lastNotifiedDogSpiritNightCycle = -1;
        lastNotifiedDogSpiritVictimId = -1;
        bittenWhiteHoundPlayerIds.Clear();
        ClearPendingShamanKill();
        ResetShamanCharms();
        ResetGuardianProtectionHistory();
        ResetNightActions();
        Debug.Log("ROLE ACTION BRIDGE: Reset For New Match hoàn tất.");
    }

    public static void ResetAllRoleActionBridgeData()
    {
        if (Instance != null)
        {
            Instance.ResetForNewMatch();
        }
        else
        {
            ResetShamanCharms();
            ResetGuardianProtectionHistory();
            ClearPendingShamanKill();
        }
        Debug.Log("ROLE ACTION BRIDGE: ResetAllRoleActionBridgeData hoàn tất.");
    }

    private static readonly Dictionary<int, (int targetId, int night)> serverGuardianProtectionHistory =
        new Dictionary<int, (int targetId, int night)>();

    public static (int targetId, int night) GetGuardianProtectionHistory(int playerId)
    {
        return serverGuardianProtectionHistory.TryGetValue(playerId, out var history)
            ? history
            : (-1, -1);
    }

    public static void ResetGuardianProtectionHistory()
    {
        serverGuardianProtectionHistory.Clear();
        if (RoleManager.Instance?.playerRoles != null)
        {
            foreach (var role in RoleManager.Instance.playerRoles.Values)
            {
                if (role is GuardianRole guardianRole)
                    guardianRole.ResetProtectionHistory();
            }
        }
    }

    public static int GetCurrentEffectiveNightCycle()
    {
        if (NightManager.Instance != null)
        {
            int nightNum = NightManager.Instance.CurrentEffectiveNightNumber();
            if (nightNum > 0) return nightNum;
        }
        if (NetworkPhaseSync.Instance != null && NetworkPhaseSync.Instance.CurrentNightCycle.Value > 0)
            return NetworkPhaseSync.Instance.CurrentNightCycle.Value;
        if (GameRoleManager.Instance != null && GameRoleManager.Instance.currentDay > 0)
            return GameRoleManager.Instance.currentDay;
        return 0;
    }

    // =========================================================
    // SERVER-AUTHORITATIVE SHAMAN CHARM TRACKING
    // =========================================================
    private static readonly Dictionary<int, bool> serverShamanUsedSave = new Dictionary<int, bool>();
    private static readonly Dictionary<int, bool> serverShamanUsedKill = new Dictionary<int, bool>();

    public static bool IsShamanSaveUsed(int playerId) =>
        serverShamanUsedSave.TryGetValue(playerId, out bool used) && used;

    public static bool IsShamanKillUsed(int playerId) =>
        serverShamanUsedKill.TryGetValue(playerId, out bool used) && used;

    public static void SetShamanSaveUsed(int playerId, bool used)
    {
        serverShamanUsedSave[playerId] = used;
    }

    public static void SetShamanKillUsed(int playerId, bool used)
    {
        serverShamanUsedKill[playerId] = used;
    }

    public static void ResetShamanCharms()
    {
        serverShamanUsedSave.Clear();
        serverShamanUsedKill.Clear();
    }

    // =========================================================
    // PENDING SHAMAN KILL TRACKING (Xử lý cuối Night Phase)
    // =========================================================
    public struct PendingShamanKill
    {
        public int requesterId;
        public int targetId;
    }

    private static readonly List<PendingShamanKill> pendingShamanKills = new List<PendingShamanKill>();

    public static bool HasPendingShamanKill => pendingShamanKills.Count > 0;
    public static IReadOnlyList<PendingShamanKill> PendingShamanKills => pendingShamanKills;
    public static int PendingShamanKillTargetId => pendingShamanKills.Count > 0 ? pendingShamanKills[0].targetId : -1;

    public bool HasPendingShamanKillAction => HasPendingShamanKill;
    public int CurrentPendingShamanKillTargetId => PendingShamanKillTargetId;

    public static void RecordShamanKillTarget(int targetId, int requesterId = -1)
    {
        pendingShamanKills.RemoveAll(k => k.requesterId == requesterId && requesterId != -1);
        pendingShamanKills.Add(new PendingShamanKill { requesterId = requesterId, targetId = targetId });
    }

    public static void ClearPendingShamanKill()
    {
        pendingShamanKills.Clear();
    }

    public static void CancelDisconnectedPlayerActions(int playerId)
    {
        pendingShamanKills.RemoveAll(k => k.requesterId == playerId || k.targetId == playerId);
        if (Instance != null)
        {
            Instance.bittenWhiteHoundPlayerIds.Remove(playerId);
        }
        Debug.Log($"[NetworkRoleActionBridge] ÄÃ£ há»§y cÃ¡c action liÃªn quan Ä‘áº¿n Player {playerId} do disconnect.");
    }

    public static void ResolvePendingShamanKill()
    {
        if (pendingShamanKills.Count == 0) return;

        var snapshot = new List<PendingShamanKill>(pendingShamanKills);
        pendingShamanKills.Clear();

        foreach (var pending in snapshot)
        {
            int targetId = pending.targetId;
            var target = PlayerManager.Instance?.GetplayerByID(targetId);
            if (target == null || !target.isAlive) continue;

            if (DeathResolver.Instance != null)
            {
                var sourcePlayer = PlayerManager.Instance?.GetplayerByID(pending.requesterId);
                var deathReq = new DeathRequest(
                    target,
                    DeathCause.Poison,
                    source: sourcePlayer,
                    bypassProtection: false,
                    sourceRole: RoleType.Shaman
                );
                var outcome = DeathResolver.Instance.TryKill(deathReq);
                Debug.Log($"[NetworkRoleActionBridge] ResolvePendingShamanKill | Shaman (Player {pending.requesterId + 1}) giết Player {targetId + 1} | Kết quả: {outcome.Outcome}");
            }
            else
            {
                bool isProtected =
                    (target.status != null && target.status.isProtected) ||
                    target.HasEffect(StatusEffectType.Protected) ||
                    (NightManager.Instance != null && NightManager.Instance.CurrentProtectedTargetId == targetId);

                if (isProtected)
                {
                    Debug.Log($"[NetworkRoleActionBridge] ResolvePendingShamanKill | Bảo vệ đã chặn bùa giết của Shaman lên Player {targetId + 1}");
                    continue;
                }

                target.isAlive = false;
                target.hasDeathRecord = true;
                target.lastDeathCause = DeathCause.Poison;
                target.lastDeathSourceID = pending.requesterId;
                target.NotifyChanged();
                NetworkPlayerStateSync.SyncGameplayAliveState(targetId, false);
                if (target.loverID != -1 && LoverManager.Instance != null)
                {
                    LoverManager.Instance.LoverDied(target);
                }
                Debug.Log($"[NetworkRoleActionBridge] ResolvePendingShamanKill | Fallback không DeathResolver | Shaman giết Player {targetId + 1}");
            }
        }
    }

    public bool LastActionSuccess { get; private set; }
    public string LastActionMessage { get; private set; }
    public static event Action<ulong, bool, string> OnServerActionResult;

    public void HandleAction(NetworkActionEvent actionEvent)
    {
        OnActionAccepted(actionEvent);
    }

    private void OnEnable()
    {
        NetworkPlayerAction.OnNetworkActionAccepted +=
            OnActionAccepted;

        if (GameRoleManager.Instance != null)
        {
            GameRoleManager.Instance.PhaseChanged -= OnGameRolePhaseChanged;
            GameRoleManager.Instance.PhaseChanged += OnGameRolePhaseChanged;
        }
    }

    private void OnDisable()
    {
        NetworkPlayerAction.OnNetworkActionAccepted -=
            OnActionAccepted;

        if (GameRoleManager.Instance != null)
        {
            GameRoleManager.Instance.PhaseChanged -= OnGameRolePhaseChanged;
        }
    }

    private void Start()
    {
        if (GameRoleManager.Instance != null)
        {
            GameRoleManager.Instance.PhaseChanged -= OnGameRolePhaseChanged;
            GameRoleManager.Instance.PhaseChanged += OnGameRolePhaseChanged;
        }

        if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
        {
            if (NetworkGameRoleSetup.HasSetup() && !lobbyRolesApplied)
            {
                TryApplyLobbyRoles();
            }
        }
    }

    private void OnGameRolePhaseChanged(GamePhase prev, GamePhase next)
    {
        if (prev == GamePhase.Setup && next == GamePhase.RoleReveal)
        {
            if (NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer)
            {
                if (NetworkGameRoleSetup.HasSetup() && !lobbyRolesApplied)
                {
                    TryApplyLobbyRoles();
                }
            }
        }

        // Khi Night Phase kết thúc (hoặc chuyển sang ResolveNight, Discussion, DayStart),
        // tự động giải quyết các mục tiêu bị Shaman dùng Bùa Hại (Poison Kill)
        if (prev == GamePhase.Night || next == GamePhase.ResolveNight || next == GamePhase.Discussion || next == GamePhase.DayStart)
        {
            ResolvePendingShamanKill();
            NetworkGameOverManager.SynchronizeWhiteHoundState();
            NetworkGameOverManager.Instance?.CheckServerWinCondition(forceCheck: true);
        }
    }

    private void Update()
    {
        if (Thuong.Online.ThuongOnlineSession.Active != null) return;
        NetworkGameOverManager.EnsureLoiMatchEvaluatorInstalled();

        if (NetworkManager.Singleton == null)
            return;

        if (!NetworkManager.Singleton.IsServer)
            return;

        // ==========================================
        // APPLY ROLE TỪ LOBBY
        // ==========================================

        if (!lobbyRolesApplied)
        {
            if (NetworkGameRoleSetup.HasSetup())
            {
                TryApplyLobbyRoles();
            }
            else
            {
                EnsureDefaultRolesAssigned();
            }
        }

        // ==========================================
        // PHASE
        // ==========================================

        if (NetworkPhaseSync.Instance == null)
            return;

        GamePhase currentPhase =
            NetworkPhaseSync.Instance.CurrentPhase.Value;

        if (!phaseInitialized)
        {
            phaseInitialized = true;
            lastPhase = currentPhase;

            if (currentPhase == GamePhase.Night)
                ResetNightActions();

            return;
        }

        if (currentPhase == lastPhase)
            return;

        Debug.Log(
            "ROLE ACTION BRIDGE | Phase: "
            + lastPhase
            + " → "
            + currentPhase
        );

        GamePhase oldPhase = lastPhase;
        lastPhase = currentPhase;

        if (oldPhase == GamePhase.Night || currentPhase == GamePhase.ResolveNight || currentPhase == GamePhase.Discussion || currentPhase == GamePhase.DayStart)
        {
            if (NightManager.Instance != null && NightManager.Instance.HasUnresolvedNightResolution)
            {
                NightManager.Instance.ResolveNight();
            }
            ResolvePendingShamanKill();
            NetworkGameOverManager.SynchronizeWhiteHoundState();
            NetworkGameOverManager.Instance?.CheckServerWinCondition(forceCheck: true);
        }

        if (currentPhase == GamePhase.Night)
        {
            ResetNightActions();
        }
        else if (currentPhase != GamePhase.Setup)
        {
            SyncAwakenedWhiteHoundsForNextDay();
        }
    }

    public void SyncAwakenedWhiteHoundsForNextDay()
    {
        if (PlayerManager.Instance?.players == null)
            return;

        bool anyDogSpiritAlive = PlayerManager.Instance.players.Exists(p => p != null && p.isAlive &&
            (p.roleType == RoleType.DogSpirit || p.roleType == RoleType.SerpentSpirit || p.roleType == RoleType.Ogre));

        bool anyAwakened = false;
        foreach (PlayerData player in PlayerManager.Instance.players)
        {
            if (player == null)
                continue;

            bool isWh = player.roleType == RoleType.WhiteHound || player.roleType == RoleType.WhiteWolf;
            bool wasBitten = bittenWhiteHoundPlayerIds.Contains(player.playerID);

            // Cú cắn của DogSpirit vào Bạch Khuyển là để thức tỉnh chuyển hóa, TUYỆT ĐỐI KHÔNG làm Bạch Khuyển chết!
            if (isWh && wasBitten && !player.isAlive)
            {
                if (player.lastDeathCause != DeathCause.Vote && player.lastDeathCause != DeathCause.Poison)
                {
                    player.isAlive = true;
                    NetworkPlayerStateSync.SyncGameplayAliveState(player.playerID, true);
                    Debug.LogWarning($"ROLE ACTION BRIDGE | Khôi phục isAlive = true cho WhiteHound (Player {player.playerID + 1}) do bị DogSpirit cắn thức tỉnh!");
                }
            }

            if (!player.isAlive)
                continue;

            bool isBittenOrAwakened = player.isWhiteHoundAwakened ||
                                      player.faction == FactionType.Monster ||
                                      wasBitten;

            if (!isBittenOrAwakened)
                continue;

            if (player.roleType == RoleType.WhiteHound || player.roleType == RoleType.WhiteWolf)
            {
                player.isWhiteHoundAwakened = true;
                player.faction = FactionType.Monster;
                bittenWhiteHoundPlayerIds.Add(player.playerID);

                // Giữ nguyên roleType là RoleType.WhiteHound, chuyển phe Monster
                if (RoleManager.Instance?.playerRoles != null)
                {
                    if (RoleManager.Instance.playerRoles.TryGetValue(player.playerID, out BaseRole role) &&
                        role is WhiteHound wh)
                    {
                        wh.BecomeMonster();
                        wh.faction = FactionType.Monster;
                    }
                    else if (role != null)
                    {
                        role.faction = FactionType.Monster;
                    }
                }

                player.NotifyChanged();
                NetworkWhiteHoundNotificationUI.NotifyPlayerAwakened(player.playerID);
                anyAwakened = true;
            }
        }

        if (anyAwakened)
        {
            NetworkRoleSync.SyncAllRoleSyncs();
        }
    }

    // =====================================================
    // DEFAULT ROLE ASSIGNMENT (KHI KHÔNG CÓ SETUP TỪ LOBBY)
    // =====================================================
    public void EnsureDefaultRolesAssigned()
    {
        if (lobbyRolesApplied) return;
        if (NetworkGameRoleSetup.HasSetup()) return;

        RoleManager roleManager = RoleManager.Instance ?? FindFirstObjectByType<RoleManager>();
        if (roleManager == null) return;

        PlayerManager playerManager = PlayerManager.Instance ?? FindFirstObjectByType<PlayerManager>();
        if (playerManager == null || playerManager.players == null || playerManager.players.Count == 0) return;

        if (Unity.Netcode.NetworkManager.Singleton != null && playerManager.players.Count < Unity.Netcode.NetworkManager.Singleton.ConnectedClientsIds.Count)
        {
            return;
        }

        if (roleManager.playerRoles != null && roleManager.playerRoles.Count > 0)
        {
            lobbyRolesApplied = true;
            return;
        }

        roleManager.AssignRole();
        lobbyRolesApplied = true;
        NetworkRoleSync.SyncAllRoleSyncs();
        Debug.Log($"ROLE ACTION BRIDGE | Phân vai mặc định tự động hoàn tất cho {playerManager.players.Count} người chơi.");
    }

    // =====================================================
    // APPLY ROLE SETUP TỪ LOBBY
    // =====================================================

    public void TryApplyLobbyRoles(int? seed = null)
    {
        if (Thuong.Online.ThuongOnlineSession.Active != null) return;
        if (!NetworkGameRoleSetup.HasSetup())
            return;

        RoleManager roleManager =
            RoleManager.Instance;

        if (roleManager == null)
            roleManager =
                FindFirstObjectByType<RoleManager>();

        if (roleManager == null)
            return;

        PlayerManager playerManager =
            PlayerManager.Instance;

        if (playerManager == null)
            playerManager =
                FindFirstObjectByType<PlayerManager>();

        if (playerManager == null)
            return;

        if (
            playerManager.players == null ||
            playerManager.players.Count == 0
        )
        {
            return;
        }

        // Chờ tất cả connected clients hoàn tất đăng ký vào PlayerManager
        if (Unity.Netcode.NetworkManager.Singleton != null &&
            playerManager.players.Count < Unity.Netcode.NetworkManager.Singleton.ConnectedClientsIds.Count)
        {
            return;
        }

        List<RoleAmountData> roleSetup =
            NetworkGameRoleSetup.GetRoles();

        if (roleSetup == null || roleSetup.Count == 0)
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE | "
                + "Không có Role Setup từ Lobby."
            );

            return;
        }

        int totalRoles = 0;

        foreach (RoleAmountData data in roleSetup)
        {
            totalRoles += data.Amount;
        }

        int playerCount =
            playerManager.players.Count;

        if (totalRoles != playerCount)
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE | "
                + "Cấu hình Role chưa khớp sĩ số: Số Role ("
                + totalRoles
                + ") != Số Player ("
                + playerCount
                + "). Đang chờ đủ player..."
            );

            return;
        }

        // ==========================================
        // BUILD ROLE POOL TỪ LOBBY
        // ==========================================

        List<RoleType> selectedRoles =
            new List<RoleType>();

        foreach (RoleAmountData data in roleSetup)
        {
            if (data.Amount <= 0)
                continue;

            for (int i = 0; i < data.Amount; i++)
            {
                selectedRoles.Add(
                    data.Role
                );
            }
        }

        if (selectedRoles.Count != playerCount)
        {
            Debug.LogError(
                "ROLE ACTION BRIDGE | "
                + "Không thể tạo Role Pool."
            );

            return;
        }

        // ==========================================
        // SORT PLAYER THEO ID
        // ==========================================

        List<PlayerData> players =
            new List<PlayerData>(
                playerManager.players
            );

        players.RemoveAll(
            player => player == null
        );

        players.Sort(
            (a, b) =>
                a.playerID.CompareTo(
                    b.playerID
                )
        );

        if (players.Count != playerCount)
        {
            Debug.LogError(
                "ROLE ACTION BRIDGE | "
                + "Player list không hợp lệ."
            );

            return;
        }

        // ==========================================
        // SHUFFLE ROLE
        // ==========================================

        ShuffleRoles(
            selectedRoles,
            seed
        );

        // ==========================================
        // CLEAR ROLE CŨ
        // ==========================================

        roleManager.playerRoles ??= new Dictionary<int, BaseRole>();
        roleManager.playerRoles.Clear();

        // ==========================================
        // APPLY ROLE MỚI
        // ==========================================

        for (int i = 0; i < players.Count; i++)
        {
            PlayerData player =
                players[i];

            RoleType roleType =
                selectedRoles[i];

            BaseRole role =
                RoleCatalog.Create(
                    roleType,
                    player
                );

            if (role == null)
            {
                Debug.LogError(
                    "ROLE ACTION BRIDGE | "
                    + "Không tạo được Role "
                    + roleType
                    + " cho Player "
                    + player.playerID
                );

                continue;
            }

            player.roleType =
                roleType;

            player.faction =
                role.faction;

            player.votePower = 1;
            player.hasUseNightAction = false;
            player.hasVoted = false;
            player.isAlive = true;
            player.wasVotedOut = false;
            player.isWhiteHoundAwakened = false;
            player.hasHunterTrap = false;
            player.hasUsedHunterShot = false;
            player.hunterTargetID = -1;
            player.loverID = -1;
            player.status = new PlayerStatus();
            player.effects ??= new List<StatusEffectInstance>();
            player.effects.Clear();

            if (roleType == RoleType.VillageGuardian)
            {
                ThuongOnlineGuardianAdapter.EnsureGuardianSelfTargetConfigured();
            }

            if (roleManager.roleDefinitions != null)
            {
                player.roleDefinition = roleManager.roleDefinitions.Find(roleType);
            }
            player.NotifyChanged();

            roleManager.playerRoles[
                player.playerID
            ] = role;

            role.OnGameStart();

            SyncPlayerControllerRole(player.playerID, roleType);

            Debug.Log(
                "ROLE ACTION BRIDGE | "
                + "Lobby Role Applied | "
                + "Player "
                + player.playerID
                + " → "
                + roleType
            );
        }

        lobbyRolesApplied = true;

        NetworkPlayerAction.ResetServerActionData();

        // Đồng bộ ngay vai trò mới đến tất cả Client
        NetworkRoleSync.SyncAllRoleSyncs();

        // ==========================================
        // DEBUG
        // ==========================================

        Debug.Log(
            "========================================"
        );

        Debug.Log(
            "ROLE ACTION BRIDGE | "
            + "LOBBY ROLE SETUP APPLIED"
        );

        foreach (PlayerData player in players)
        {
            Debug.Log(
                "Player "
                + player.playerID
                + " → "
                + player.roleType
            );
        }

        Debug.Log(
            "========================================"
        );
    }

    private void SyncPlayerControllerRole(int playerId, RoleType roleType)
    {
        if (Unity.Netcode.NetworkManager.Singleton == null || !Unity.Netcode.NetworkManager.Singleton.IsServer)
            return;

        PlayerRole mappedRole;
        switch (roleType)
        {
            case RoleType.DogSpirit:
                mappedRole = PlayerRole.Wolf;
                break;
            case RoleType.Seer:
                mappedRole = PlayerRole.Seer;
                break;
            case RoleType.VillageGuardian:
                mappedRole = PlayerRole.Guardian;
                break;
            case RoleType.Shaman:
                mappedRole = PlayerRole.Witch;
                break;
            default:
                mappedRole = PlayerRole.Villager;
                break;
        }

        if (Unity.Netcode.NetworkManager.Singleton.ConnectedClients.TryGetValue((ulong)playerId, out var client) && client.PlayerObject != null)
        {
            var pc = client.PlayerObject.GetComponent<PlayerController>();
            if (pc != null)
            {
                pc.Role.Value = mappedRole;
            }
        }
        else
        {
            PlayerController[] allPcs = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
            foreach (var pc in allPcs)
            {
                if (pc != null && (int)pc.OwnerClientId == playerId)
                {
                    pc.Role.Value = mappedRole;
                    break;
                }
            }
        }
    }

    // =====================================================
    // SHUFFLE ROLE
    // =====================================================

    private void ShuffleRoles(
        List<RoleType> roles,
        int? seed = null)
    {
        System.Random random =
            seed.HasValue ? new System.Random(seed.Value) : new System.Random();

        for (
            int i = roles.Count - 1;
            i > 0;
            i--
        )
        {
            int j =
                random.Next(
                    i + 1
                );

            RoleType temp =
                roles[i];

            roles[i] = roles[j];

            roles[j] = temp;
        }
    }

    // =====================================================
    // RESET NIGHT
    // =====================================================

    private void ResetNightActions()
    {
        PlayerManager playerManager =
            PlayerManager.Instance;

        if (playerManager == null)
            playerManager =
                FindFirstObjectByType<PlayerManager>();

        if (playerManager == null)
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE: "
                + "Không tìm thấy PlayerManager."
            );

            return;
        }

        if (playerManager.players == null)
            return;

        int resetCount = 0;

        foreach (PlayerData player in playerManager.players)
        {
            if (player == null)
                continue;

            player.hasUseNightAction = false;
            resetCount++;
        }

        lastNotifiedDogSpiritNightCycle = -1;
        lastNotifiedDogSpiritVictimId = -1;
        bittenWhiteHoundPlayerIds.Clear();
        ClearPendingShamanKill();

        Debug.Log(
            "ROLE ACTION BRIDGE | "
            + "RESET NIGHT ACTION | "
            + resetCount
            + " PlayerData"
        );
    }

    // =====================================================
    // ACTION ACCEPTED
    // =====================================================

    private void OnActionAccepted(
        NetworkActionEvent actionEvent)
    {
        Debug.Log(
            "HUNTER DEBUG | OnActionAccepted được gọi."
        );

        int requesterID =
            (int)actionEvent.RequesterPlayerId;

        int targetID =
            (int)actionEvent.TargetPlayerId;

        ulong requesterClientId =
            actionEvent.RequesterPlayerId;

        Debug.Log(
            "HUNTER DEBUG | Requester = "
            + requesterID
            + " | Target = "
            + targetID
        );

        // =====================================================
        // ROLE MANAGER
        // =====================================================

        RoleManager roleManager =
            RoleManager.Instance;

        if (roleManager == null)
        {
            roleManager =
                FindFirstObjectByType<RoleManager>();
        }

        if (roleManager == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | RoleManager NULL."
            );

            SendResult(
                requesterClientId,
                false,
                "Không tìm thấy RoleManager!"
            );

            return;
        }

        // =====================================================
        // ĐẢM BẢO ROLE ĐÃ ĐƯỢC ASSIGN
        // =====================================================

        if (
            roleManager.playerRoles == null ||
            roleManager.playerRoles.Count == 0
        )
        {
            if (NetworkGameRoleSetup.HasSetup())
            {
                TryApplyLobbyRoles();
            }
            else
            {
                Debug.LogWarning(
                    "HUNTER DEBUG | playerRoles đang rỗng. "
                    + "Đang AssignRole()."
                );

                roleManager.AssignRole();

                TryApplyLobbyRoles();
            }
        }

        // =====================================================
        // LẤY ROLE REQUESTER
        // =====================================================

        if (
            !roleManager.playerRoles.TryGetValue(
                requesterID,
                out BaseRole role
            ) || role == null
        )
        {
            PlayerData reqData = PlayerManager.Instance != null ? PlayerManager.Instance.GetplayerByID(requesterID) : null;
            if (reqData != null)
            {
                role = RoleCatalog.Create(reqData.roleType, reqData);
                roleManager.playerRoles[requesterID] = role;
                Debug.Log($"ROLE ACTION BRIDGE | Phục hồi Role {reqData.roleType} cho Player {requesterID + 1}");
            }
        }

        if (role == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | Role NULL."
            );

            SendResult(
                requesterClientId,
                false,
                "Role đang NULL!"
            );

            return;
        }

        if (role == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | Role NULL."
            );

            SendResult(
                requesterClientId,
                false,
                "Role đang NULL!"
            );

            return;
        }

        Debug.Log(
            "HUNTER DEBUG | Role của Player "
            + requesterID
            + " = "
            + role.roleType
        );

        // =====================================================
        // PHASE SYNC
        // =====================================================

        if (NetworkPhaseSync.Instance == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | NetworkPhaseSync NULL."
            );

            SendResult(
                requesterClientId,
                false,
                "NetworkPhaseSync đang NULL!"
            );

            return;
        }

        GamePhase currentPhase =
            NetworkPhaseSync.Instance.CurrentPhase.Value;

        Debug.Log(
            "HUNTER DEBUG | Current Phase = "
            + currentPhase
        );

        // =====================================================
        // PLAYER MANAGER
        // =====================================================

        PlayerManager playerManager =
            PlayerManager.Instance;

        if (playerManager == null)
        {
            playerManager =
                FindFirstObjectByType<PlayerManager>();
        }

        if (playerManager == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | PlayerManager NULL."
            );

            SendResult(
                requesterClientId,
                false,
                "Không tìm thấy PlayerManager!"
            );

            return;
        }

        // =====================================================
        // REQUESTER
        // =====================================================

        PlayerData requester =
            playerManager.GetplayerByID(
                requesterID
            );

        if (requester == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | Requester NULL | ID = "
                + requesterID
            );

            SendResult(
                requesterClientId,
                false,
                "Không tìm thấy Requester!"
            );

            return;
        }

        // =====================================================
        // TARGET
        // =====================================================

        PlayerData target =
            playerManager.GetplayerByID(
                targetID
            );

        if (target == null)
        {
            Debug.LogError(
                "HUNTER DEBUG | Target NULL | ID = "
                + targetID
            );

            SendResult(
                requesterClientId,
                false,
                "Không tìm thấy Target!"
            );

            return;
        }

        Debug.Log(
            "HUNTER DEBUG | Requester Alive = "
            + requester.isAlive
            + " | Target Alive = "
            + target.isAlive
        );

        // =====================================================
        // HUNTER
        // =====================================================

        if (role.roleType == RoleType.Hunter)
        {
            Debug.Log(
                "HUNTER DEBUG | Hunter branch được gọi."
            );

            // -------------------------------------------------
            // Hunter phải chết
            // -------------------------------------------------

            if (requester.isAlive)
            {
                Debug.LogWarning(
                    "HUNTER DEBUG | Hunter vẫn còn sống."
                );

                SendResult(
                    requesterClientId,
                    false,
                    "Hunter phải chết mới có thể bắn trả thù!"
                );

                return;
            }

            Debug.Log(
                "HUNTER DEBUG | Hunter đã chết."
            );

            // -------------------------------------------------
            // Cho phép bắn trong các phase game đang chạy
            // -------------------------------------------------

            if (currentPhase == GamePhase.Setup || currentPhase == GamePhase.GameOver)
            {
                Debug.LogWarning(
                    "HUNTER DEBUG | Sai phase: "
                    + currentPhase
                );

                SendResult(
                    requesterClientId,
                    false,
                    "Không thể bắn ở phase hiện tại!"
                );

                return;
            }

            // -------------------------------------------------
            // Kiểm tra Hunter còn quyền bắn (chỉ 1 lần duy nhất)
            // -------------------------------------------------

            if (!requester.hasHunterTrap || requester.hasUsedHunterShot)
            {
                Debug.LogWarning(
                    "HUNTER DEBUG | Hunter đã sử dụng quyền bắn."
                );

                SendResult(
                    requesterClientId,
                    false,
                    "Thợ Săn đã sử dụng quyền bắn hoặc không có bẫy!"
                );

                return;
            }

            // -------------------------------------------------
            // Target phải còn sống và không phải bản thân
            // -------------------------------------------------

            if (!target.isAlive)
            {
                Debug.LogWarning(
                    "HUNTER DEBUG | Target đã chết."
                );

                SendResult(
                    requesterClientId,
                    false,
                    "Không thể bắn người đã chết!"
                );

                return;
            }

            if (targetID == requesterID)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Thợ Săn không thể tự bắn chính mình!"
                );

                return;
            }

            // Đánh dấu đã dùng quyền bắn
            requester.hasHunterTrap = false;
            requester.hasUsedHunterShot = true;
            requester.hunterTargetID = targetID;

            // -------------------------------------------------
            // Lấy HunterRole
            // -------------------------------------------------

            HunterRole hunterRole =
                role as HunterRole;

            if (hunterRole != null)
            {
                hunterRole.SetTrap(targetID);
            }

            // =================================================
            // DEATH RESOLVER
            // =================================================

            if (DeathResolver.Instance == null)
            {
                Debug.LogError(
                    "HUNTER DEBUG | DeathResolver NULL."
                );

                SendResult(
                    requesterClientId,
                    false,
                    "DeathResolver đang NULL!"
                );

                return;
            }

            // =================================================
            // GIẾT TARGET NGAY
            // =================================================

            bool killed =
                DeathResolver.Instance.TryKillPlayer(
                    targetID,
                    DeathCause.Trap
                );

            Debug.Log(
                "HUNTER DEBUG | TryKillPlayer result = "
                + killed
            );

            if (!killed)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Bẫy không thể giết Target!"
                );

                return;
            }

            // =================================================
            // SUCCESS
            // =================================================

            Debug.Log(
                "Hunter Player "
                + (requesterID + 1)
                + " bắn phát đạn trả thù → Player "
                + (targetID + 1)
                + " chết ngay."
            );

            SendResult(
                requesterClientId,
                true,
                $"Thợ Săn đã bắn tiêu diệt {target.DisplayName}!"
            );

            // Ngay lập tức kiểm tra lại điều kiện thắng thua
            if (NetworkGameOverManager.Instance != null)
            {
                NetworkGameOverManager.Instance.CheckServerWinCondition();
            }
            if (WinConditionManager.Instance != null)
            {
                WinConditionManager.Instance.CheckWinCondition();
            }

            return;
        }

        // =====================================================
        // NORMAL NIGHT ACTION
        // =====================================================

        if (currentPhase != GamePhase.Night)
        {
            SendResult(
                requesterClientId,
                false,
                "Không thể Action ngoài Night!"
            );

            return;
        }

        // =====================================================
        // NORMAL DEV2 ACTION
        // =====================================================

        Debug.Log(
            "ROLE ACTION BRIDGE | "
            + "UseNightAbility("
            + targetID
            + ")"
        );

        bool success;

        // =====================================================
        // VILLAGE GUARDIAN PROTECT (SELF & ALL ALIVE PLAYERS INCLUDING SHAMAN)
        // =====================================================

        if (role.roleType == RoleType.VillageGuardian)
        {
            if (requester == null || !requester.isAlive)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Người chơi đã bị loại."
                );
                return;
            }

            if (!role.HasNightAbility)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Role này không có kỹ năng chủ động ban đêm."
                );
                return;
            }

            bool isNight =
                (NetworkPhaseSync.Instance != null && NetworkPhaseSync.Instance.CurrentPhase.Value == GamePhase.Night) ||
                (NetworkPhaseSync.Instance == null && (GameRoleManager.Instance == null ||
                    (ThuongLogicSceneScope.IsActive
                        ? GameRoleManager.Instance.currentPhase == GamePhase.Night
                        : GameRoleManager.Instance.currentState == GameState.Night)));

            if (!isNight)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Chỉ có thể sử dụng kỹ năng bảo vệ vào ban đêm."
                );
                return;
            }

            PlayerData guardianTarget = PlayerManager.Instance?.GetplayerByID(targetID);
            if (guardianTarget == null || !guardianTarget.isAlive)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Mục tiêu không hợp lệ hoặc đã chết."
                );
                return;
            }

            int currentNight = GetCurrentEffectiveNightCycle();
            bool usedInCurrentNight = requester.hasUseNightAction &&
                (currentNight <= 0 ||
                 (serverGuardianProtectionHistory.TryGetValue(requesterID, out var sameNightHistory) &&
                  sameNightHistory.night == currentNight));
            if (usedInCurrentNight)
            {
                SendResult(
                    requesterClientId,
                    false,
                    "Bạn đã sử dụng kỹ năng trong đêm nay."
                );
                return;
            }

            GuardianRole guardianRole = role as GuardianRole;
            bool blockedByServerHistory = false;
            if (serverGuardianProtectionHistory.TryGetValue(requesterID, out var previousHistory) &&
                previousHistory.targetId == targetID)
            {
                blockedByServerHistory = currentNight <= 0 || previousHistory.night <= 0
                    ? true
                    : currentNight == previousHistory.night + 1;
            }

            if (blockedByServerHistory ||
                (guardianRole != null && guardianRole.GetBlockedConsecutiveTargetId(currentNight) == targetID) ||
                (AbilitySystem.Instance != null && AbilitySystem.Instance.IsConsecutiveNightTargetBlocked(requester, guardianTarget)))
            {
                const string repeatedMsg = "Không thể bảo vệ cùng một người trong hai đêm liên tiếp.";
                Debug.LogWarning("ROLE ACTION BRIDGE | Guardian từ chối bảo vệ | " + repeatedMsg);
                SendResult(requesterClientId, false, repeatedMsg);
                return;
            }

            string guardianFeedback;
            if (RoleManager.UsesConfiguredAbility(requester) && AbilitySystem.Instance != null)
            {
                ThuongOnlineGuardianAdapter.ConfigureDefinition(requester.roleDefinition);
                var abilityResult = AbilitySystem.Instance.TryUseAbility(requester, guardianTarget);
                success = abilityResult.IsValid;
                guardianFeedback = abilityResult.Message;
            }
            else if (guardianRole != null)
            {
                success = guardianRole.TryUseNightAbility(targetID, out guardianFeedback);
            }
            else if (NightManager.Instance != null)
            {
                NightManager.Instance.SetProtectedTarget(targetID);
                success = true;
                guardianFeedback = $"Đã chọn bảo vệ Player {targetID + 1}.";
            }
            else
            {
                success = false;
                guardianFeedback = "Không tìm thấy hệ thống xử lý ban đêm.";
            }

            if (!success)
            {
                Debug.LogWarning(
                    "ROLE ACTION BRIDGE | "
                    + "Guardian từ chối bảo vệ | "
                    + guardianFeedback
                );

                SendResult(
                    requesterClientId,
                    false,
                    guardianFeedback
                );
                return;
            }

            requester.hasUseNightAction = true;
            serverGuardianProtectionHistory[requesterID] = (targetID, currentNight);
            guardianRole?.RecordProtectedTarget(targetID, currentNight);
            NetworkRoleSync.SyncGuardianProtectionState((ulong)requesterID, targetID, currentNight);

            Debug.Log(
                $"ROLE ACTION BRIDGE | Guardian (Player {requesterID + 1}) bảo vệ Player {targetID + 1} ({guardianTarget.roleType}) thành công ở đêm {currentNight}."
            );

            SendResult(
                requesterClientId,
                true,
                guardianFeedback
            );
            return;
        }

        // =====================================================
        // SHAMAN (PHÁP SƯ) LOGIC
        // =====================================================

        if (role.roleType == RoleType.Shaman)
        {
            ShamanRole shamanRole = role as ShamanRole;
            if (shamanRole == null)
            {
                SendResult(requesterClientId, false, "Không tìm thấy ShamanRole!");
                return;
            }

            // Requester validation
            if (requester == null || !requester.isAlive)
            {
                SendResult(requesterClientId, false, "Người chơi đã bị loại.");
                return;
            }

            // Target validation
            if (target == null || !target.isAlive)
            {
                SendResult(requesterClientId, false, "Mục tiêu không tồn tại hoặc đã bị loại.");
                return;
            }

            bool isSave = actionEvent.SubActionId == 1; // 1 = Bùa Lợi (Cứu)
            bool isKill = actionEvent.SubActionId == 2; // 2 = Bùa Hại (Giết)

            if (!isSave && !isKill)
            {
                SendResult(requesterClientId, false, "Vui lòng chọn Bùa Lợi (Cứu) hoặc Bùa Hại (Giết)!");
                return;
            }

            // -------------------------------------------------
            // BÙA LỢI (SAVE / CỨU - CHO PHÉP TỰ CỨU)
            // -------------------------------------------------
            if (isSave)
            {
                if (!shamanRole.HasGoodCharm || IsShamanSaveUsed(requesterID))
                {
                    SendResult(requesterClientId, false, "Bùa Lợi (Cứu) đã được sử dụng trước đó!");
                    return;
                }

                int activeEventId = 0;
                if (NightManager.Instance != null &&
                    NightManager.Instance.TryFindActiveAttackEventForVictim(targetID, out activeEventId))
                {
                    if (!NightManager.Instance.TryValidateAttackEventForSave(activeEventId, targetID, out string saveErr))
                    {
                        SendResult(requesterClientId, false, saveErr);
                        return;
                    }

                    if (!shamanRole.ConsumeGoodCharm())
                    {
                        SendResult(requesterClientId, false, "Bùa Lợi (Cứu) không khả dụng!");
                        return;
                    }

                    SetShamanSaveUsed(requesterID, true);
                    NightManager.Instance.MarkAttackEventRescued(activeEventId);
                    requester.hasUseNightAction = true;
                    GameRoleManager.Instance?.CompleteShamanResponseWindowIfReady();
                }
                else
                {
                    // Trường hợp Shaman dùng Bùa Lợi chủ động trước khi sự kiện tấn công được đăng ký
                    shamanRole.UseGoodCharm(targetID);
                    SetShamanSaveUsed(requesterID, true);
                    requester.hasUseNightAction = true;
                    if (StatusEffectSystem.Instance != null)
                    {
                        StatusEffectSystem.Instance.ApplyEffect(
                            target,
                            StatusEffectType.Protected,
                            1,
                            1,
                            GamePhase.Discussion,
                            requester);
                    }
                    else
                    {
                        target.status ??= new PlayerStatus();
                        target.status.isProtected = true;
                    }
                }

                Debug.Log(
                    requesterID == targetID
                        ? $"ROLE ACTION BRIDGE | Shaman (Player {requesterID + 1}) tự dùng Bùa Lợi cứu bản thân (EventId={activeEventId})"
                        : $"ROLE ACTION BRIDGE | Shaman dùng Bùa Lợi cứu Player {targetID + 1} (EventId={activeEventId})"
                );

                string saveMsg = requesterID == targetID
                    ? "Đã dùng Bùa Lợi tự cứu bản thân thành công!"
                    : $"Đã dùng Bùa Lợi cứu Player {targetID + 1} thành công!";

                // Đồng bộ trạng thái kỹ năng sang Client Shaman
                NetworkRoleSync.SyncShamanCharmState(requesterClientId, true, IsShamanKillUsed(requesterID));

                SendResult(
                    requesterClientId,
                    true,
                    saveMsg
                );

                return;
            }

            // -------------------------------------------------
            // BÙA HẠI (KILL / GIẾT)
            // -------------------------------------------------
            if (isKill)
            {
                if (!shamanRole.HasBadCharm || IsShamanKillUsed(requesterID))
                {
                    SendResult(requesterClientId, false, "Bùa Hại (Giết) đã được sử dụng trước đó!");
                    return;
                }

                if (requesterID == targetID)
                {
                    SendResult(requesterClientId, false, "Không thể dùng Bùa Hại lên chính mình!");
                    return;
                }

                if (target == null || !target.isAlive)
                {
                    SendResult(requesterClientId, false, "Mục tiêu không hợp lệ hoặc đã chết!");
                    return;
                }

                // Ghi nhận mục tiêu cho Bùa Hại, KHÔNG giết ngay lập tức!
                // Mục tiêu vẫn sống và tiếp tục giữ trạng thái hiện tại trong thời gian Night Phase.
                RecordShamanKillTarget(targetID, requesterID);

                // Tiêu hao Bùa Hại trên ShamanRole & Server tracker sau khi lựa chọn hợp lệ được xác nhận
                shamanRole.UseBadCharm(targetID);
                SetShamanKillUsed(requesterID, true);

                // Kích hoạt cơ chế delay 5.0s xử lý bùa hại trong NetworkGameOverManager
                NetworkGameOverManager.TriggerShamanKillDelay(5.0f);

                // Tuyệt đối không dùng hiệu ứng Silenced thay cho Kill (xóa cờ Silenced sai của Dev2)
                if (target.status != null)
                {
                    target.status.isSilenced = false;
                }

                // Đồng bộ trạng thái kỹ năng sang Client Shaman (ẩn nút Kill ngay lập tức)
                NetworkRoleSync.SyncShamanCharmState(requesterClientId, IsShamanSaveUsed(requesterID), true);

                Debug.Log(
                    $"ROLE ACTION BRIDGE | Shaman (Player {requesterID + 1}) đã chọn mục tiêu Bùa Hại là Player {targetID + 1} (sẽ xử lý tử vong khi kết thúc Night Phase)."
                );

                SendResult(
                    requesterClientId,
                    true,
                    $"Đã dùng Bùa Hại lên Player {targetID + 1} thành công (sẽ xử lý khi kết thúc đêm)!"
                );

                return;
            }
        }

        // =====================================================
        // WEAVER OF FATE (ÔNG TƠ BÀ NGUYỆT / DỆT DUYÊN) LOGIC
        // =====================================================
        if (role.roleType == RoleType.WeaverOfFate)
        {
            if (requester == null || !requester.isAlive)
            {
                SendResult(requesterClientId, false, "Người chơi đã bị loại.");
                return;
            }

            if (currentPhase != GamePhase.Night)
            {
                SendResult(requesterClientId, false, "Dệt Duyên chỉ có thể dùng vào ban đêm.");
                return;
            }

            if (requester.hasUseNightAction)
            {
                SendResult(requesterClientId, false, "Dệt Duyên chỉ dùng được một lần mỗi ván.");
                return;
            }

            int lover1 = targetID;
            int lover2 = actionEvent.SubActionId;

            bool makeSuccess = ThuongOnlineWeaverOfFateAdapter.ExecuteMakeLovers(requesterClientId, lover1, lover2, out string weaverFeedback);
            SendResult(requesterClientId, makeSuccess, weaverFeedback);
            return;
        }

        // =====================================================
        // WHITEHOUND INDEPENDENT ATTACK LOGIC (THIRD-PARTY)
        // =====================================================
        bool isWhiteHoundAttacker = role.roleType == RoleType.WhiteHound || role.roleType == RoleType.WhiteWolf;
        if (isWhiteHoundAttacker)
        {
            if (currentPhase != GamePhase.Night)
            {
                SendResult(requesterClientId, false, "Chỉ có thể tấn công vào ban đêm!");
                return;
            }

            if (NightManager.Instance == null)
            {
                SendResult(requesterClientId, false, "Chưa có hệ thống xử lý ban đêm.");
                return;
            }

            if (!NightManager.Instance.TrySubmitWhiteHoundAttack(requester, targetID, out string whFeedback))
            {
                Debug.LogWarning($"ROLE ACTION BRIDGE | Server từ chối WhiteHound (Player {requesterID + 1}) -> Player {targetID + 1}: {whFeedback}");
                SendResult(requesterClientId, false, whFeedback);
                return;
            }

            NotifyShamanAboutDogSpiritTarget(targetID);
            Debug.Log($"ROLE ACTION BRIDGE | WhiteHound (Player {requesterID + 1}) đã chọn mục tiêu tấn công độc lập là Player {targetID + 1}.");
            SendResult(requesterClientId, true, whFeedback);
            return;
        }

        // =====================================================
        // MONSTER VOTE ATTACK (DOGSPIRIT, SERPENTSPIRIT, OGRE) LOGIC
        // =====================================================
        bool isMonsterAttacker = role.roleType == RoleType.DogSpirit ||
                                 role.roleType == RoleType.SerpentSpirit ||
                                 role.roleType == RoleType.Ogre;

        if (isMonsterAttacker)
        {
            if (currentPhase != GamePhase.Night)
            {
                SendResult(requesterClientId, false, "Chỉ có thể tấn công vào ban đêm!");
                return;
            }

            if (NightManager.Instance == null)
            {
                SendResult(requesterClientId, false, "Chưa có hệ thống xử lý ban đêm.");
                return;
            }

            RoleType monsterSource = role.roleType;

            int currentNight = GetCurrentNightNumber();
            if (!NightManager.Instance.TrySubmitMonsterPackTarget(requester, targetID, monsterSource, currentNight, out string packFeedback))
            {
                Debug.LogWarning($"ROLE ACTION BRIDGE | Server từ chối Monster ({role.roleType}, Player {requesterID + 1}) -> Player {targetID + 1}: {packFeedback}");
                SendResult(requesterClientId, false, packFeedback);
                return;
            }

            NightManager.Instance.RecordSubmittedAction(requester, targetID, monsterSource.ToString());

            // Đánh dấu WhiteHound bị cắn nếu cắn trúng WhiteHound chưa thức tỉnh
            if (target != null && (target.roleType == RoleType.WhiteHound || target.roleType == RoleType.WhiteWolf) &&
                !target.isWhiteHoundAwakened && target.faction != FactionType.Monster)
            {
                bittenWhiteHoundPlayerIds.Add(targetID);
                Debug.Log($"ROLE ACTION BRIDGE | {role.roleType} đã cắn WhiteHound (Player {targetID + 1}) -> Ghi nhận WhiteHound bị cắn đêm nay để thức tỉnh và ngăn Dân làng thắng!");
            }

            requester.hasUseNightAction = true;

            // Thông báo cho Shaman biết mục tiêu bị Quái vật tấn công để Shaman kịp dùng Bùa Cứu
            NotifyShamanAboutDogSpiritTarget(targetID);

            Debug.Log($"ROLE ACTION BRIDGE | {role.roleType} (Player {requesterID + 1}) đã cập nhật mục tiêu chung phe Quái vật là Player {targetID + 1}.");

            SendResult(
                requesterClientId,
                true,
                packFeedback
            );

            return;
        }

        // =====================================================
        // NORMAL DEV2 ACTION
        // =====================================================

        string feedback;

        success =
            roleManager.UseNightAbility(
                requesterID,
                targetID,
                out feedback
            );

        // =====================================================
        // DEV2 TỪ CHỐI
        // =====================================================

        if (!success)
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE | "
                + "Dev2 từ chối Action: "
                + feedback
            );

            SendResult(
                requesterClientId,
                false,
                string.IsNullOrEmpty(feedback)
                    ? "Action không thành công!"
                    : feedback
            );

            return;
        }

        // =====================================================
        // ACTION THÀNH CÔNG
        // =====================================================

        Debug.Log(
            "ROLE ACTION BRIDGE | "
            + "Action thành công! "
            + feedback
        );

        SendResult(
            requesterClientId,
            true,
            string.IsNullOrEmpty(feedback)
                ? "Action thành công!"
                : feedback
        );

        // =====================================================
        // SEER RESULT
        // =====================================================

        if (role.roleType == RoleType.Seer)
        {
            SendSeerResult(
                requesterID,
                target
            );
        }

        // =====================================================
        // DOGSPIRIT ATTACK -> NOTIFY SHAMAN
        // =====================================================

        if (role.roleType == RoleType.DogSpirit ||
            (role.roleType == RoleType.WhiteHound && requester != null && requester.isWhiteHoundAwakened))
        {
            if (role.roleType == RoleType.DogSpirit && target != null)
            {
                if (target.roleType == RoleType.WhiteHound || target.roleType == RoleType.WhiteWolf)
                {
                    bittenWhiteHoundPlayerIds.Add(targetID);
                    // QUAN TRỌNG: KHÔNG set target.isWhiteHoundAwakened = true ở đây!
                    // Vì DeathResolver.cs cần điều kiện (!target.isWhiteHoundAwakened == true) để ngăn cái chết (DeathOutcome.Prevented)
                    // và đánh thức WhiteHound thành quái vật. Nếu set true sớm ở đây, DeathResolver sẽ xem như WhiteHound đã thức tỉnh
                    // từ trước và cú cắn này sẽ GIẾT CHẾT WhiteHound!
                    Debug.Log($"ROLE ACTION BRIDGE | DogSpirit đã cắn WhiteHound (Player {targetID + 1}) -> Ghi nhận WhiteHound bị cắn đêm nay để thức tỉnh và ngăn Dân làng thắng!");
                }
            }

            NotifyShamanAboutDogSpiritTarget(
                targetID
            );
        }
    }

    private void SendResult(
        ulong clientId,
        bool success,
        string message)
    {
        LastActionSuccess = success;
        LastActionMessage = message;
        OnServerActionResult?.Invoke(clientId, success, message);

        if (NetworkManager.Singleton == null)
            return;

        if (
            !NetworkManager.Singleton.ConnectedClients
                .TryGetValue(
                    clientId,
                    out NetworkClient client
                )
        )
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE | "
                + "Không tìm thấy Client "
                + clientId
            );

            return;
        }

        if (client.PlayerObject == null)
            return;

        NetworkPlayerAction networkAction =
            client.PlayerObject.GetComponent<
                NetworkPlayerAction
            >();

        if (networkAction == null)
        {
            Debug.LogWarning(
                "ROLE ACTION BRIDGE | "
                + "Không tìm thấy NetworkPlayerAction."
            );

            return;
        }

        networkAction.SendActionResultToClient(
            success,
            message,
            clientId
        );
    }

    // =====================================================
    // SEER RESULT
    // =====================================================

    private void SendSeerResult(
        int requesterID,
        PlayerData target)
    {
        if (target == null)
            return;

        NetworkManager networkManager =
            NetworkManager.Singleton;

        if (networkManager == null)
            return;

        if (
            !networkManager.ConnectedClients.TryGetValue(
                (ulong)requesterID,
                out NetworkClient client
            )
        )
        {
            return;
        }

        if (client.PlayerObject == null)
            return;

        NetworkPlayerAction networkAction =
            client.PlayerObject.GetComponent<
                NetworkPlayerAction
            >();

        if (networkAction == null)
            return;

        RoleType effectiveRole = target.roleType;
        bool anyDogSpiritAlive = PlayerManager.Instance?.players != null &&
                                 PlayerManager.Instance.players.Exists(p => p != null && p.isAlive &&
                                     (p.roleType == RoleType.DogSpirit || p.roleType == RoleType.SerpentSpirit || p.roleType == RoleType.Ogre));

        if ((target.roleType == RoleType.WhiteHound || target.roleType == RoleType.WhiteWolf || target.roleType == RoleType.DogSpirit) &&
            (target.isWhiteHoundAwakened || target.faction == FactionType.Monster || bittenWhiteHoundPlayerIds.Contains(target.playerID) || !anyDogSpiritAlive))
        {
            effectiveRole = RoleType.DogSpirit;
        }

        networkAction.SendSeerResultToClient(
            target.playerID,
            target.playerName,
            effectiveRole,
            (ulong)requesterID
        );
    }

    // =====================================================
    // SHAMAN NOTIFICATION: DOGSPIRIT ATTACK
    // =====================================================

    private void NotifyShamanAboutDogSpiritTarget(int victimId)
    {
        if (RoleManager.Instance == null || RoleManager.Instance.playerRoles == null)
            return;

        if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
            return;

        int currentNight = 1;
        if (NetworkPhaseSync.Instance != null)
        {
            currentNight = NetworkPhaseSync.Instance.CurrentNightCycle.Value;
        }
        else if (GameRoleManager.Instance != null)
        {
            currentNight = GameRoleManager.Instance.currentDay;
        }

        if (currentNight == lastNotifiedDogSpiritNightCycle && victimId == lastNotifiedDogSpiritVictimId)
        {
            return;
        }

        PlayerData victim = PlayerManager.Instance?.GetplayerByID(victimId);
        string victimName = victim != null ? victim.playerName : $"Player {victimId + 1}";

        bool notifiedAny = false;

        foreach (var pair in RoleManager.Instance.playerRoles)
        {
            if (pair.Value is ShamanRole sr && pair.Value.owner != null && pair.Value.owner.isAlive && sr.HasGoodCharm)
            {
                ulong clientId = NetworkShamanNotificationUI.GetClientIdForPlayerId(pair.Key);
                if (clientId == ulong.MaxValue || !NetworkManager.Singleton.ConnectedClients.TryGetValue(clientId, out NetworkClient client))
                    continue;

                if (client.PlayerObject == null)
                    continue;

                NetworkPlayerAction networkAction = client.PlayerObject.GetComponent<NetworkPlayerAction>();
                if (networkAction == null)
                    continue;

                int activeEventId = 0;
                NightManager.Instance?.TryFindActiveAttackEventForVictim(victimId, out activeEventId);
                Debug.Log($"ROLE ACTION BRIDGE | Gửi thông báo DogSpirit cắn {victimName} (ID {victimId}, EventId={activeEventId}) riêng cho Shaman Client {clientId}.");
                networkAction.SendShamanVictimPromptToClient(victimId, victimName, clientId, activeEventId);
                notifiedAny = true;
            }
        }

        if (notifiedAny)
        {
            lastNotifiedDogSpiritNightCycle = currentNight;
            lastNotifiedDogSpiritVictimId = victimId;

            // Ghi log nếu thời gian còn lại ít hơn 8 giây (PhaseTimeRemaining là private set, không thể gán từ ngoài)
            if (GameRoleManager.Instance != null && GameRoleManager.Instance.PhaseTimeRemaining < 8f)
            {
                Debug.LogWarning($"ROLE ACTION BRIDGE | Thời gian đêm còn {GameRoleManager.Instance.PhaseTimeRemaining:F1}s < 8s. " +
                    "Shaman có thể không kịp phản hồi. Cân nhắc tăng nightDuration trong GameRoleManager.");
            }
        }
    }

    private int simulatedNightNumberForTest = -1;

    public void SetNightNumberForTest(int night)
    {
        simulatedNightNumberForTest = night;
    }

    public int GetCurrentNightNumber()
    {
        if (simulatedNightNumberForTest > 0)
        {
            return simulatedNightNumberForTest;
        }

        return ThuongOnlineSerpentSpiritAdapter.GetAuthoritativeNightNumber();
    }
}
