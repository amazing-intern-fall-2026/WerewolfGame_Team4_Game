using System;
using System.Collections.Generic;
using System.Linq;
using Thuong.Emotes;
using Thuong.Maps;
using Thuong.Minigames;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Thuong.Online
{
    public sealed partial class ThuongOnlineSession
    {
        private readonly struct TouchInteractAction
        {
            public readonly string Key;
            public readonly string Label;
            public readonly Sprite Icon;
            public readonly Color32 Accent;
            public readonly Action Execute;

            public TouchInteractAction(string key, string label, Sprite icon, Color32 accent, Action execute)
            {
                Key = key;
                Label = label;
                Icon = icon;
                Accent = accent;
                Execute = execute;
            }
        }

        private sealed class MobileTaskCardView
        {
            public GameObject Root;
            public Button Button;
            public Image Background;
            public Image Icon;
            public TMP_Text Title;
            public TMP_Text Status;
            public int Slot;
        }

        private sealed class MobileInteractButtonView
        {
            public GameObject Root;
            public Button Button;
            public Image Background;
            public Image Icon;
            public TMP_Text Label;
            public Action OnClick;
        }

        private const float TapArrivalThreshold = 0.11f;
        private const float TapWaypointThreshold = 0.16f;
        private const float TapStuckTimeout = 0.55f;

        private readonly List<Vector2> tapMoveWaypoints = new();
        private readonly List<RaycastResult> uiRaycastBuffer = new();
        private readonly List<TouchInteractAction> nearbyTouchActions = new();
        private readonly List<MobileTaskCardView> mobileTaskCards = new();
        private readonly List<MobileInteractButtonView> mobileInteractButtons = new();
        private readonly Dictionary<ThuongMinigameKind, Sprite> mobileKindIcons = new();
        private readonly List<Texture2D> mobileGeneratedTextures = new();
        private readonly List<Sprite> mobileGeneratedSprites = new();

        private ThuongMapNavigation tapMoveNavigation;
        private ThuongMapDefinition tapMoveNavMap;
        private int tapMoveWaypointIndex;
        private Vector2 tapMoveDestination;
        private bool tapMoveActive;
        private Vector2 tapStuckOrigin;
        private float tapStuckTimer;

        private GameObject tapMarkerObject;
        private SpriteRenderer tapMarkerRenderer;
        private Sprite tapMarkerSprite;

        private Canvas mobileControlsCanvas;
        private RectTransform mobileSafeRoot;
        private RectTransform mobileInteractDock;
        private Button mobileMapButton;
        private Button mobileEmoteButton;
        private Button mobileTasksToggleButton;
        private TMP_Text mobileTasksToggleLabel;

        private RectTransform mobileTaskListRoot;
        private RectTransform mobileTaskListContent;
        private GameObject taskInfoModalRoot;
        private Image taskInfoIcon;
        private TMP_Text taskInfoTitle;
        private TMP_Text taskInfoBody;
        private TMP_Text taskInfoInstructions;
        private TMP_Text taskInfoProgress;
        private Button taskInfoGuideButton;
        private int taskInfoSlot = -1;
        private bool mobileTasksCollapsed;
        private Rect lastAppliedSafeArea;
        private Vector2Int lastAppliedScreenSize;
        private bool mobileHudSafeBaselineCaptured;
        private readonly Dictionary<RectTransform, (Vector2 min, Vector2 max)> baselineHudAnchors = new();

        private Sprite iconChopWood, iconHarvest, iconEggs, iconPotion, iconDefender, iconTrapsweeper;
        private Sprite iconInteract, iconCorpse, iconAbility, iconBell, iconMap, iconEmote;

        public bool HasActiveTapTarget => tapMoveActive;
        public Vector2 TapMoveDestination => tapMoveDestination;
        public bool IsTaskInfoOpen => taskInfoModalRoot != null && taskInfoModalRoot.activeSelf;

        private static bool IsMobileTouchPreferred =>
            Application.isMobilePlatform || Touchscreen.current != null;

        private bool IsMovablePhaseLocally =>
            visibleState == GameState.Day ||
            (roomRules.mode == ThuongMatchMode.RealtimeProximity &&
             visibleState == GameState.Night && visiblePhase == GamePhase.Night);

        private bool CanAcceptWorldTap()
        {
            return connected && matchStarted && matchResult == null && localMapReady && SelectedMap != null &&
                   IsMovablePhaseLocally && LocalPlayerAlive && !IsPlayingTask && !NotebookIsOpen &&
                   !TutorialIsOpen && !VillagePanelOpen && !InteractionMenuOpen && !IsTaskInfoOpen &&
                   !RoleAbilityUI.IsAnyWindowOpen &&
                   !(worldCamera != null && worldCamera.overview) &&
                   !PlayerEmoteWheelUI.IsOpenFor(this) &&
                   NetworkChatUI.Instance?.IsInputFocused != true &&
                   NetworkChatUI.Instance?.IsOpen != true;
        }

        private void ProcessTapToMoveInput()
        {
            UpdateTapMarkerVisual();

            if (!CanAcceptWorldTap())
            {
                if (tapMoveActive && (!IsMovablePhaseLocally || !LocalPlayerAlive || IsPlayingTask || visibleState == GameState.GameOver))
                {
                    CancelTapToMove();
                }
                return;
            }

            if (Touchscreen.current != null)
            {
                var touch = Touchscreen.current.primaryTouch;
                if (touch.press.wasPressedThisFrame)
                {
                    Vector2 touchScreenPos = touch.position.ReadValue();
                    int touchId = touch.touchId.ReadValue();
                    if (!IsScreenPointOverUI(touchScreenPos, touchId))
                    {
                        TryHandleWorldTapAtScreenPosition(touchScreenPos);
                    }
                    return;
                }
            }

            if (Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
            {
                bool touchHeld = Touchscreen.current != null && Touchscreen.current.primaryTouch.press.isPressed;
                if (!touchHeld)
                {
                    Vector2 mouseScreenPos = Mouse.current.position.ReadValue();
                    if (!IsScreenPointOverUI(mouseScreenPos, -1))
                    {
                        TryHandleWorldTapAtScreenPosition(mouseScreenPos);
                    }
                }
            }
        }

        public bool IsScreenPointOverUI(Vector2 screenPosition, int pointerId = -1)
        {
            EventSystem eventSystem = EventSystem.current;
            if (eventSystem == null)
            {
                return false;
            }

            if (pointerId >= 0 && eventSystem.IsPointerOverGameObject(pointerId))
            {
                return true;
            }
            if (eventSystem.IsPointerOverGameObject())
            {
                return true;
            }

            uiRaycastBuffer.Clear();
            var pointerData = new PointerEventData(eventSystem)
            {
                position = screenPosition
            };
            eventSystem.RaycastAll(pointerData, uiRaycastBuffer);
            for (int i = 0; i < uiRaycastBuffer.Count; i++)
            {
                if (uiRaycastBuffer[i].gameObject != null)
                {
                    return true;
                }
            }
            return false;
        }

        public bool TryHandleWorldTapAtScreenPosition(Vector2 screenPosition)
        {
            if (!CanAcceptWorldTap())
            {
                return false;
            }

            Camera cam = worldCamera != null ? worldCamera.GetComponent<Camera>() : Camera.main;
            if (cam == null || !cam.pixelRect.Contains(screenPosition))
            {
                return false;
            }

            Vector3 worldPoint = cam.ScreenToWorldPoint(new Vector3(screenPosition.x, screenPosition.y, Mathf.Abs(cam.transform.position.z)));
            return TrySetTapDestinationWorld(new Vector2(worldPoint.x, worldPoint.y));
        }

        public bool TrySetTapDestinationWorld(Vector2 desiredWorld)
        {
            if (SelectedMap == null || !float.IsFinite(desiredWorld.x) || !float.IsFinite(desiredWorld.y))
            {
                return false;
            }

            if (!TryGetLocalAvatarPosition(out Vector2 currentPos))
            {
                return false;
            }

            if (!ThuongMapCollision.TryFindNearestWalkablePoint(SelectedMap, desiredWorld, VillageBarrier, out Vector2 resolvedTarget))
            {
                return false;
            }

            tapMoveWaypoints.Clear();
            if (ThuongMapCollision.HasLine(SelectedMap, currentPos, resolvedTarget, VillageBarrier))
            {
                tapMoveWaypoints.Add(resolvedTarget);
            }
            else
            {
                if (tapMoveNavMap != SelectedMap || tapMoveNavigation == null)
                {
                    tapMoveNavMap = SelectedMap;
                    tapMoveNavigation = new ThuongMapNavigation(SelectedMap);
                }

                if (tapMoveNavigation.TryPath(currentPos, resolvedTarget, out List<Vector2> path) && path.Count > 1)
                {
                    for (int i = 1; i < path.Count; i++)
                    {
                        tapMoveWaypoints.Add(path[i]);
                    }
                }
                else
                {
                    // Fall back to direct target so ThuongMapCollision.Move slides along valid bounds cleanly without passing through obstacles.
                    tapMoveWaypoints.Add(resolvedTarget);
                }
            }

            tapMoveWaypointIndex = 0;
            tapMoveDestination = resolvedTarget;
            tapMoveActive = tapMoveWaypoints.Count > 0;
            tapStuckOrigin = currentPos;
            tapStuckTimer = 0f;
            UpdateTapMarkerVisual();
            return tapMoveActive;
        }

        public void CancelTapToMove()
        {
            tapMoveActive = false;
            tapMoveWaypoints.Clear();
            tapMoveWaypointIndex = 0;
            tapStuckTimer = 0f;
            if (tapMarkerObject != null)
            {
                tapMarkerObject.SetActive(false);
            }
        }

        private bool TryGetLocalAvatarPosition(out Vector2 position)
        {
            if (avatars.TryGetValue(localPlayerId, out ThuongOnlineAvatar avatar) && avatar.Root != null)
            {
                position = avatar.Root.transform.position;
                return true;
            }

            for (int i = 0; i < publicPlayers.Count; i++)
            {
                if (publicPlayers[i].PlayerId == localPlayerId)
                {
                    position = publicPlayers[i].Position;
                    return true;
                }
            }

            position = Vector2.zero;
            return false;
        }

        private Vector2 ComputeTapMoveInput()
        {
            if (!tapMoveActive || tapMoveWaypointIndex >= tapMoveWaypoints.Count)
            {
                CancelTapToMove();
                return Vector2.zero;
            }

            if (!CanAcceptWorldTap() || !TryGetLocalAvatarPosition(out Vector2 currentPos))
            {
                CancelTapToMove();
                return Vector2.zero;
            }

            if ((currentPos - tapStuckOrigin).sqrMagnitude >= 0.0009f)
            {
                tapStuckOrigin = currentPos;
                tapStuckTimer = 0f;
            }
            else
            {
                tapStuckTimer += Time.unscaledDeltaTime;
                if (tapStuckTimer >= TapStuckTimeout)
                {
                    CancelTapToMove();
                    return Vector2.zero;
                }
            }

            while (tapMoveWaypointIndex < tapMoveWaypoints.Count)
            {
                Vector2 waypoint = tapMoveWaypoints[tapMoveWaypointIndex];
                bool isFinal = tapMoveWaypointIndex == tapMoveWaypoints.Count - 1;
                float threshold = isFinal ? TapArrivalThreshold : TapWaypointThreshold;
                Vector2 delta = waypoint - currentPos;
                float distance = delta.magnitude;

                if (distance <= threshold)
                {
                    tapMoveWaypointIndex++;
                    if (tapMoveWaypointIndex >= tapMoveWaypoints.Count)
                    {
                        CancelTapToMove();
                        return Vector2.zero;
                    }
                    continue;
                }

                float scale = isFinal && distance < 0.35f ? Mathf.Clamp(distance / 0.35f, 0.35f, 1f) : 1f;
                return delta / distance * scale;
            }

            CancelTapToMove();
            return Vector2.zero;
        }

        private void UpdateTapMarkerVisual()
        {
            if (!tapMoveActive || !matchStarted || visibleState == GameState.GameOver)
            {
                if (tapMarkerObject != null) tapMarkerObject.SetActive(false);
                return;
            }

            if (tapMarkerObject == null)
            {
                EnsureMobileIconsCreated();
                tapMarkerObject = new GameObject("Tap move marker", typeof(SpriteRenderer));
                tapMarkerRenderer = tapMarkerObject.GetComponent<SpriteRenderer>();
                tapMarkerRenderer.sprite = tapMarkerSprite;
                tapMarkerRenderer.sortingOrder = 95;
            }

            tapMarkerObject.SetActive(true);
            tapMarkerObject.transform.position = new Vector3(tapMoveDestination.x, tapMoveDestination.y + 0.06f, 0f);
            float pulse = 0.85f + 0.15f * Mathf.Sin(Time.unscaledTime * 7f);
            tapMarkerObject.transform.localScale = Vector3.one * (0.65f * pulse);
            tapMarkerRenderer.color = new Color(0.48f, 0.94f, 0.78f, 0.88f);
        }

        private void EnsureMobileControlsUi(GameHUD hud)
        {
            EnsureMobileIconsCreated();

            if (mobileControlsCanvas == null && hud != null)
            {
                var root = new GameObject("Mobile touch controls", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
                root.transform.SetParent(transform, false);
                mobileControlsCanvas = root.GetComponent<Canvas>();
                mobileControlsCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                mobileControlsCanvas.sortingOrder = 1810;
                var scaler = root.GetComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1280, 720);
                scaler.matchWidthOrHeight = 0.5f;

                mobileSafeRoot = new GameObject("Mobile safe area", typeof(RectTransform)).GetComponent<RectTransform>();
                mobileSafeRoot.SetParent(root.transform, false);
                ApplySafeAreaToRect(mobileSafeRoot);

                var dock = new GameObject("Interact dock", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
                mobileInteractDock = dock.GetComponent<RectTransform>();
                mobileInteractDock.SetParent(mobileSafeRoot, false);
                mobileInteractDock.anchorMin = mobileInteractDock.anchorMax = mobileInteractDock.pivot = new Vector2(1f, 0f);
                // Sits cleanly above Village toggle (y<=148) and below Minimap (y>=374).
                mobileInteractDock.anchoredPosition = new Vector2(-18f, 158f);
                mobileInteractDock.sizeDelta = new Vector2(240f, 0f);
                var vlg = dock.GetComponent<VerticalLayoutGroup>();
                vlg.spacing = 8f;
                vlg.childAlignment = TextAnchor.LowerRight;
                vlg.childControlWidth = true;
                vlg.childControlHeight = false;
                vlg.childForceExpandWidth = true;
                vlg.childForceExpandHeight = false;
                vlg.reverseArrangement = true;
                dock.GetComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

                // Emote button (touch equivalent of Emote key) cleanly docked beside MIC/LOA (x=76..170)
                mobileEmoteButton = CreateMobileIconDockButton(hud, "MobileEmoteButton", mobileSafeRoot,
                    new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f),
                    new Vector2(174f, 4f), new Vector2(104f, 42f), "BIỂU CẢM", iconEmote,
                    new Color32(62, 54, 41, 245), () => PlayerEmoteWheelUI.ToggleFor(this));

                // Map button (touch equivalent of Tab) cleanly docked beside BIỂU CẢM
                mobileMapButton = CreateMobileIconDockButton(hud, "MobileMapButton", mobileSafeRoot,
                    new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f),
                    new Vector2(282f, 4f), new Vector2(104f, 42f), "BẢN ĐỒ", iconMap,
                    new Color32(43, 74, 83, 245), ToggleFullMapByTouch);
            }

            if (mobileTaskListRoot == null && hud != null)
            {
                BuildMobileTaskSidebar(hud);
            }

            if (taskInfoModalRoot == null && hud != null)
            {
                BuildTaskInfoModal(hud);
            }
        }

        private void ToggleFullMapByTouch()
        {
            if (worldCamera == null) return;
            CancelTapToMove();
            worldCamera.overview = !worldCamera.overview;
        }

        private void BuildMobileTaskSidebar(GameHUD hud)
        {
            Transform taskPanel = hud.transform.Find("TaskPanel");
            if (taskPanel == null) return;

            Transform section = taskPanel.Find("Section");
            if (section != null && mobileTasksToggleButton == null)
            {
                var secRect = section.GetComponent<RectTransform>();
                var toggleGo = new GameObject("Tasks collapse button", typeof(RectTransform), typeof(Image), typeof(Button));
                var toggleRect = toggleGo.GetComponent<RectTransform>();
                toggleRect.SetParent(taskPanel, false);
                toggleRect.anchorMin = new Vector2(0.76f, secRect.anchorMin.y);
                toggleRect.anchorMax = new Vector2(0.96f, secRect.anchorMax.y);
                toggleRect.offsetMin = toggleRect.offsetMax = Vector2.zero;
                var img = toggleGo.GetComponent<Image>();
                img.color = new Color32(38, 66, 74, 240);
                mobileTasksToggleButton = toggleGo.GetComponent<Button>();
                mobileTasksToggleButton.targetGraphic = img;
                mobileTasksToggleButton.onClick.AddListener(() =>
                {
                    mobileTasksCollapsed = !mobileTasksCollapsed;
                    RefreshMobileTaskList(hud);
                });
                mobileTasksToggleLabel = CreateMobileText("Label", toggleRect, hud, "[-]", 15, TextAlignmentOptions.Center, Color.white);
                mobileTasksToggleLabel.rectTransform.anchorMin = Vector2.zero;
                mobileTasksToggleLabel.rectTransform.anchorMax = Vector2.one;
                mobileTasksToggleLabel.rectTransform.offsetMin = mobileTasksToggleLabel.rectTransform.offsetMax = Vector2.zero;
            }

            var scrollGo = new GameObject("Mobile task cards scroll", typeof(RectTransform), typeof(Image), typeof(ScrollRect), typeof(RectMask2D));
            mobileTaskListRoot = scrollGo.GetComponent<RectTransform>();
            mobileTaskListRoot.SetParent(taskPanel, false);
            mobileTaskListRoot.anchorMin = new Vector2(0.04f, 0.25f);
            mobileTaskListRoot.anchorMax = new Vector2(0.96f, 0.875f);
            mobileTaskListRoot.offsetMin = mobileTaskListRoot.offsetMax = Vector2.zero;
            var viewportImg = scrollGo.GetComponent<Image>();
            viewportImg.color = new Color(0.05f, 0.12f, 0.15f, 0.35f);

            var contentGo = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            mobileTaskListContent = contentGo.GetComponent<RectTransform>();
            mobileTaskListContent.SetParent(mobileTaskListRoot, false);
            mobileTaskListContent.anchorMin = new Vector2(0f, 1f);
            mobileTaskListContent.anchorMax = new Vector2(1f, 1f);
            mobileTaskListContent.pivot = new Vector2(0.5f, 1f);
            mobileTaskListContent.offsetMin = mobileTaskListContent.offsetMax = Vector2.zero;
            var layout = contentGo.GetComponent<VerticalLayoutGroup>();
            layout.spacing = 6f;
            layout.padding = new RectOffset(4, 4, 4, 4);
            layout.childControlWidth = true;
            layout.childControlHeight = false;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            contentGo.GetComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var scroll = scrollGo.GetComponent<ScrollRect>();
            scroll.viewport = mobileTaskListRoot;
            scroll.content = mobileTaskListContent;
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
        }

        private void BuildTaskInfoModal(GameHUD hud)
        {
            var root = new GameObject("Task info modal", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            root.transform.SetParent(transform, false);
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1920;
            var scaler = root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280, 720);
            scaler.matchWidthOrHeight = 0.5f;

            var shade = new GameObject("Backdrop", typeof(RectTransform), typeof(Image), typeof(Button));
            var shadeRect = shade.GetComponent<RectTransform>();
            shadeRect.SetParent(root.transform, false);
            shadeRect.anchorMin = Vector2.zero;
            shadeRect.anchorMax = Vector2.one;
            shadeRect.offsetMin = shadeRect.offsetMax = Vector2.zero;
            shade.GetComponent<Image>().color = new Color(0.02f, 0.04f, 0.06f, 0.78f);
            var closeBg = shade.GetComponent<Button>();
            closeBg.transition = Selectable.Transition.None;
            closeBg.onClick.AddListener(CloseTaskInfo);

            var cardGo = new GameObject("Card", typeof(RectTransform), typeof(Image));
            var card = cardGo.GetComponent<RectTransform>();
            card.SetParent(shadeRect, false);
            card.anchorMin = new Vector2(0.16f, 0.14f);
            card.anchorMax = new Vector2(0.84f, 0.86f);
            card.offsetMin = card.offsetMax = Vector2.zero;
            var cardImg = cardGo.GetComponent<Image>();
            cardImg.color = new Color32(23, 47, 56, 250);
            ThuongMedievalTheme.Active?.StylePanel(cardImg, "Task info modal");

            var iconGo = new GameObject("TaskIcon", typeof(RectTransform), typeof(Image));
            var iconRect = iconGo.GetComponent<RectTransform>();
            iconRect.SetParent(card, false);
            iconRect.anchorMin = new Vector2(0.05f, 0.74f);
            iconRect.anchorMax = new Vector2(0.17f, 0.93f);
            iconRect.offsetMin = iconRect.offsetMax = Vector2.zero;
            taskInfoIcon = iconGo.GetComponent<Image>();
            taskInfoIcon.preserveAspect = true;
            taskInfoIcon.raycastTarget = false;

            taskInfoTitle = CreateMobileText("Title", card, hud, "THÔNG TIN NHIỆM VỤ", 26, TextAlignmentOptions.MidlineLeft, new Color32(235, 203, 131, 255));
            taskInfoTitle.rectTransform.anchorMin = new Vector2(0.19f, 0.74f);
            taskInfoTitle.rectTransform.anchorMax = new Vector2(0.95f, 0.93f);
            taskInfoTitle.rectTransform.offsetMin = taskInfoTitle.rectTransform.offsetMax = Vector2.zero;
            taskInfoTitle.fontStyle = FontStyles.Bold;

            taskInfoBody = CreateMobileText("Description", card, hud, "", 19, TextAlignmentOptions.TopLeft, new Color32(234, 247, 245, 255));
            taskInfoBody.rectTransform.anchorMin = new Vector2(0.05f, 0.54f);
            taskInfoBody.rectTransform.anchorMax = new Vector2(0.95f, 0.71f);
            taskInfoBody.rectTransform.offsetMin = taskInfoBody.rectTransform.offsetMax = Vector2.zero;
            taskInfoBody.textWrappingMode = TextWrappingModes.Normal;

            taskInfoInstructions = CreateMobileText("Instructions", card, hud, "", 18, TextAlignmentOptions.TopLeft, new Color32(190, 224, 226, 255));
            taskInfoInstructions.rectTransform.anchorMin = new Vector2(0.05f, 0.34f);
            taskInfoInstructions.rectTransform.anchorMax = new Vector2(0.95f, 0.52f);
            taskInfoInstructions.rectTransform.offsetMin = taskInfoInstructions.rectTransform.offsetMax = Vector2.zero;
            taskInfoInstructions.textWrappingMode = TextWrappingModes.Normal;

            taskInfoProgress = CreateMobileText("Progress", card, hud, "", 18, TextAlignmentOptions.MidlineLeft, new Color32(121, 222, 209, 255));
            taskInfoProgress.rectTransform.anchorMin = new Vector2(0.05f, 0.19f);
            taskInfoProgress.rectTransform.anchorMax = new Vector2(0.95f, 0.32f);
            taskInfoProgress.rectTransform.offsetMin = taskInfoProgress.rectTransform.offsetMax = Vector2.zero;
            taskInfoProgress.textWrappingMode = TextWrappingModes.Normal;

            taskInfoGuideButton = CreateMobileIconDockButton(hud, "GuideButton", card,
                new Vector2(0.05f, 0.04f), new Vector2(0.47f, 0.16f), new Vector2(0.5f, 0.5f),
                Vector2.zero, Vector2.zero, "CHỈ ĐƯỜNG", iconMap, new Color32(43, 98, 86, 255),
                () =>
                {
                    if (taskInfoSlot >= 0 && taskInfoSlot < stations.Length)
                    {
                        selectedGuideStation = taskInfoSlot;
                        guidePath.Clear();
                        nextGuidePathAt = 0f;
                    }
                    CloseTaskInfo();
                });

            CreateMobileIconDockButton(hud, "CloseButton", card,
                new Vector2(0.53f, 0.04f), new Vector2(0.95f, 0.16f), new Vector2(0.5f, 0.5f),
                Vector2.zero, Vector2.zero, "ĐÓNG", null, new Color32(95, 62, 54, 255), CloseTaskInfo);

            taskInfoModalRoot = root;
            taskInfoModalRoot.SetActive(false);
        }

        public void OpenTaskInfo(int slot)
        {
            if (slot < 0 || slot >= stations.Length || stations[slot] == null || stations[slot].task == null)
            {
                return;
            }

            if (taskInfoModalRoot == null && sceneHud != null)
            {
                BuildTaskInfoModal(sceneHud);
            }
            if (taskInfoModalRoot == null) return;

            CancelTapToMove();
            taskInfoSlot = slot;
            TaskData task = stations[slot].task;
            ThuongMinigameEntry entry = minigameCatalog != null ? minigameCatalog.Find(task) : null;

            taskInfoIcon.sprite = ResolveTaskSprite(task, entry);
            taskInfoTitle.text = task.taskName;
            taskInfoBody.text = string.IsNullOrWhiteSpace(task.description)
                ? $"Thực hiện nhiệm vụ {task.taskName} tại trạm tương ứng để đóng góp tiến độ cho Dân Làng."
                : $"<b>Nội dung:</b> {task.description}";

            string inst = entry != null && !string.IsNullOrWhiteSpace(entry.instructions)
                ? entry.instructions
                : "Chạm mặt đất để di chuyển tới trạm, sau đó chạm nút Tương tác (hoặc nhấn E) để làm nhiệm vụ.";
            taskInfoInstructions.text = $"<b>Hướng dẫn:</b> {inst}";

            bool active = (activeTaskMask & (1 << slot)) != 0;
            bool mine = (personalTaskMask & (1 << slot)) != 0;
            bool teamDone = slot < 16 && taskDone[slot] >= taskTargets[slot];
            string stateLabel = !active ? "Chưa kích hoạt hôm nay"
                : mine ? "Bạn đã đóng góp"
                : teamDone ? "Nhóm đã hoàn tất"
                : "Đang chờ thực hiện";
            string zone = SelectedMap != null ? ZoneName(stations[slot].transform.position) : "Bản đồ";
            string progressLine = slot < 16
                ? $"<b>Tiến độ:</b> {taskDone[slot]}/{taskTargets[slot]} lượt · {taskOccupancy[slot]}/{taskCapacity[slot]} người đang làm\n<b>Trạng thái:</b> {stateLabel} · <b>Vị trí:</b> {zone}"
                : $"<b>Trạng thái:</b> {stateLabel}";
            taskInfoProgress.text = progressLine;

            if (taskInfoGuideButton != null)
            {
                taskInfoGuideButton.interactable = active && CanContributeLocally(slot);
            }

            taskInfoModalRoot.SetActive(true);
            taskInfoModalRoot.transform.SetAsLastSibling();
        }

        public void CloseTaskInfo()
        {
            taskInfoSlot = -1;
            if (taskInfoModalRoot != null)
            {
                taskInfoModalRoot.SetActive(false);
            }
        }

        private void RefreshMobileTaskList(GameHUD hud)
        {
            if (hud == null) return;
            EnsureMobileControlsUi(hud);
            if (mobileTaskListRoot == null) return;

            bool useInteractiveList = connected && matchStarted && matchResult == null;
            if (hud.taskListText != null)
            {
                hud.taskListText.gameObject.SetActive(!useInteractiveList);
            }
            mobileTaskListRoot.gameObject.SetActive(useInteractiveList && !mobileTasksCollapsed);
            if (mobileTasksToggleLabel != null)
            {
                mobileTasksToggleLabel.text = mobileTasksCollapsed ? "[+]" : "[-]";
            }
            if (!useInteractiveList || mobileTasksCollapsed) return;

            var activeSlots = new List<int>();
            for (int i = 0; i < stations.Length && i < 16; i++)
            {
                if ((activeTaskMask & (1 << i)) != 0 && stations[i] != null && stations[i].task != null)
                {
                    activeSlots.Add(i);
                }
            }

            while (mobileTaskCards.Count < activeSlots.Count)
            {
                mobileTaskCards.Add(CreateMobileTaskCard(hud));
            }

            for (int idx = 0; idx < mobileTaskCards.Count; idx++)
            {
                var card = mobileTaskCards[idx];
                if (idx >= activeSlots.Count)
                {
                    card.Root.SetActive(false);
                    continue;
                }

                int slot = activeSlots[idx];
                card.Slot = slot;
                card.Root.SetActive(true);
                TaskData task = stations[slot].task;
                ThuongMinigameEntry entry = minigameCatalog != null ? minigameCatalog.Find(task) : null;
                bool mine = (personalTaskMask & (1 << slot)) != 0;
                bool teamDone = (completedTaskMask & (1 << slot)) != 0 || taskDone[slot] >= taskTargets[slot];
                bool selectedGuide = selectedGuideStation == slot && visibleState == GameState.Day;

                card.Icon.sprite = ResolveTaskSprite(task, entry);
                card.Title.text = task.taskName;
                card.Status.text = mine
                    ? $"✓ Đã góp ({taskDone[slot]}/{taskTargets[slot]})"
                    : teamDone
                        ? $"✓ Đủ ({taskDone[slot]}/{taskTargets[slot]})"
                        : $"{taskDone[slot]}/{taskTargets[slot]} · {taskOccupancy[slot]}/{taskCapacity[slot]}";
                card.Status.color = mine || teamDone
                    ? new Color32(121, 222, 209, 255)
                    : new Color32(235, 203, 131, 255);
                card.Background.color = mine || teamDone
                    ? new Color32(31, 66, 62, 235)
                    : selectedGuide
                        ? new Color32(72, 65, 38, 245)
                        : new Color32(36, 62, 74, 240);
            }
        }

        private MobileTaskCardView CreateMobileTaskCard(GameHUD hud)
        {
            var go = new GameObject("MobileTaskCard", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            var rect = go.GetComponent<RectTransform>();
            rect.SetParent(mobileTaskListContent, false);
            var layout = go.GetComponent<LayoutElement>();
            layout.preferredHeight = 46f;
            layout.minHeight = 44f;

            var bg = go.GetComponent<Image>();
            bg.color = new Color32(36, 62, 74, 240);
            var btn = go.GetComponent<Button>();
            btn.targetGraphic = bg;

            var iconGo = new GameObject("Icon", typeof(RectTransform), typeof(Image));
            var iconRect = iconGo.GetComponent<RectTransform>();
            iconRect.SetParent(rect, false);
            iconRect.anchorMin = new Vector2(0.03f, 0.14f);
            iconRect.anchorMax = new Vector2(0.19f, 0.86f);
            iconRect.offsetMin = iconRect.offsetMax = Vector2.zero;
            var icon = iconGo.GetComponent<Image>();
            icon.preserveAspect = true;
            icon.raycastTarget = false;

            TMP_Text title = CreateMobileText("Title", rect, hud, "", 15, TextAlignmentOptions.MidlineLeft, new Color32(240, 248, 246, 255));
            title.rectTransform.anchorMin = new Vector2(0.22f, 0.45f);
            title.rectTransform.anchorMax = new Vector2(0.97f, 0.94f);
            title.rectTransform.offsetMin = title.rectTransform.offsetMax = Vector2.zero;
            title.fontSizeMin = 11f;
            title.fontStyle = FontStyles.Bold;

            TMP_Text statusText = CreateMobileText("Status", rect, hud, "", 12, TextAlignmentOptions.MidlineLeft, new Color32(235, 203, 131, 255));
            statusText.rectTransform.anchorMin = new Vector2(0.22f, 0.06f);
            statusText.rectTransform.anchorMax = new Vector2(0.97f, 0.46f);
            statusText.rectTransform.offsetMin = statusText.rectTransform.offsetMax = Vector2.zero;
            statusText.fontSizeMin = 10f;

            var view = new MobileTaskCardView
            {
                Root = go,
                Button = btn,
                Background = bg,
                Icon = icon,
                Title = title,
                Status = statusText
            };
            btn.onClick.AddListener(() => OpenTaskInfo(view.Slot));
            return view;
        }

        private void RefreshMobileInteractUi(GameHUD hud)
        {
            if (hud == null) return;
            EnsureMobileControlsUi(hud);
            if (mobileControlsCanvas == null) return;

            bool showCanvas = connected && matchStarted && matchResult == null && !leavingScene &&
                              (visibleState == GameState.Day || visibleState == GameState.Night);
            mobileControlsCanvas.gameObject.SetActive(showCanvas);
            if (!showCanvas) return;

            bool canUseWorldOverlays = LocalPlayerAlive && !IsPlayingTask && !NotebookIsOpen && !TutorialIsOpen &&
                                       !VillagePanelOpen && !IsTaskInfoOpen && !RoleAbilityUI.IsAnyWindowOpen &&
                                       !PlayerEmoteWheelUI.IsOpenFor(this);
            if (mobileMapButton != null)
            {
                mobileMapButton.gameObject.SetActive(canUseWorldOverlays);
                var mapLabel = mobileMapButton.GetComponentInChildren<TMP_Text>();
                if (mapLabel != null)
                    mapLabel.text = worldCamera != null && worldCamera.overview ? "ĐÓNG BẢN ĐỒ" : "BẢN ĐỒ";
            }

            if (mobileEmoteButton != null)
            {
                mobileEmoteButton.gameObject.SetActive(canUseWorldOverlays && CanExpressEmote && !(worldCamera != null && worldCamera.overview));
                mobileEmoteButton.interactable = EmoteCooldownRemaining <= 0;
            }

            if (mobileInteractDock == null) return;
            bool allowInteractDock = canUseWorldOverlays && !(worldCamera != null && worldCamera.overview) &&
                                     IsMovablePhaseLocally;
            if (!allowInteractDock)
            {
                mobileInteractDock.gameObject.SetActive(false);
                return;
            }

            BuildTouchInteractionList(nearbyTouchActions);
            mobileInteractDock.gameObject.SetActive(nearbyTouchActions.Count > 0);
            if (nearbyTouchActions.Count == 0) return;

            while (mobileInteractButtons.Count < nearbyTouchActions.Count)
            {
                mobileInteractButtons.Add(CreateMobileInteractButton(hud));
            }

            for (int i = 0; i < mobileInteractButtons.Count; i++)
            {
                var btnView = mobileInteractButtons[i];
                if (i >= nearbyTouchActions.Count)
                {
                    btnView.Root.SetActive(false);
                    continue;
                }

                TouchInteractAction act = nearbyTouchActions[i];
                btnView.Root.SetActive(true);
                btnView.Label.text = act.Label;
                btnView.Icon.sprite = act.Icon;
                btnView.Background.color = act.Accent;
                btnView.OnClick = act.Execute;
            }
        }

        private void BuildTouchInteractionList(List<TouchInteractAction> results)
        {
            results.Clear();
            if (!TryGetLocalAvatarPosition(out Vector2 position)) return;

            if (roomRules.mode == ThuongMatchMode.RealtimeProximity)
            {
                List<LocalInteractionOption> options = BuildInteractionOptions();
                for (int i = 0; i < options.Count; i++)
                {
                    LocalInteractionOption option = options[i];
                    Sprite icon = option.Kind switch
                    {
                        LocalInteractionKind.ReportCorpse => iconCorpse,
                        LocalInteractionKind.UseAbility => iconAbility,
                        LocalInteractionKind.CompleteTask when option.Id >= 0 && option.Id < stations.Length && stations[option.Id]?.task != null =>
                            ResolveTaskSprite(stations[option.Id].task, minigameCatalog?.Find(stations[option.Id].task)),
                        _ => iconInteract
                    };
                    Color32 color = option.Kind switch
                    {
                        LocalInteractionKind.ReportCorpse => new Color32(150, 48, 44, 248),
                        LocalInteractionKind.UseAbility => new Color32(82, 59, 128, 248),
                        _ => new Color32(39, 108, 88, 248)
                    };
                    LocalInteractionOption captured = option;
                    results.Add(new TouchInteractAction($"rt_{option.Kind}_{option.Id}", option.Label, icon, color,
                        () => ExecuteLocalInteraction(captured)));
                }
            }
            else if (visibleState == GameState.Day)
            {
                int slot = FindNearbyTask(position, true);
                if (slot >= 0 && stations[slot]?.task != null && ThuongMapCollision.HasLine(SelectedMap, position, stations[slot].transform.position, VillageBarrier))
                {
                    int capturedSlot = slot;
                    TaskData task = stations[slot].task;
                    ThuongMinigameEntry entry = minigameCatalog != null ? minigameCatalog.Find(task) : null;
                    results.Add(new TouchInteractAction($"task_{slot}", "LÀM: " + task.taskName, ResolveTaskSprite(task, entry),
                        new Color32(39, 108, 88, 248), () => RequestTaskMinigame(capturedSlot)));
                }
            }

            if (visibleState == GameState.Day && villageLandmarksReady)
            {
                bool sabotage = visibleSabotage != ThuongSabotageKind.None && visibleSabotageUntil > VillageNow;
                if (!localBellUsed && visibleMeetingsUsed < roomRules.village.meetingLimit && !sabotage &&
                    VillageNow >= visibleMeetingAt && LocalAtVillagePoint(bellPoint))
                {
                    results.Add(new TouchInteractAction("village_bell", "GỌI CHUÔNG HỌP", iconBell,
                        new Color32(142, 92, 34, 248), () => SendAction(ThuongOnlineAction.EmergencyMeeting, 0)));
                }
                if (privateFaction == FactionType.Villager && sabotage &&
                    LocalAtVillagePoint(SabotagePoint(visibleSabotage, visibleSabotageTarget)))
                {
                    results.Add(new TouchInteractAction("village_repair", "SỬA PHÁ HOẠI", iconInteract,
                        new Color32(156, 74, 38, 248), () => SendAction(ThuongOnlineAction.RepairSabotage, 0)));
                }
                if (visiblePairDoneDay != visibleDay)
                {
                    if (LocalAtVillagePoint(pairPoints[0], 1.1f))
                    {
                        results.Add(new TouchInteractAction("village_pair0", "KÍCH HOẠT BẢNG A", iconInteract,
                            new Color32(45, 92, 128, 248), () => SendAction(ThuongOnlineAction.PairConsole, 0)));
                    }
                    if (LocalAtVillagePoint(pairPoints[1], 1.1f))
                    {
                        results.Add(new TouchInteractAction("village_pair1", "KÍCH HOẠT BẢNG B", iconInteract,
                            new Color32(45, 92, 128, 248), () => SendAction(ThuongOnlineAction.PairConsole, 1)));
                    }
                }
            }
        }

        private MobileInteractButtonView CreateMobileInteractButton(GameHUD hud)
        {
            var go = new GameObject("TouchInteractOption", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            var rect = go.GetComponent<RectTransform>();
            rect.SetParent(mobileInteractDock, false);
            var layout = go.GetComponent<LayoutElement>();
            layout.preferredHeight = 56f;
            layout.minHeight = 52f;
            layout.preferredWidth = 232f;

            var bg = go.GetComponent<Image>();
            bg.color = new Color32(39, 108, 88, 248);
            var btn = go.GetComponent<Button>();
            btn.targetGraphic = bg;

            var iconGo = new GameObject("Icon", typeof(RectTransform), typeof(Image));
            var iconRect = iconGo.GetComponent<RectTransform>();
            iconRect.SetParent(rect, false);
            iconRect.anchorMin = new Vector2(0.05f, 0.16f);
            iconRect.anchorMax = new Vector2(0.23f, 0.84f);
            iconRect.offsetMin = iconRect.offsetMax = Vector2.zero;
            var icon = iconGo.GetComponent<Image>();
            icon.preserveAspect = true;
            icon.raycastTarget = false;

            TMP_Text label = CreateMobileText("Label", rect, hud, "", 16, TextAlignmentOptions.MidlineLeft, Color.white);
            label.rectTransform.anchorMin = new Vector2(0.26f, 0.08f);
            label.rectTransform.anchorMax = new Vector2(0.95f, 0.92f);
            label.rectTransform.offsetMin = label.rectTransform.offsetMax = Vector2.zero;
            label.fontStyle = FontStyles.Bold;
            label.fontSizeMin = 12f;

            var view = new MobileInteractButtonView
            {
                Root = go,
                Button = btn,
                Background = bg,
                Icon = icon,
                Label = label
            };
            btn.onClick.AddListener(() =>
            {
                CancelTapToMove();
                view.OnClick?.Invoke();
            });
            return view;
        }

        private void RefreshMobileHudLayout(GameHUD hud)
        {
            if (hud == null) return;

            Rect safe = Screen.safeArea;
            Vector2Int screen = new Vector2Int(Mathf.Max(1, Screen.width), Mathf.Max(1, Screen.height));
            if (mobileSafeRoot != null)
            {
                ApplySafeAreaToRect(mobileSafeRoot);
            }

            if (lastAppliedSafeArea == safe && lastAppliedScreenSize == screen && mobileHudSafeBaselineCaptured)
            {
                return;
            }
            lastAppliedSafeArea = safe;
            lastAppliedScreenSize = screen;

            float leftInset = safe.xMin / screen.x;
            float rightInset = (screen.x - safe.xMax) / screen.x;
            float bottomInset = safe.yMin / screen.y;
            float topInset = (screen.y - safe.yMax) / screen.y;
            float aspect = (float)screen.x / screen.y;

            CaptureBaselineRect(hud.transform.Find("TopBar") as RectTransform);
            CaptureBaselineRect(hud.transform.Find("TaskPanel") as RectTransform);
            CaptureBaselineRect(hud.transform.Find("Footer") as RectTransform);

            ApplySafeInset(hud.transform.Find("TopBar") as RectTransform, leftInset, rightInset, 0f, topInset);
            // Slightly widen TaskPanel on narrow 4:3 tablets while respecting notch inset on wide phones.
            float taskMaxX = aspect < 1.55f ? 0.28f : 0.235f;
            if (hud.transform.Find("TaskPanel") is RectTransform taskRect && baselineHudAnchors.TryGetValue(taskRect, out var baseTask))
            {
                taskRect.anchorMin = new Vector2(Mathf.Max(baseTask.min.x, leftInset + 0.008f), Mathf.Max(baseTask.min.y, bottomInset + 0.09f));
                taskRect.anchorMax = new Vector2(Mathf.Max(taskRect.anchorMin.x + 0.18f, taskMaxX + leftInset * 0.5f), Mathf.Min(baseTask.max.y, 1f - topInset - 0.11f));
            }
            ApplySafeInset(hud.transform.Find("Footer") as RectTransform, leftInset, rightInset, bottomInset, 0f);
            mobileHudSafeBaselineCaptured = true;
        }

        private void CaptureBaselineRect(RectTransform rect)
        {
            if (rect != null && !baselineHudAnchors.ContainsKey(rect))
            {
                baselineHudAnchors[rect] = (rect.anchorMin, rect.anchorMax);
            }
        }

        private void ApplySafeInset(RectTransform rect, float left, float right, float bottom, float top)
        {
            if (rect == null || !baselineHudAnchors.TryGetValue(rect, out var baseAnchors)) return;
            rect.anchorMin = new Vector2(Mathf.Max(baseAnchors.min.x, left + 0.005f), Mathf.Max(baseAnchors.min.y, bottom + 0.005f));
            rect.anchorMax = new Vector2(Mathf.Min(baseAnchors.max.x, 1f - right - 0.005f), Mathf.Min(baseAnchors.max.y, 1f - top - 0.005f));
        }

        private static void ApplySafeAreaToRect(RectTransform rect)
        {
            if (rect == null) return;
            Rect safe = Screen.safeArea;
            float w = Mathf.Max(1f, Screen.width);
            float h = Mathf.Max(1f, Screen.height);
            rect.anchorMin = new Vector2(safe.xMin / w, safe.yMin / h);
            rect.anchorMax = new Vector2(safe.xMax / w, safe.yMax / h);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        private Button CreateMobileIconDockButton(GameHUD hud, string name, Transform parent,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, Vector2 sizeDelta,
            string text, Sprite iconSprite, Color32 bgColor, Action onClick)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            var rect = go.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.pivot = pivot;
            rect.anchoredPosition = anchoredPos;
            rect.sizeDelta = sizeDelta;

            var bg = go.GetComponent<Image>();
            bg.color = bgColor;
            var button = go.GetComponent<Button>();
            button.targetGraphic = bg;
            button.onClick.AddListener(() => onClick?.Invoke());
            ThuongMedievalTheme.Active?.StylePanel(bg, name);

            if (iconSprite != null)
            {
                var iconGo = new GameObject("Icon", typeof(RectTransform), typeof(Image));
                var iconRect = iconGo.GetComponent<RectTransform>();
                iconRect.SetParent(rect, false);
                iconRect.anchorMin = new Vector2(0.06f, 0.18f);
                iconRect.anchorMax = new Vector2(0.28f, 0.82f);
                iconRect.offsetMin = iconRect.offsetMax = Vector2.zero;
                var icon = iconGo.GetComponent<Image>();
                icon.sprite = iconSprite;
                icon.preserveAspect = true;
                icon.raycastTarget = false;
            }

            TMP_Text label = CreateMobileText("Text", rect, hud, text, 15, TextAlignmentOptions.Center, Color.white);
            label.rectTransform.anchorMin = new Vector2(iconSprite != null ? 0.28f : 0.05f, 0.08f);
            label.rectTransform.anchorMax = new Vector2(0.95f, 0.92f);
            label.rectTransform.offsetMin = label.rectTransform.offsetMax = Vector2.zero;
            label.fontStyle = FontStyles.Bold;
            label.fontSizeMin = 11f;
            return button;
        }

        private static TMP_Text CreateMobileText(string name, Transform parent, GameHUD hud, string value,
            float fontSize, TextAlignmentOptions alignment, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
            go.transform.SetParent(parent, false);
            var text = go.GetComponent<TMP_Text>();
            text.font = hud != null && hud.phaseText != null ? hud.phaseText.font : null;
            text.text = value;
            text.fontSize = fontSize;
            text.enableAutoSizing = true;
            text.fontSizeMin = Mathf.Max(10f, fontSize - 5f);
            text.fontSizeMax = fontSize;
            text.alignment = alignment;
            text.color = color;
            text.raycastTarget = false;
            return text;
        }

        private Sprite ResolveTaskSprite(TaskData task, ThuongMinigameEntry entry)
        {
            if (entry != null)
            {
                if (entry.subject != null) return entry.subject;
                if (entry.tool != null) return entry.tool;
                if (mobileKindIcons.TryGetValue(entry.kind, out Sprite kindSprite)) return kindSprite;
            }

            string nameLower = task != null && !string.IsNullOrEmpty(task.taskName)
                ? task.taskName.ToLowerInvariant()
                : string.Empty;
            if (nameLower.Contains("củi") || nameLower.Contains("gỗ") || nameLower.Contains("chặt")) return iconChopWood;
            if (nameLower.Contains("hoạch") || nameLower.Contains("lúa") || nameLower.Contains("gặt")) return iconHarvest;
            if (nameLower.Contains("trứng") || nameLower.Contains("gà")) return iconEggs;
            if (nameLower.Contains("bảo") || nameLower.Contains("canh")) return iconDefender;
            if (nameLower.Contains("bẫy")) return iconTrapsweeper;
            return iconPotion;
        }

        private void EnsureMobileIconsCreated()
        {
            if (tapMarkerSprite != null) return;

            tapMarkerSprite = CreateProceduralRingSprite("TapMoveMarker", new Color32(121, 222, 209, 255), new Color32(235, 203, 131, 255));
            iconChopWood = CreateProceduralGlyphSprite("IconChopWood", new Color32(138, 86, 46, 255), new Color32(215, 168, 108, 255), 0);
            iconHarvest = CreateProceduralGlyphSprite("IconHarvest", new Color32(194, 152, 48, 255), new Color32(246, 220, 118, 255), 1);
            iconEggs = CreateProceduralGlyphSprite("IconEggs", new Color32(214, 198, 164, 255), new Color32(252, 245, 226, 255), 2);
            iconPotion = CreateProceduralGlyphSprite("IconPotion", new Color32(68, 176, 138, 255), new Color32(162, 242, 212, 255), 3);
            iconDefender = CreateProceduralGlyphSprite("IconDefender", new Color32(78, 128, 182, 255), new Color32(214, 228, 246, 255), 4);
            iconTrapsweeper = CreateProceduralGlyphSprite("IconTrapsweeper", new Color32(182, 62, 54, 255), new Color32(248, 186, 156, 255), 5);
            iconInteract = iconDefender;
            iconCorpse = iconTrapsweeper;
            iconAbility = iconPotion;
            iconBell = iconHarvest;
            iconMap = CreateProceduralGlyphSprite("IconMap", new Color32(82, 146, 138, 255), new Color32(232, 226, 192, 255), 4);
            iconEmote = iconEggs;

            mobileKindIcons[ThuongMinigameKind.ChopWood] = iconChopWood;
            mobileKindIcons[ThuongMinigameKind.Harvest] = iconHarvest;
            mobileKindIcons[ThuongMinigameKind.Eggs] = iconEggs;
            mobileKindIcons[ThuongMinigameKind.Potion] = iconPotion;
            mobileKindIcons[ThuongMinigameKind.Defender] = iconDefender;
            mobileKindIcons[ThuongMinigameKind.Trapsweeper] = iconTrapsweeper;
        }

        private Sprite CreateProceduralRingSprite(string name, Color32 outer, Color32 inner)
        {
            const int size = 48;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear };
            var px = new Color32[size * size];
            float c = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c));
                    if (d >= 16f && d <= 21f) px[y * size + x] = outer;
                    else if (d <= 6f) px[y * size + x] = inner;
                    else px[y * size + x] = new Color32(0, 0, 0, 0);
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            var sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
            sprite.name = name;
            mobileGeneratedTextures.Add(tex);
            mobileGeneratedSprites.Add(sprite);
            return sprite;
        }

        private Sprite CreateProceduralGlyphSprite(string name, Color32 bg, Color32 fg, int shape)
        {
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            var px = new Color32[size * size];
            float c = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs(x - c);
                    float dy = Mathf.Abs(y - c);
                    bool inBox = dx <= 13.5f && dy <= 13.5f;
                    if (!inBox)
                    {
                        px[y * size + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }

                    bool mark = shape switch
                    {
                        0 => dy <= 4.5f && dx <= 9.5f,
                        1 => dx <= 3.5f || (y > 14 && Mathf.Abs(x - y) < 3),
                        2 => dx * dx * 1.4f + dy * dy <= 72f,
                        3 => (y < 17 && dx * dx + (y - 10) * (y - 10) <= 54f) || (y >= 17 && dx <= 3.5f && y <= 25),
                        4 => dx <= 8f && dy <= 9f && (y >= 12 || dx <= (y - 4) * 0.9f),
                        _ => dx <= 2.5f || (y >= 16 && x >= 15 && x <= 25 && y <= 24)
                    };
                    px[y * size + x] = mark ? fg : bg;
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            var sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
            sprite.name = name;
            mobileGeneratedTextures.Add(tex);
            mobileGeneratedSprites.Add(sprite);
            return sprite;
        }

        private void ResetMobileControlsState()
        {
            CancelTapToMove();
            CloseTaskInfo();
            tapMoveNavigation = null;
            tapMoveNavMap = null;
            if (mobileInteractDock != null) mobileInteractDock.gameObject.SetActive(false);
        }

        private void DisposeMobileControls()
        {
            ResetMobileControlsState();
            if (tapMarkerObject != null) Destroy(tapMarkerObject);
            if (mobileControlsCanvas != null) Destroy(mobileControlsCanvas.gameObject);
            if (taskInfoModalRoot != null) Destroy(taskInfoModalRoot);
            if (mobileTaskListRoot != null) Destroy(mobileTaskListRoot.gameObject);
            foreach (Sprite s in mobileGeneratedSprites) if (s != null) Destroy(s);
            foreach (Texture2D t in mobileGeneratedTextures) if (t != null) Destroy(t);
            mobileGeneratedSprites.Clear();
            mobileGeneratedTextures.Clear();
            mobileKindIcons.Clear();
            mobileTaskCards.Clear();
            mobileInteractButtons.Clear();
        }

#if UNITY_EDITOR
        public void ConfigureMobileControlsTestHarness(
            ThuongMapDefinition map,
            TaskStation[] testStations,
            GameHUD hud,
            Vector2 localAvatarPos,
            bool alive = true,
            GameState state = GameState.Day,
            GamePhase phase = GamePhase.Task)
        {
            testOverrideMap = map;
            guideMap = map;
            connected = true;
            matchStarted = true;
            matchResult = null;
            localMapReady = map != null;
            visibleState = state;
            visiblePhase = phase;
            visibleDay = 1;
            localPlayerId = 0;
            rolesAssigned = true;
            privateStateReceived = true;
            privateMatchEpoch = matchEpoch;
            privateRole = RoleType.Villager;
            privateFaction = FactionType.Villager;
            privateFlags = alive ? (ushort)1 : (ushort)0;
            stations = testStations ?? Array.Empty<TaskStation>();
            activeTaskMask = 0;
            completedTaskMask = 0;
            personalTaskMask = 0;
            for (int i = 0; i < stations.Length && i < 16; i++)
            {
                if (stations[i] != null && stations[i].task != null)
                {
                    activeTaskMask |= (ushort)(1 << i);
                    taskTargets[i] = 1;
                    taskCapacity[i] = 2;
                    taskDone[i] = 0;
                    taskOccupancy[i] = 0;
                }
            }

            sceneHud = hud;
            if (hud != null)
            {
                sceneHudCanvas = hud.GetComponentInParent<Canvas>();
            }

            publicPlayers.Clear();
            publicPlayers.Add(new ThuongOnlinePublicPlayer
            {
                PlayerId = 0,
                ClientId = 0,
                Name = "TestPlayer",
                Alive = alive,
                Position = localAvatarPos
            });
        }

        public void SetLocalPositionForMobileTest(Vector2 pos)
        {
            if (publicPlayers.Count > 0)
            {
                ThuongOnlinePublicPlayer player = publicPlayers[0];
                player.Position = pos;
                publicPlayers[0] = player;
            }
            if (avatars.TryGetValue(localPlayerId, out var avatar) && avatar.Root != null)
                avatar.Root.transform.position = pos;
        }

        public Vector2 StepTapMoveForMobileTest(float dt)
        {
            Vector2 dir = ComputeTapMoveInput();
            if (dir == Vector2.zero || SelectedMap == null || publicPlayers.Count == 0)
                return publicPlayers.Count > 0 ? publicPlayers[0].Position : Vector2.zero;

            Vector2 next = ThuongMapCollision.Move(SelectedMap, publicPlayers[0].Position, dir * MoveSpeed * dt, VillageBarrier);
            SetLocalPositionForMobileTest(next);
            return next;
        }

        public void RefreshMobileUiForTest(GameHUD hud)
        {
            RefreshMobileHudLayout(hud);
            RefreshMobileTaskList(hud);
            RefreshMobileInteractUi(hud);
        }

        public bool CanAcceptWorldTapForTest() => CanAcceptWorldTap();
        public Vector2 ComputeTapMoveInputForTest() => ComputeTapMoveInput();
        public int MobileTaskCardCountForTest => mobileTaskCards.Count(c => c.Root != null && c.Root.activeSelf);
        public (string title, string status, Sprite icon) GetMobileTaskCardForTest(int idx)
        {
            var visible = mobileTaskCards.Where(c => c.Root != null && c.Root.activeSelf).ToList();
            var c = visible[idx];
            return (c.Title.text, c.Status.text, c.Icon.sprite);
        }
        public void ClickMobileTaskCardForTest(int idx)
        {
            var visible = mobileTaskCards.Where(c => c.Root != null && c.Root.activeSelf).ToList();
            visible[idx].Button.onClick.Invoke();
        }
        public int MobileInteractButtonCountForTest => mobileInteractDock != null && mobileInteractDock.gameObject.activeSelf
            ? mobileInteractButtons.Count(b => b.Root != null && b.Root.activeSelf) : 0;
        public string GetMobileInteractLabelForTest(int idx)
        {
            var visible = mobileInteractButtons.Where(b => b.Root != null && b.Root.activeSelf).ToList();
            return visible[idx].Label.text;
        }
        public void ClickMobileInteractForTest(int idx)
        {
            var visible = mobileInteractButtons.Where(b => b.Root != null && b.Root.activeSelf).ToList();
            visible[idx].Button.onClick.Invoke();
        }
        public void SetTaskContributionForTest(int slot, int done, bool personal)
        {
            if (slot >= 0 && slot < 16)
            {
                taskDone[slot] = (ushort)done;
                if (personal) personalTaskMask |= (ushort)(1 << slot);
                else personalTaskMask &= (ushort)~(1 << slot);
            }
        }
        public string GetTaskInfoModalSummaryForTest() =>
            $"{taskInfoTitle?.text}|{taskInfoBody?.text}|{taskInfoInstructions?.text}|{taskInfoProgress?.text}";
        public bool HasMinigameRequestForTest => minigamePendingUntil > 0;
#endif
    }
}
