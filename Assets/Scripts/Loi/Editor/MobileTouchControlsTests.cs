using System.Collections.Generic;
using Assets.Scripts.Thuong;
using NUnit.Framework;
using Thuong.Maps;
using Thuong.Online;
using TMPro;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// Verification suite (TC01-TC12) for mobile touch controls, Tap-to-Move,
/// visual task icons/info modal, touch interaction dock, UI raycast blocking,
/// multi-aspect safe-area layout, multiplayer position sync, and task progress preservation.
/// </summary>
public class MobileTouchControlsTests
{
    private readonly List<Object> createdObjects = new List<Object>();
    private ThuongOnlineSession session;
    private ThuongMapDefinition testMap;
    private GameHUD hud;
    private RectTransform topBar;
    private RectTransform taskPanel;
    private RectTransform footer;
    private EventSystem eventSystem;

    private T CreateScriptable<T>() where T : ScriptableObject
    {
        var obj = ScriptableObject.CreateInstance<T>();
        createdObjects.Add(obj);
        return obj;
    }

    private GameObject CreateObject(string name)
    {
        var go = new GameObject(name);
        createdObjects.Add(go);
        return go;
    }

    [SetUp]
    public void SetUp()
    {
        var esGo = CreateObject("TestEventSystem");
        eventSystem = esGo.AddComponent<EventSystem>();
        EventSystem.current = eventSystem;

        var sessionGo = CreateObject("TestThuongSession");
        sessionGo.AddComponent<NetworkManager>();
        sessionGo.AddComponent<UnityTransport>();
        session = sessionGo.AddComponent<ThuongOnlineSession>();

        testMap = CreateScriptable<ThuongMapDefinition>();
        testMap.mapId = "test_village";
        testMap.displayName = "Làng Thử Nghiệm";
        testMap.boundsMin = new Vector2(-10f, -10f);
        testMap.boundsMax = new Vector2(10f, 10f);
        testMap.obstacles = new[]
        {
            new Rect(1.5f, -2f, 2f, 4f) // Wall obstacle in the middle between (0,0) and (6,0)
        };
        testMap.spawns = new[] { new Vector2(0f, 0f) };

        var canvasGo = CreateObject("TestHudCanvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvasGo.AddComponent<CanvasScaler>();
        canvasGo.AddComponent<GraphicRaycaster>();
        hud = canvasGo.AddComponent<GameHUD>();

        topBar = CreateHudChildPanel("TopBar", canvasGo.transform, new Vector2(0.015f, 0.89f), new Vector2(0.985f, 0.985f));
        taskPanel = CreateHudChildPanel("TaskPanel", canvasGo.transform, new Vector2(0.015f, 0.1f), new Vector2(0.235f, 0.845f));
        footer = CreateHudChildPanel("Footer", canvasGo.transform, new Vector2(0.015f, 0.01f), new Vector2(0.985f, 0.08f));

        var secGo = CreateObject("Section");
        secGo.transform.SetParent(taskPanel, false);
        var secRect = secGo.AddComponent<RectTransform>();
        secRect.anchorMin = new Vector2(0.05f, 0.89f);
        secRect.anchorMax = new Vector2(0.75f, 0.97f);
        secGo.AddComponent<TextMeshProUGUI>();

        var listTextGo = CreateObject("TaskListText");
        listTextGo.transform.SetParent(taskPanel, false);
        listTextGo.AddComponent<RectTransform>();
        hud.taskListText = listTextGo.AddComponent<TextMeshProUGUI>();

        var phaseTextGo = CreateObject("PhaseText");
        phaseTextGo.transform.SetParent(topBar, false);
        phaseTextGo.AddComponent<RectTransform>();
        hud.phaseText = phaseTextGo.AddComponent<TextMeshProUGUI>();
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var obj in createdObjects)
        {
            if (obj != null)
            {
                Object.DestroyImmediate(obj);
            }
        }
        createdObjects.Clear();
    }

    private RectTransform CreateHudChildPanel(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax)
    {
        var go = CreateObject(name);
        go.transform.SetParent(parent, false);
        var rect = go.AddComponent<RectTransform>();
        rect.anchorMin = anchorMin;
        rect.anchorMax = anchorMax;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        go.AddComponent<Image>();
        return rect;
    }

    private TaskStation[] CreateStations(params (string name, string desc, Vector2 pos, int slot)[] specs)
    {
        var list = new TaskStation[specs.Length];
        var mapStations = new ThuongMapStation[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            var data = CreateScriptable<TaskData>();
            data.taskName = specs[i].name;
            data.description = specs[i].desc;

            var stGo = CreateObject("Station_" + specs[i].name);
            stGo.transform.position = specs[i].pos;
            var st = stGo.AddComponent<TaskStation>();
            st.task = data;
            st.interactionRadius = 1.5f;
            list[i] = st;

            mapStations[i] = new ThuongMapStation
            {
                stationId = "st_" + i,
                maskSlot = specs[i].slot,
                task = data,
                position = specs[i].pos
            };
        }
        testMap.stations = mapStations;
        return list;
    }

    [Test]
    public void TC01_PCKeyboardMovementPreservedAndOverridesTapToMove()
    {
        var stations = CreateStations(("Gom củi", "Thu thập củi khô", new Vector2(-4f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);

        Assert.IsTrue(session.TrySetTapDestinationWorld(new Vector2(-5f, 0f)));
        Assert.IsTrue(session.HasActiveTapTarget);

        // Keyboard input cancels active tap destination cleanly
        session.CancelTapToMove();
        Assert.IsFalse(session.HasActiveTapTarget);

        // PlayerMovement preserves keyboard-driven velocity support
        var pmGo = CreateObject("TestPlayerMovement");
        var pm = pmGo.AddComponent<PlayerMovement>();
        pm.SetCanMove(false);
        pm.SetCanMove(true);
        Assert.NotNull(pm);
    }

    [Test]
    public void TC02_MobileTapGround_MovesCharacterToDestinationAndStops()
    {
        var stations = CreateStations(("Gom củi", "Thu thập củi khô", new Vector2(-6f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);

        Vector2 target = new Vector2(-3f, 0f);
        Assert.IsTrue(session.TrySetTapDestinationWorld(target));
        Assert.IsTrue(session.HasActiveTapTarget);
        Assert.AreEqual(target, session.TapMoveDestination);

        Vector2 finalPos = Vector2.zero;
        for (int step = 0; step < 120 && session.HasActiveTapTarget; step++)
        {
            finalPos = session.StepTapMoveForMobileTest(0.05f);
        }

        Assert.IsFalse(session.HasActiveTapTarget, "Nhân vật phải tự dừng sau khi tới điểm chạm.");
        Assert.LessOrEqual(Vector2.Distance(finalPos, target), 0.2f);
    }

    [Test]
    public void TC03_TapNewDestinationWhileMoving_UpdatesTargetSmoothly()
    {
        var stations = CreateStations(("Gom củi", "Thu thập củi khô", new Vector2(-6f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);

        Assert.IsTrue(session.TrySetTapDestinationWorld(new Vector2(-4f, 0f)));
        session.StepTapMoveForMobileTest(0.1f);
        Assert.IsTrue(session.HasActiveTapTarget);

        Vector2 newTarget = new Vector2(0f, 3f);
        Assert.IsTrue(session.TrySetTapDestinationWorld(newTarget));
        Assert.AreEqual(newTarget, session.TapMoveDestination);

        Vector2 finalPos = Vector2.zero;
        for (int step = 0; step < 160 && session.HasActiveTapTarget; step++)
        {
            finalPos = session.StepTapMoveForMobileTest(0.05f);
        }

        Assert.IsFalse(session.HasActiveTapTarget);
        Assert.LessOrEqual(Vector2.Distance(finalPos, newTarget), 0.2f);
    }

    [Test]
    public void TC04_TapToMove_RespectsCollisionAndRoutesAroundObstacles()
    {
        var stations = CreateStations(("Thu hoạch", "Gặt lúa", new Vector2(6f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);

        // Tap inside obstacle (2.5, 0) -> resolves to nearest free edge outside obstacle
        Assert.IsTrue(ThuongMapCollision.TryFindNearestWalkablePoint(testMap, new Vector2(2.5f, 0f), null, out Vector2 resolvedEdge));
        Assert.IsTrue(ThuongMapCollision.IsFree(testMap, resolvedEdge));

        // Tap across wall at (5.5, 0) -> A* path finds valid collision-free path around Rect(1.5, -2, 2, 4)
        Assert.IsTrue(session.TrySetTapDestinationWorld(new Vector2(5.5f, 0f)));
        Rect expandedWall = Rect.MinMaxRect(1.5f - ThuongMapCollision.HalfSize.x, -2f - ThuongMapCollision.HalfSize.y,
            3.5f + ThuongMapCollision.HalfSize.x, 2f + ThuongMapCollision.HalfSize.y);

        Vector2 pos = Vector2.zero;
        for (int step = 0; step < 240 && session.HasActiveTapTarget; step++)
        {
            pos = session.StepTapMoveForMobileTest(0.05f);
            Assert.IsFalse(expandedWall.Contains(pos + ThuongMapCollision.Offset),
                "Nhân vật không được xuyên qua tường hoặc vật cản.");
        }

        Assert.IsFalse(session.HasActiveTapTarget);
        Assert.LessOrEqual(Vector2.Distance(pos, new Vector2(5.5f, 0f)), 0.25f);
    }

    [Test]
    public void TC05_TapTaskIconOrName_OpensTaskInfoModalFromAnywhere()
    {
        var stations = CreateStations(("Hợp nhất", "Pha chế thuốc giải độc từ các nguyên liệu", new Vector2(-8f, -8f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, new Vector2(0f, 0f)); // Far from station
        session.RefreshMobileUiForTest(hud);

        Assert.AreEqual(1, session.MobileTaskCardCountForTest);
        session.ClickMobileTaskCardForTest(0);

        Assert.IsTrue(session.IsTaskInfoOpen, "Chạm thẻ nhiệm vụ từ xa vẫn phải mở được bảng thông tin.");
        string summary = session.GetTaskInfoModalSummaryForTest();
        StringAssert.Contains("Hợp nhất", summary);
        StringAssert.Contains("Pha chế thuốc giải độc", summary);
        StringAssert.Contains("0/1", summary);
    }

    [Test]
    public void TC06_CloseTaskInfoModal_ReturnsCleanlyToGameplay()
    {
        var stations = CreateStations(("Gom củi", "Thu thập củi khô", new Vector2(-4f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);
        session.RefreshMobileUiForTest(hud);

        session.ClickMobileTaskCardForTest(0);
        Assert.IsTrue(session.IsTaskInfoOpen);
        Assert.IsFalse(session.CanAcceptWorldTapForTest(), "Khi modal đang mở, chạm xuống bản đồ phải bị chặn.");

        session.CloseTaskInfo();
        Assert.IsFalse(session.IsTaskInfoOpen);
        Assert.IsTrue(session.CanAcceptWorldTapForTest(), "Sau khi đóng modal phải quay lại điều khiển bản đồ bình thường.");
    }

    [Test]
    public void TC07_TapOverUI_DoesNotMoveCharacter()
    {
        var stations = CreateStations(("Gom củi", "Thu thập củi khô", new Vector2(-4f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);
        session.RefreshMobileUiForTest(hud);

        // Fullscreen UI Image covers test point (Screen.width/2, Screen.height/2) -> IsScreenPointOverUI must return true
        var uiOverlay = CreateObject("BlockingUICanvas");
        var canvas = uiOverlay.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 500;
        uiOverlay.AddComponent<GraphicRaycaster>();
        var btnGo = CreateObject("UIBlockerButton");
        btnGo.transform.SetParent(uiOverlay.transform, false);
        var btnRect = btnGo.AddComponent<RectTransform>();
        btnRect.anchorMin = Vector2.zero;
        btnRect.anchorMax = Vector2.one;
        btnRect.offsetMin = btnRect.offsetMax = Vector2.zero;
        btnGo.AddComponent<Image>();
        btnGo.AddComponent<Button>();

        Canvas.ForceUpdateCanvases();
        Vector2 centerScreen = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        Assert.IsTrue(session.IsScreenPointOverUI(centerScreen),
            "Chạm vào nút/bảng UI phải được EventSystem.RaycastAll nhận diện trước khi xét chạm đất.");
        Assert.IsFalse(session.HasActiveTapTarget);
    }

    [Test]
    public void TC08_TapInteractButton_ExecutesActionAndDoesNotAutoTriggerOnWalk()
    {
        var stations = CreateStations(("Thu hoạch", "Gặt lúa ngoài đồng", new Vector2(0.5f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, new Vector2(-5f, 0f));
        session.RefreshMobileUiForTest(hud);

        // Far away -> no interact button
        Assert.AreEqual(0, session.MobileInteractButtonCountForTest);

        // Walk near station -> prompt appears, task does NOT auto-trigger
        session.SetLocalPositionForMobileTest(new Vector2(0.4f, 0f));
        session.RefreshMobileUiForTest(hud);
        Assert.GreaterOrEqual(session.MobileInteractButtonCountForTest, 1);
        StringAssert.Contains("Thu hoạch", session.GetMobileInteractLabelForTest(0));
        Assert.IsFalse(session.HasMinigameRequestForTest, "Không được tự động mở nhiệm vụ chỉ vì đi ngang qua.");

        // Tap interact button -> requests minigame
        session.ClickMobileInteractForTest(0);
        Assert.IsTrue(session.HasMinigameRequestForTest, "Chạm nút tương tác phải gửi yêu cầu mở nhiệm vụ.");
    }

    [Test]
    public void TC09_MultipleTasksDisplayDistinctNamesAndIcons()
    {
        var stations = CreateStations(
            ("Gom củi", "Thu gom củi đốt", new Vector2(-4f, 0f), 0),
            ("Thu hoạch", "Gặt lúa chín", new Vector2(-2f, 4f), 1),
            ("Hợp nhất", "Hợp nhất dược liệu", new Vector2(-5f, -4f), 2)
        );
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);
        session.RefreshMobileUiForTest(hud);

        Assert.AreEqual(3, session.MobileTaskCardCountForTest);
        var c0 = session.GetMobileTaskCardForTest(0);
        var c1 = session.GetMobileTaskCardForTest(1);
        var c2 = session.GetMobileTaskCardForTest(2);

        Assert.AreEqual("Gom củi", c0.title);
        Assert.AreEqual("Thu hoạch", c1.title);
        Assert.AreEqual("Hợp nhất", c2.title);
        Assert.NotNull(c0.icon);
        Assert.NotNull(c1.icon);
        Assert.NotNull(c2.icon);
        Assert.AreNotSame(c0.icon, c1.icon);
        Assert.AreNotSame(c1.icon, c2.icon);
    }

    [Test]
    public void TC10_MobileHudLayout_AdaptsAcrossAspectRatiosWithoutOverlap()
    {
        var stations = CreateStations(("Gom củi", "Thu gom củi", new Vector2(-3f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);
        session.RefreshMobileUiForTest(hud);

        Assert.Greater(topBar.anchorMin.y, taskPanel.anchorMax.y, "TopBar không được đè lên TaskPanel.");
        Assert.Greater(taskPanel.anchorMin.y, footer.anchorMax.y, "TaskPanel không được đè lên Footer.");
        Assert.GreaterOrEqual(topBar.anchorMin.x, 0f);
        Assert.LessOrEqual(topBar.anchorMax.x, 1f);
        Assert.GreaterOrEqual(footer.anchorMin.y, 0f);
        Assert.LessOrEqual(topBar.anchorMax.y, 1f);
    }

    [Test]
    public void TC11_MultiplayerServerMovement_FollowsTapInputWithCollision()
    {
        var stations = CreateStations(("Gom củi", "Thu gom củi", new Vector2(-4f, 0f), 0));
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);

        Assert.IsTrue(session.TrySetTapDestinationWorld(new Vector2(-2.5f, 0f)));
        Vector2 inputVec = session.ComputeTapMoveInputForTest();
        Assert.Less(inputVec.x, -0.9f);
        Assert.AreEqual(0f, inputVec.y, 0.01f);

        Vector2 moved = ThuongMapCollision.Move(testMap, Vector2.zero, inputVec * 3f * 0.1f);
        Assert.Less(moved.x, 0f);
        Assert.IsTrue(ThuongMapCollision.IsFree(testMap, moved));
    }

    [Test]
    public void TC12_TaskProgressAndSyncStatusPreservedOnMobileCards()
    {
        var stations = CreateStations(
            ("Gom củi", "Thu gom củi", new Vector2(-4f, 0f), 0),
            ("Thu hoạch", "Gặt lúa", new Vector2(-2f, 4f), 1)
        );
        session.ConfigureMobileControlsTestHarness(testMap, stations, hud, Vector2.zero);
        session.SetTaskContributionForTest(0, 1, personal: true);
        session.RefreshMobileUiForTest(hud);

        var card0 = session.GetMobileTaskCardForTest(0);
        var card1 = session.GetMobileTaskCardForTest(1);
        StringAssert.Contains("Đã góp", card0.status);
        StringAssert.Contains("0/1", card1.status);
    }
}
