using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// Verification suite (TC01-TC08) for the P04 protection-vs-elimination investigation:
/// - Ensures DeathResolver.Awake restores DeathCause.Poison even when scene YAML omitted it.
/// - Ensures NightManager.StartNight clears previous-night StatusEffectType.Protected and status.isProtected.
/// - Ensures blocked AttackEventIds are recorded distinctly via NightManager.IsAttackEventProtectedBlocked.
/// - Covers TC01-TC08 required scenarios cleanly.
/// </summary>
public class VillageGuardianDogSpiritProtectionTests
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
    private ThuongRoleDefinition dogSpiritDef;
    private ThuongRoleDefinition villagerDef;
    private ThuongRoleDefinition shamanDef;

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

    private static void InvokeLifecycle(object target, string methodName)
    {
        var m = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(m, $"Method {methodName} not found on {target.GetType().Name}");
        m.Invoke(target, null);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        var type = target.GetType();
        while (type != null)
        {
            var f = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null)
            {
                f.SetValue(target, value);
                return;
            }
            type = type.BaseType;
        }
        Assert.Fail($"Field {fieldName} not found on {target.GetType().Name}");
    }

    [SetUp]
    public void SetUp()
    {
        NetworkRoleActionBridge.ResetAllRoleActionBridgeData();
        NetworkRoleSync.ResetAllRoleSyncs();

        playerManager = CreateComponent<PlayerManager>("TestPlayerManager_Dog");
        PlayerManager.Instance = playerManager;
        playerManager.players.Clear();

        statusEffectSystem = CreateComponent<StatusEffectSystem>("TestStatusEffects_Dog");
        StatusEffectSystem.Instance = statusEffectSystem;

        deathResolver = CreateComponent<DeathResolver>("TestDeathResolver_Dog");
        DeathResolver.Instance = deathResolver;

        gameRoleManager = CreateComponent<GameRoleManager>("TestGameRoleManager_Dog");
        GameRoleManager.Instance = gameRoleManager;
        gameRoleManager.currentState = GameState.Night;
        gameRoleManager.currentPhase = GamePhase.Night;
        gameRoleManager.currentDay = 1;
        SetPrivateField(gameRoleManager, "started", true);

        nightManager = CreateComponent<NightManager>("TestNightManager_Dog");
        NightManager.Instance = nightManager;
        nightManager.ResetForNewMatch();

        roleManager = CreateComponent<RoleManager>("TestRoleManager_Dog");
        RoleManager.Instance = roleManager;
        roleManager.playerRoles = new Dictionary<int, BaseRole>();

        abilitySystem = CreateComponent<AbilitySystem>("TestAbilitySystem_Dog");
        AbilitySystem.Instance = abilitySystem;
        abilitySystem.phaseController = gameRoleManager;
        abilitySystem.nightSystem = nightManager;
        abilitySystem.SetMatchRunning(true);

        actionBridge = CreateComponent<NetworkRoleActionBridge>("TestActionBridge_Dog");

        guardianDef = CreateScriptable<ThuongRoleDefinition>();
        guardianDef.roleType = RoleType.VillageGuardian;
        guardianDef.faction = FactionType.Villager;
        ThuongOnlineGuardianAdapter.ConfigureDefinition(guardianDef);

        dogSpiritDef = CreateScriptable<ThuongRoleDefinition>();
        dogSpiritDef.roleType = RoleType.DogSpirit;
        dogSpiritDef.faction = FactionType.Monster;
        dogSpiritDef.abilityType = AbilityType.Kill;
        dogSpiritDef.usablePhase = GamePhase.Night;
        dogSpiritDef.sharedNightKill = true;

        villagerDef = CreateScriptable<ThuongRoleDefinition>();
        villagerDef.roleType = RoleType.Villager;
        villagerDef.faction = FactionType.Villager;
        villagerDef.useLegacyAbility = true;

        shamanDef = CreateScriptable<ThuongRoleDefinition>();
        shamanDef.roleType = RoleType.Shaman;
        shamanDef.faction = FactionType.Villager;
        shamanDef.useLegacyAbility = true;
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

    [Test]
    public void TC01_ProtectP04_DogSpiritAttacksP04_P04SurvivesAndAttackMarkedBlocked()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "P03_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        PlayerData p04 = AddPlayer(3, "P04_Target", RoleType.Villager, FactionType.Villager, villagerDef);

        nightManager.StartNight();

        Assert.IsTrue(roleManager.UseNightAbility(0, 3, out string fb), fb);
        Assert.IsTrue(nightManager.TryCastMonsterVote(playerManager.GetplayerByID(2), 3, 1, out string mFb), mFb);

        int attackEventId = nightManager.CurrentMonsterAttackEventId;
        Assert.Greater(attackEventId, 0);

        nightManager.ResolveNight();

        Assert.IsTrue(p04.isAlive, "P04 được bảo vệ bởi VillageGuardian phải sống sót khi DogSpirit tấn công.");
        Assert.IsTrue(nightManager.IsAttackEventProtectedBlocked(attackEventId),
            "Sự kiện tấn công bị chặn bởi bảo vệ phải được đánh dấu chính xác.");
    }

    [Test]
    public void TC02_UnprotectedP04_DogSpiritAttacksP04_P04EliminatedPerRules()
    {
        AddPlayer(0, "P01_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(1, "P02_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "P03_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        PlayerData p04 = AddPlayer(3, "P04_Target", RoleType.Villager, FactionType.Villager, villagerDef);

        nightManager.StartNight();
        Assert.IsTrue(nightManager.TryCastMonsterVote(playerManager.GetplayerByID(2), 3, 1, out string mFb), mFb);
        int attackEventId = nightManager.CurrentMonsterAttackEventId;

        nightManager.ResolveNight();

        Assert.IsFalse(p04.isAlive, "P04 không được bảo vệ bị DogSpirit tấn công phải bị loại.");
        Assert.AreEqual(DeathCause.Monster, p04.lastDeathCause);
        Assert.IsFalse(nightManager.IsAttackEventProtectedBlocked(attackEventId));
    }

    [Test]
    public void TC03_ProtectP04_ShamanBadCharmP04_SurvivesEvenAfterSceneDeserializationAwake()
    {
        // Simulate stale scene-deserialized DeathResolver missing DeathCause.Poison before Awake runs
        deathResolver.protectionBlocks = new List<DeathCause> { DeathCause.Monster, DeathCause.Killer, DeathCause.Ability };
        InvokeLifecycle(deathResolver, "Awake");
        Assert.IsTrue(deathResolver.protectionBlocks.Contains(DeathCause.Poison),
            "DeathResolver.Awake phải đảm bảo DeathCause.Poison luôn nằm trong protectionBlocks.");

        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "P03_Shaman", RoleType.Shaman, FactionType.Villager, shamanDef);
        PlayerData p04 = AddPlayer(3, "P04_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);

        nightManager.StartNight();

        Assert.IsTrue(roleManager.UseNightAbility(0, 3, out string gFb), gFb);
        actionBridge.HandleAction(new NetworkActionEvent(2, 3, 2)); // Shaman Bad Charm on P04
        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);

        nightManager.ResolveNight();

        Assert.IsTrue(p04.isAlive, "P04 (kể cả khi là DogSpirit) được VillageGuardian bảo vệ phải sống sót trước Bùa Giết của Shaman.");
    }

    [Test]
    public void TC04_ProtectP03_DogSpiritAttacksP04_OnlyP03ProtectedAndP04Dies()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        PlayerData p03 = AddPlayer(2, "P03_Protected", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData p04 = AddPlayer(3, "P04_Target", RoleType.Villager, FactionType.Villager, villagerDef);

        nightManager.StartNight();

        Assert.IsTrue(roleManager.UseNightAbility(0, 2, out _));
        Assert.IsTrue(nightManager.TryCastMonsterVote(playerManager.GetplayerByID(1), 3, 1, out _));

        nightManager.ResolveNight();

        Assert.IsTrue(p03.isAlive && p03.HasEffect(StatusEffectType.Protected), "Chỉ P03 được bảo vệ.");
        Assert.IsFalse(p04.isAlive, "P04 không được bảo vệ vẫn bị DogSpirit loại bình thường.");
    }

    [Test]
    public void TC05_PreviousNightProtection_DoesNotCarryOverToCurrentNight()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData dog = AddPlayer(2, "P03_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        PlayerData p04 = AddPlayer(3, "P04_Target", RoleType.Villager, FactionType.Villager, villagerDef);

        // Night 1: protect P04 with no attacks
        nightManager.StartNight();
        Assert.IsTrue(roleManager.UseNightAbility(0, 3, out _));
        nightManager.ResolveNight();
        Assert.IsTrue(p04.HasEffect(StatusEffectType.Protected));

        // Simulate transitioning directly to Night 2 even without Discussion phase tick
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);

        Assert.IsFalse(p04.HasEffect(StatusEffectType.Protected), "Bảo vệ đêm trước không được tồn tại sang Đêm 2.");
        Assert.IsFalse(p04.status.isProtected);

        // DogSpirit attacks P04 on Night 2 while Guardian protects P02
        Assert.IsTrue(roleManager.UseNightAbility(0, 1, out _));
        Assert.IsTrue(nightManager.TryCastMonsterVote(dog, 3, 2, out _));
        nightManager.ResolveNight();

        Assert.IsFalse(p04.isAlive, "Bảo vệ của Đêm 1 không được áp dụng nhầm cho Đêm 2.");
    }

    [Test]
    public void TC06_HostAndClient_SyncGuardianProtectionTargetAndHistoryCorrectly()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "P03", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData p04 = AddPlayer(3, "P04_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);

        var syncGo = new GameObject("ClientGuardianSync");
        createdObjects.Add(syncGo);
        var roleSync = syncGo.AddComponent<NetworkRoleSync>();
        roleSync.SetOwnerIdForTest(0);
        NetworkRoleSync.LocalInstance = roleSync;
        roleSync.SyncCurrentRole();

        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 3, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, actionBridge.LastActionMessage);

        Assert.AreEqual(3, roleSync.LastProtectedTargetId);
        Assert.AreEqual(1, roleSync.LastProtectedNight);
        Assert.AreEqual(3, NetworkRoleActionBridge.GetGuardianProtectionHistory(0).targetId);
        Assert.AreEqual(3, roleSync.GetBlockedConsecutiveTargetId(2),
            "Client sau khi đồng bộ phải biết P04 bị khóa chọn lại ở Đêm 2.");
        Assert.IsTrue(p04.isAlive);
    }

    [Test]
    public void TC07_TwoIndependentDamageSources_ResolveEachEventIndependently()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        PlayerData wh = AddPlayer(1, "P02_WhiteHound", RoleType.WhiteHound, FactionType.Monster, null);
        wh.isWhiteHoundAwakened = true;
        PlayerData p03 = AddPlayer(2, "P03_Villager", RoleType.Villager, FactionType.Villager, villagerDef);
        PlayerData p04 = AddPlayer(3, "P04_ShamanTarget", RoleType.Villager, FactionType.Villager, villagerDef);

        // Scenario A: Monster/WhiteHound hits P04 (protected) AND hits P03 (unprotected) -> P04 survives, P03 dies
        nightManager.StartNight();
        Assert.IsTrue(roleManager.UseNightAbility(0, 3, out _));
        Assert.IsTrue(nightManager.TrySubmitWhiteHoundAttack(wh, 3, out _));
        int whEvtId = nightManager.GetWhiteHoundAttackEventId(wh.playerID);

        var dog = AddPlayer(4, "P05_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        Assert.IsTrue(nightManager.TryCastMonsterVote(dog, 2, 1, out _));
        int monsterEvtId = nightManager.CurrentMonsterAttackEventId;

        nightManager.ResolveNight();

        Assert.IsTrue(p04.isAlive, "P04 được bảo vệ phải chặn đúng sự kiện WhiteHound.");
        Assert.IsTrue(nightManager.IsAttackEventProtectedBlocked(whEvtId));
        Assert.IsFalse(p03.isAlive, "Sự kiện tấn công độc lập nhắm vào P03 không được bị hủy nhầm.");
        Assert.IsFalse(nightManager.IsAttackEventProtectedBlocked(monsterEvtId));

        // Scenario B: Single protection layer blocks first hit cleanly, second independent lethal source on same target still resolves per DeathResolver rules
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);

        Assert.IsTrue(roleManager.UseNightAbility(0, 0, out _)); // protect self P01 (P04 is valid too since not protected by Night 2)
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        Assert.IsTrue(roleManager.UseNightAbility(0, 3, out _)); // Night 3 re-protect P04
        Assert.IsTrue(nightManager.TryCastMonsterVote(dog, 3, 3, out _)); // First attack: Monster
        Assert.IsTrue(nightManager.TrySubmitWhiteHoundAttack(wh, 3, out _)); // Second independent attack: WhiteHound
        nightManager.ResolveNight();
        Assert.IsFalse(p04.isAlive, "Với 1 lớp bảo vệ (consumeProtectionOnBlock = true), đòn 1 bị chặn và đòn độc lập thứ 2 xử lý đúng luật.");
    }

    [Test]
    public void TC08_ConsecutiveNightRule_BlocksSameTargetAndSelfOnNight2_AllowsNight3()
    {
        AddPlayer(0, "P01_Guardian", RoleType.VillageGuardian, FactionType.Villager, guardianDef);
        AddPlayer(1, "P02", RoleType.Villager, FactionType.Villager, villagerDef);
        AddPlayer(2, "P03_DogSpirit", RoleType.DogSpirit, FactionType.Monster, dogSpiritDef);
        AddPlayer(3, "P04", RoleType.Villager, FactionType.Villager, villagerDef);

        // Night 1: Guardian protects self (0)
        nightManager.StartNight();
        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 2: self blocked, switch to P04 (3)
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Không được tự bảo vệ 2 đêm liên tiếp.");

        actionBridge.HandleAction(new NetworkActionEvent(0, 3, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess);
        nightManager.ResolveNight();
        statusEffectSystem.ProcessPhaseStart(GamePhase.Discussion, playerManager.players);

        // Night 3: P04 (3) blocked, self (0) allowed again
        nightManager.StartNight();
        abilitySystem.BeginPhase(GamePhase.Night);
        actionBridge.HandleAction(new NetworkActionEvent(0, 3, 0));
        Assert.IsFalse(actionBridge.LastActionSuccess, "Không được bảo vệ lại P04 2 đêm liên tiếp.");

        actionBridge.HandleAction(new NetworkActionEvent(0, 0, 0));
        Assert.IsTrue(actionBridge.LastActionSuccess, "Đêm 3 được tự bảo vệ trở lại sau khi Đêm 2 đổi sang P04.");
    }
}
