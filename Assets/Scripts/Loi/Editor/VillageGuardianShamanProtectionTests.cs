using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Unit & Integration Tests (TC01-TC13) verifying:
/// 1. VillageGuardian target selection UI includes all alive players including Shaman and self,
///    highlights selected target, and requires confirmation before dispatch.
/// 2. VillageGuardian can protect Shaman and self on both UI and Server.
/// 3. Guardian protection blocks Shaman Bad Charm (DeathCause.Poison) through DeathResolver / NightManager.ResolveNight.
/// 4. Consecutive-night protection limit applies to all targets (including self), allows repeat after skipping/changing,
///    rejects forged client requests, syncs Host & Client, preserves independent damage/no auto-revive,
///    and resets properly on new match.
/// </summary>
public class VillageGuardianShamanProtectionTests
{
    private readonly List<Object> createdObjects = new List<Object>();

    private PlayerManager playerManager;
    private RoleManager roleManager;
    private NightManager nightManager;
    private DeathResolver deathResolver;
    private StatusEffectSystem statusEffectSystem;
    private GameRoleManager gameRoleManager;
    private AbilitySystem abilitySystem;
    private NetworkRoleActionBridge actionBridge;

    private ThuongRoleDefinition guardianDef;
    private ThuongRoleDefinition shamanDef;
    private ThuongRoleDefinition villagerDef;
    private ThuongRoleDefinition dogSpiritDef;

    private T CreateComponent<T>(string goName) where T : Component
    {
        var go = new GameObject(goName);
        createdObjects.Add(go);
        return go.AddComponent<T>();
    }

    private T CreateScriptable<T>() where T : ScriptableObject
    {
        var obj = ScriptableObject.CreateInstance<T>();
        createdObjects.Add(obj);
        return obj;
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        var type = target.GetType();
        while (type != null)
        {
            var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field != null)
            {
                field.SetValue(target, value);
                return;
            }
            type = type.BaseType;
        }
        Assert.Fail($"Field '{fieldName}' not found on {target.GetType().Name}");
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        var type = target.GetType();
        while (type != null)
        {
            var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field != null)
            {
                return (T)field.GetValue(target);
            }
            type = type.BaseType;
        }
        Assert.Fail($"Field '{fieldName}' not found on {target.GetType().Name}");
        return default;
    }

    [SetUp]
    public void SetUp()
    {
        NetworkRoleActionBridge.ResetAllRoleActionBridgeData();
        NetworkRoleSync.ResetAllRoleSyncs();

        playerManager = CreateComponent<PlayerManager>("TestPlayerManager");
        PlayerManager.Instance = playerManager;
        playerManager.players.Clear();

        statusEffectSystem = CreateComponent<StatusEffectSystem>("TestStatusEffectSystem");
        StatusEffectSystem.Instance = statusEffectSystem;

        deathResolver = CreateComponent<DeathResolver>("TestDeathResolver");
        DeathResolver.Instance = deathResolver;

        gameRoleManager = CreateComponent<GameRoleManager>("TestGameRoleManager");
        GameRoleManager.Instance = gameRoleManager;
        gameRoleManager.currentState = GameState.Night;
        gameRoleManager.currentPhase = GamePhase.Night;
        gameRoleManager.currentDay = 1;
        SetPrivateField(gameRoleManager, "started", true);

        nightManager = CreateComponent<NightManager>("TestNightManager");
        NightManager.Instance = nightManager;
        nightManager.ResetForNewMatch();

        roleManager = CreateComponent<RoleManager>("TestRoleManager");
        RoleManager.Instance = roleManager;
        roleManager.playerRoles = new Dictionary<int, BaseRole>();

        abilitySystem = CreateComponent<AbilitySystem>("TestAbilitySystem");
        AbilitySystem.Instance = abilitySystem;
        abilitySystem.phaseController = gameRoleManager;
        abilitySystem.nightSystem = nightManager;
        abilitySystem.SetMatchRunning(true);

        actionBridge = CreateComponent<NetworkRoleActionBridge>("TestActionBridge");

        guardianDef = CreateScriptable<ThuongRoleDefinition>();
        guardianDef.roleType = RoleType.VillageGuardian;
        guardianDef.faction = FactionType.Villager;
        ThuongOnlineGuardianAdapter.ConfigureDefinition(guardianDef);

        shamanDef = CreateScriptable<ThuongRoleDefinition>();
        shamanDef.roleType = RoleType.Shaman;
        shamanDef.faction = FactionType.Villager;
        shamanDef.useLegacyAbility = true;

        villagerDef = CreateScriptable<ThuongRoleDefinition>();
        villagerDef.roleType = RoleType.Villager;
        villagerDef.faction = FactionType.Villager;
        villagerDef.useLegacyAbility = true;

        dogSpiritDef = CreateScriptable<ThuongRoleDefinition>();
        dogSpiritDef.roleType = RoleType.DogSpirit;
        dogSpiritDef.faction = FactionType.Monster;
        dogSpiritDef.abilityType = AbilityType.Kill;
        dogSpiritDef.usablePhase = GamePhase.Night;
        dogSpiritDef.sharedNightKill = true;
    }

    [TearDown]
    public void TearDown()
    {
        NetworkRoleActionBridge.ResetAllRoleActionBridgeData();
        NetworkRoleSync.ResetAllRoleSyncs();

        foreach (var obj in createdObjects)
        {
            if (obj != null)
            {
                Object.DestroyImmediate(obj);
            }
        }
        createdObjects.Clear();

        PlayerManager.Instance = null;
        RoleManager.Instance = null;
        NightManager.Instance = null;
        DeathResolver.Instance = null;
        StatusEffectSystem.Instance = null;
        GameRoleManager.Instance = null;
        AbilitySystem.Instance = null;
        NetworkRoleSync.LocalInstance = null;
        NetworkTargetListUI.Instance = null;
    }

    private PlayerData AddPlayer(int id, string name, RoleType roleType, FactionType faction, ThuongRoleDefinition def = null)
    {
        var p = new PlayerData
        {
            playerID = id,
            playerName = name,
            roleType = roleType,
            faction = faction,
            roleDefinition = def,
            isAlive = true,
            status = new PlayerStatus()
        };
        playerManager.RegisterPlayer(p);

        BaseRole roleObj = RoleCatalog.Create(roleType, p);
        roleObj.OnGameStart();
        roleManager.playerRoles[id] = roleObj;
        return p;
    }

    private (NetworkTargetListUI listUi, Transform container, GameObject confirmPanel, Button confirmBtn, TMP_Text selectedText)
        CreateTargetListUiHarness(int guardianId)
    {
        var canvasGo = new GameObject("TestTargetCanvas");
        createdObjects.Add(canvasGo);

        var targetPanel = new GameObject("TargetPanel");
        targetPanel.transform.SetParent(canvasGo.transform, false);

        var containerGo = new GameObject("CardContainer");
        containerGo.transform.SetParent(targetPanel.transform, false);

        var confirmPanel = new GameObject("ConfirmPanel");
        confirmPanel.transform.SetParent(targetPanel.transform, false);

        var selectedTextGo = new GameObject("SelectedText");
        selectedTextGo.transform.SetParent(confirmPanel.transform, false);
        var selectedText = selectedTextGo.AddComponent<TextMeshProUGUI>();

        var confirmBtnGo = new GameObject("ConfirmBtn");
        confirmBtnGo.transform.SetParent(confirmPanel.transform, false);
        confirmBtnGo.AddComponent<Image>();
        var confirmBtn = confirmBtnGo.AddComponent<Button>();
        var confirmLabelGo = new GameObject("Text");
        confirmLabelGo.transform.SetParent(confirmBtnGo.transform, false);
        confirmLabelGo.AddComponent<TextMeshProUGUI>();

        var cardPrefab = new GameObject("PlayerCardPrefab");
        createdObjects.Add(cardPrefab);
        cardPrefab.AddComponent<Image>();
        cardPrefab.AddComponent<Button>();
        cardPrefab.AddComponent<NetworkTargetCardUI>();
        var cardNameGo = new GameObject("NameText");
        cardNameGo.transform.SetParent(cardPrefab.transform, false);
        var cardNameText = cardNameGo.AddComponent<TextMeshProUGUI>();
        var cardCardUi = cardPrefab.GetComponent<NetworkTargetCardUI>();
        SetPrivateField(cardCardUi, "playerNameText", cardNameText);

        var listUi = canvasGo.AddComponent<NetworkTargetListUI>();
        NetworkTargetListUI.Instance = listUi;
        listUi.SetupForTest(targetPanel, confirmPanel, selectedText, null, confirmBtn, null);
        SetPrivateField(listUi, "cardContainer", containerGo.transform);
        SetPrivateField(listUi, "playerCardPrefab", cardPrefab);
        listUi.SetSimulatedRoleForTest(RoleType.VillageGuardian);

        var roleSyncGo = new GameObject("GuardianRoleSync");
        createdObjects.Add(roleSyncGo);
        var roleSync = roleSyncGo.AddComponent<NetworkRoleSync>();
        roleSync.SetOwnerIdForTest((ulong)guardianId);
        NetworkRoleSync.LocalInstance = roleSync;
        roleSync.SyncCurrentRole();

        return (listUi, containerGo.transform, confirmPanel, confirmBtn, selectedText);
    }

    private static List<int> GetDisplayedCardPlayerIds(Transform container)
    {
        var ids = new List<int>();
        for (int i = 0; i < container.childCount; i++)
        {
            var card = container.GetChild(i).GetComponent<NetworkTargetCardUI>();
            if (card != null)
            {
                ids.Add(card.GetPlayerID());
            }
        }
        return ids;
    }

    [Test]
    public void TC01_GuardianTargetSelectionUI_ShowsShamanAndSelfAndAllAlivePlayers()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);
        AddPlayer(2, "Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(3, "DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);

        nightManager.StartNight();

        var (listUi, container, confirmPanel, confirmBtn, selectedText) = CreateTargetListUiHarness(0);
        listUi.ShowTargetList(0);

        List<int> shownIds = GetDisplayedCardPlayerIds(container);
        CollectionAssert.AreEquivalent(new[] { 0, 1, 2, 3 }, shownIds,
            "UI chọn mục tiêu của VillageGuardian phải hiển thị bản thân, Shaman và tất cả người chơi còn sống.");

        Assert.IsTrue(confirmPanel.activeSelf);
        Assert.IsFalse(confirmBtn.interactable, "Chưa chọn mục tiêu thì chưa được bật nút xác nhận.");

        // Select Shaman card and verify highlighted state + confirmation readiness
        NetworkTargetCardUI shamanCard = null;
        for (int i = 0; i < container.childCount; i++)
        {
            var c = container.GetChild(i).GetComponent<NetworkTargetCardUI>();
            if (c != null && c.GetPlayerID() == 1)
            {
                shamanCard = c;
                break;
            }
        }
        Assert.NotNull(shamanCard);
        listUi.OnCardSelected(shamanCard, 1, "P02 Shaman");
        Assert.IsTrue(confirmBtn.interactable);
        StringAssert.Contains("P02 Shaman", selectedText.text);
        Assert.AreEqual("XÁC NHẬN BẢO VỆ", confirmBtn.GetComponentInChildren<TMP_Text>().text);
    }

    [Test]
    public void TC02_VillageGuardian_CanProtectShaman_ServerAcceptsAndAppliesProtection()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData shaman = AddPlayer(1, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        nightManager.StartNight();

        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));

        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);
        nightManager.ResolveNight();
        Assert.IsTrue(shaman.HasEffect(StatusEffectType.Protected),
            "Shaman phải nhận hiệu ứng Protected sau khi VillageGuardian bảo vệ.");
    }

    [Test]
    public void TC03_VillageGuardian_CanProtectSelf_AndSurvivesMonsterAttack()
    {
        PlayerData guardian = AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);

        nightManager.StartNight();

        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);

        nightManager.SetMonsterTarget(0, RoleType.DogSpirit);
        nightManager.ResolveNight();

        Assert.IsTrue(guardian.isAlive, "VillageGuardian tự bảo vệ bản thân phải sống sót trước đòn tấn công.");
    }

    [Test]
    public void TC04_ShamanBadCharm_BlockedWhenTargetProtectedByGuardian()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData target = AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        nightManager.StartNight();

        // Guardian protects P02
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);

        // Shaman uses Bad Charm (subActionId == 2) on P02
        actionBridge.HandleAction(new NetworkActionEvent(2, 1, 2));
        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);

        nightManager.ResolveNight();

        Assert.IsTrue(target.isAlive,
            "Khi VillageGuardian đã bảo vệ P02, Bùa Giết (Bad Charm) của Shaman phải bị chặn qua DeathResolver và P02 sống sót.");
    }

    [Test]
    public void TC05_ShamanBadCharm_KillsUnprotectedTargetNormally()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData targetP02 = AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);
        AddPlayer(3, "P04", RoleType.Villager, FactionType.Villager, villagerDef);

        nightManager.StartNight();

        // Guardian protects P04 instead of P02
        actionBridge.HandleAction(new NetworkActionEvent(0, 3, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);

        // Shaman uses Bad Charm on P02
        actionBridge.HandleAction(new NetworkActionEvent(2, 1, 2));
        Assert.IsTrue(actionBridge.LastActionSuccess);

        nightManager.ResolveNight();

        Assert.IsFalse(targetP02.isAlive, "Mục tiêu không được bảo vệ vẫn phải bị Bùa Giết loại.");
        Assert.AreEqual(DeathCause.Poison, targetP02.lastDeathCause);
    }

    [Test]
    public void TC06_ConsecutiveNightProtection_BlockedOnUIAndServer()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        var (listUi, container, _, _, _) = CreateTargetListUiHarness(0);

        // Night 1: protect P02
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 2: P02 must be excluded from UI and rejected on Server
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);

        listUi.ShowTargetList(0);
        List<int> shownNight2 = GetDisplayedCardPlayerIds(container);
        Assert.IsFalse(shownNight2.Contains(1), "UI Đêm 2 không được hiển thị người vừa được bảo vệ ở Đêm 1.");
        Assert.IsTrue(shownNight2.Contains(2), "Shaman vẫn phải hiển thị ở Đêm 2.");

        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối bảo vệ cùng mục tiêu ở Đêm 2.");
    }

    [Test]
    public void TC07_ConsecutiveNightSelfProtection_BlockedOnUIAndServer()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);

        var (listUi, container, _, _, _) = CreateTargetListUiHarness(0);

        // Night 1: self-protect
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 2: self must be blocked
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);

        listUi.ShowTargetList(0);
        List<int> shownNight2 = GetDisplayedCardPlayerIds(container);
        Assert.IsFalse(shownNight2.Contains(0), "UI Đêm 2 không được cho phép tự bảo vệ liên tiếp.");

        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối tự bảo vệ hai đêm liên tiếp.");
    }

    [Test]
    public void TC08_CanReprotectTargetOnNight3_AfterChangingOrSkippingNight2()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        // Scenario A: Night 1 P02 -> Night 2 Shaman -> Night 3 P02
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 2, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Đêm 3 phải được phép bảo vệ lại P02 sau khi đã đổi sang mục tiêu khác ở Đêm 2.");
        nightManager.ResolveNight();

        // Scenario B: Reset and test skipping Night 2 (Night 1 P02 -> Night 2 skip -> Night 3 P02)
        NetworkRoleActionBridge.ResetAllRoleActionBridgeData();
        nightManager.ResetForNewMatch();
        abilitySystem.SetMatchRunning(false);
        abilitySystem.SetMatchRunning(true);

        nightManager.StartNight(); // Night 1
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight(); // Night 2 (skipped)
        abilitySystem.BeginPhase(GamePhase.Night);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight(); // Night 3
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Đêm 3 phải được phép bảo vệ lại P02 nếu Night 2 bỏ lượt.");
    }

    [Test]
    public void TC09_ServerRejectsForgedClientRequests()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData p2 = AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData deadPlayer = AddPlayer(2, "Dead", RoleType.Villager, FactionType.Villager, villagerDef);
        deadPlayer.isAlive = false;

        nightManager.StartNight();

        // 1. Forged protect on dead player
        actionBridge.HandleAction(new NetworkActionEvent(0, 2, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối bảo vệ người chơi đã chết.");

        // 2. Valid Night 1 protect P02, then forged duplicate / Night 2 repeat
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối request lặp lại trong cùng đêm.");

        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // 3. Forged request during Day phase
        gameRoleManager.currentPhase = GamePhase.Discussion;
        gameRoleManager.currentState = GameState.Day;
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối request bảo vệ ngoài pha ban đêm.");

        // 4. Forged repeat in Night 2
        gameRoleManager.currentPhase = GamePhase.Night;
        gameRoleManager.currentState = GameState.Night;
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Server phải từ chối request giả mạo bảo vệ cùng người ở Đêm 2.");
        Assert.IsTrue(p2.isAlive);
    }

    [Test]
    public void TC10_HostAndClientState_SyncedCorrectlyForGuardianHistoryAndTargets()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);
        AddPlayer(2, "P03", RoleType.Villager, FactionType.Villager, villagerDef);

        var (listUi, container, _, _, _) = CreateTargetListUiHarness(0);
        NetworkRoleSync clientSync = NetworkRoleSync.LocalInstance;

        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);

        Assert.AreEqual(1, clientSync.LastProtectedTargetId);
        Assert.AreEqual(1, clientSync.LastProtectedNight);

        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        listUi.ShowTargetList(0);

        List<int> shownIds = GetDisplayedCardPlayerIds(container);
        Assert.IsFalse(shownIds.Contains(1), "Sau khi đồng bộ trạng thái bảo vệ Đêm 1, Client UI Đêm 2 phải loại P02 (Shaman).");
        Assert.IsTrue(shownIds.Contains(0) && shownIds.Contains(2));
    }

    [Test]
    public void TC11_IndependentDamageValid_AndDeadPlayerNeverAutoRevived()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData p2 = AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData p3 = AddPlayer(2, "P03", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(3, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        nightManager.StartNight();

        // P02 already dies from Monster attack first, then Guardian protection does NOT auto-revive P02
        p2.isAlive = false;
        p2.hasDeathRecord = true;
        p2.lastDeathCause = DeathCause.Monster;

        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Không thể bảo vệ người chơi đã chết.");
        Assert.IsFalse(p2.isAlive, "Người chơi đã chết không được tự động hồi sinh.");

        // Meanwhile Shaman Bad Charm on unprotected P03 kills P03 normally
        actionBridge.HandleAction(new NetworkActionEvent(3, 2, 2));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        Assert.IsFalse(p3.isAlive, "Sát thương độc lập lên mục tiêu không được bảo vệ vẫn hoạt động bình thường.");
    }

    [Test]
    public void TC12_NewMatch_ResetsProtectionHistory()
    {
        AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);

        var roleSyncGo = new GameObject("RoleSyncResetTest");
        createdObjects.Add(roleSyncGo);
        var roleSync = roleSyncGo.AddComponent<NetworkRoleSync>();
        roleSync.SetOwnerIdForTest(0);
        NetworkRoleSync.LocalInstance = roleSync;
        roleSync.SyncCurrentRole();

        // Match 1 Night 1 protects Shaman (ID 1)
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        Assert.AreEqual(1, roleSync.LastProtectedTargetId);

        // Start New Match: reset bridge, nightManager, abilitySystem, roleSync
        NetworkRoleActionBridge.ResetAllRoleActionBridgeData();
        NetworkRoleSync.ResetAllRoleSyncs();
        nightManager.ResetForNewMatch();
        abilitySystem.SetMatchRunning(false);
        abilitySystem.SetMatchRunning(true);
        foreach (var p in playerManager.players)
        {
            p.isAlive = true;
            p.hasUseNightAction = false;
        }
        roleSync.SyncCurrentRole();
        Assert.AreEqual(-1, roleSync.LastProtectedTargetId);

        // Match 2 Night 1 must allow protecting Shaman (ID 1) immediately
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Ván mới phải reset lịch sử bảo vệ để cho phép chọn lại P02 ngay Đêm 1.");
    }

    [Test]
    public void TC13_MultiNightRegression_GuardianShamanDogSpiritWhiteHoundSerpentSpirit()
    {
        PlayerData guardian = AddPlayer(0, "Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData shaman = AddPlayer(1, "Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);
        PlayerData villager = AddPlayer(2, "Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(3, "DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        PlayerData whiteHound = AddPlayer(4, "WhiteHound", RoleType.WhiteHound, FactionType.Neutral, null);
        whiteHound.isWhiteHoundAwakened = true;
        PlayerData serpent = AddPlayer(5, "SerpentSpirit", RoleType.SerpentSpirit, FactionType.Monster, null);

        // Night 1: Guardian protects Shaman; DogSpirit votes Villager (P03); Serpent blocked before Night 3
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);

        bool serpentNight1 = roleManager.UseNightAbility(5, 2, out _);
        Assert.IsFalse(serpentNight1, "Xà Tinh chưa được dùng kỹ năng ở Đêm 1.");

        // WhiteHound bites Villager independently
        Assert.IsTrue(nightManager.TrySubmitWhiteHoundAttack(whiteHound, 2, out _));
        nightManager.ResolveNight();
        Assert.IsFalse(villager.isAlive, "Bạch Khuyển vẫn tấn công độc lập thành công.");
        Assert.IsTrue(shaman.isAlive, "Shaman được Bảo vệ che chở sống sót qua Đêm 1.");
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 2: Guardian cannot reprotect Shaman, switches to self; Shaman Bad Charm on WhiteHound succeeds
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);

        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Không được bảo vệ lại Shaman ở Đêm 2.");
        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Guardian tự bảo vệ ở Đêm 2 thành công.");

        actionBridge.HandleAction(new NetworkActionEvent(1, 4, 2)); // Shaman Bad Charm WhiteHound
        Assert.IsTrue(actionBridge.LastActionSuccess);

        nightManager.ResolveNight();
        Assert.IsFalse(whiteHound.isAlive, "Bùa giết của Shaman hoạt động bình thường trên WhiteHound không được bảo vệ.");
        Assert.IsTrue(guardian.isAlive && shaman.isAlive);
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 3: Guardian can protect Shaman again; SerpentSpirit unlocked at Night 3
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 1, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Đêm 3 Bảo vệ được chọn lại Shaman.");

        bool serpentNight3 = roleManager.UseNightAbility(5, 0, out _);
        Assert.IsTrue(serpentNight3, "Xà Tinh phải hoạt động bình thường từ Đêm 3.");
    }
}
