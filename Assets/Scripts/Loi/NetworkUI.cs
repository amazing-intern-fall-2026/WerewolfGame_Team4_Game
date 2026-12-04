using System;
using System.Collections;
using System.Threading.Tasks;
using Thuong.Online;
using TMPro;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Networking.Transport.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// Giao diện điều khiển kết nối mạng tại MainMenu.
/// Hỗ trợ tạo phòng Host với mã 6 chữ số và Client nhập mã 6 chữ số để tìm/kết nối đúng phòng.
/// </summary>
public class NetworkUI : MonoBehaviour
{
    public enum ClientConnectStage
    {
        None,
        LookupRoom,
        ConfigureTransport,
        StartClient,
        WaitForNetcodeHandshake,
        Connected
    }

    private const ushort RelayDisconnectTimeoutMs = 15000;
    private const ushort RelayHeartbeatTimeoutMs = 750;
    private const int RelayConnectTimeoutMs = 1000;
    private const int RelayMaxConnectAttempts = 30;
    private const float HostRelayBindWaitSeconds = 6f;
    private const float ClientConnectTimeoutSeconds = 18f;

    [Header("UI References (Tự động gán/tạo nếu để trống)")]
    [SerializeField] private TMP_InputField roomCodeInput;
    [SerializeField] private TextMeshProUGUI statusText;
    [SerializeField] private Button hostButton;
    [SerializeField] private Button clientButton;

    private bool isConnecting = false;
    private bool isHostCreatingSession = false;
    private bool isHostStartingLobby = false;
    private bool hostTransportFailed = false;
    private ClientConnectStage clientConnectStage = ClientConnectStage.None;
    private Coroutine connectionWatchdogCoroutine;
    private Coroutine hostLobbyWatchdogCoroutine;
    private string activeTargetRoomCode = string.Empty;
    private RoomManager.RoomSessionData activeClientSession;
    private SceneEventProgressStatus lastHostLoadStatus = SceneEventProgressStatus.Started;
    private AsyncOperation hostLobbyLoadOp;

    private void Awake()
    {
        EnsureUIReferences();
    }

    private void Start()
    {
        SetupAuthEvents();
        SetupButtonListeners();
        
        bool isSignedIn = AuthManager.Instance != null && AuthManager.Instance.IsSignedIn;
        string playerId = AuthManager.Instance != null ? AuthManager.Instance.PlayerId : null;
        string username = AuthManager.Instance != null ? AuthManager.Instance.CurrentUsername : null;
        UpdateAuthGating(isSignedIn, playerId, username);
    }

    private void OnDestroy()
    {
        isConnecting = false;
        isHostStartingLobby = false;
        TeardownAuthEvents();
        StopConnectionWatchdog();
        StopHostLobbyWatchdog();
        UnregisterNetworkCallbacks();
    }

    // =========================================================
    // 1. TỰ ĐỘNG THIẾT LẬP / BỔ SUNG GIAO DIỆN (KHÔNG LÀM HỎNG SCENE)
    // =========================================================

    private void EnsureUIReferences()
    {
        Canvas canvas = FindAnyObjectByType<Canvas>();
        if (canvas == null)
            return;

        // Tìm các nút đã có trong scene
        if (hostButton == null)
        {
            Transform hb = canvas.transform.Find("HostButton");
            if (hb != null) hostButton = hb.GetComponent<Button>();
        }

        if (clientButton == null)
        {
            Transform cb = canvas.transform.Find("ClientButton");
            if (cb != null) clientButton = cb.GetComponent<Button>();
        }

        // Đảm bảo AuthUI hoạt động trong scene
        if (FindFirstObjectByType<AuthUI>() == null)
        {
            gameObject.AddComponent<AuthUI>();
        }

        // Dọn dẹp các thành phần UI xác thực cũ nếu còn sót lại trên Canvas
        Transform oldGoogle = canvas.transform.Find("GoogleSignInButton");
        if (oldGoogle != null) Destroy(oldGoogle.gameObject);
        Transform oldGuest = canvas.transform.Find("GuestSignInButton");
        if (oldGuest != null) Destroy(oldGuest.gameObject);
        Transform oldAuthText = canvas.transform.Find("AuthAccountText");
        if (oldAuthText != null) Destroy(oldAuthText.gameObject);
        Transform oldSignOut = canvas.transform.Find("SignOutButton");
        if (oldSignOut != null) Destroy(oldSignOut.gameObject);

        // Tìm hoặc tạo ô nhập mã phòng
        if (roomCodeInput == null)
        {
            Transform inputTransform = canvas.transform.Find("RoomCodeInput");
            if (inputTransform != null)
            {
                roomCodeInput = inputTransform.GetComponent<TMP_InputField>();
            }
            else
            {
                CreateRoomCodeInputUI(canvas.transform);
            }
        }

        // Tìm hoặc tạo Text thông báo trạng thái
        if (statusText == null)
        {
            Transform stTransform = canvas.transform.Find("NetworkStatusText");
            if (stTransform != null)
            {
                statusText = stTransform.GetComponent<TextMeshProUGUI>();
            }
            else
            {
                CreateStatusTextUI(canvas.transform);
            }
        }

        // Cấu hình InputField: chỉ nhận đúng 6 chữ số
        if (roomCodeInput != null)
        {
            roomCodeInput.characterLimit = 6;
            roomCodeInput.contentType = TMP_InputField.ContentType.IntegerNumber;
            roomCodeInput.onValueChanged.AddListener(OnRoomCodeInputChanged);
        }

        bool isSignedIn = AuthManager.Instance != null && AuthManager.Instance.IsSignedIn;
        string playerId = AuthManager.Instance != null ? AuthManager.Instance.PlayerId : null;
        string username = AuthManager.Instance != null ? AuthManager.Instance.CurrentUsername : null;
        UpdateAuthGating(isSignedIn, playerId, username);
    }

    private void CreateRoomCodeInputUI(Transform canvasTransform)
    {
        // Tạo container cho Input
        GameObject inputObj = new GameObject("RoomCodeInput", typeof(RectTransform), typeof(Image), typeof(TMP_InputField));
        inputObj.transform.SetParent(canvasTransform, false);
        if (clientButton != null) { inputObj.transform.SetSiblingIndex(clientButton.transform.GetSiblingIndex()); }

        bool isSignedIn = AuthManager.Instance != null && AuthManager.Instance.IsSignedIn;
        inputObj.SetActive(isSignedIn);

        RectTransform rect = inputObj.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(0.5f, 0.5f);
        rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);

        // Đặt ở vị trí giữa nút Host và nút Join hoặc ngay trên nút Join
        Vector2 pos = new Vector2(-134, -55);
        if (clientButton != null)
        {
            RectTransform cbRect = clientButton.GetComponent<RectTransform>();
            pos = new Vector2(cbRect.anchoredPosition.x, cbRect.anchoredPosition.y + 100);
        }
        rect.anchoredPosition = pos;
        rect.sizeDelta = new Vector2(420, 76);

        Image bg = inputObj.GetComponent<Image>();
        bg.color = new Color(0.12f, 0.14f, 0.18f, 0.95f);

        // Text Component
        GameObject textObj = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
        textObj.transform.SetParent(inputObj.transform, false);
        RectTransform textRect = textObj.GetComponent<RectTransform>();
        textRect.anchorMin = Vector2.zero;
        textRect.anchorMax = Vector2.one;
        textRect.offsetMin = new Vector2(20, 0);
        textRect.offsetMax = new Vector2(-20, 0);

        TMP_FontAsset font = AuthUI.GetVietnameseFont();

        TextMeshProUGUI textComp = textObj.GetComponent<TextMeshProUGUI>();
        if (font != null)
        {
            textComp.font = font;
            textComp.fontSharedMaterial = font.material;
        }
        textComp.fontSize = 28;
        textComp.color = Color.white;
        textComp.alignment = TextAlignmentOptions.Center;
        textComp.fontStyle = FontStyles.Bold;

        // Placeholder Component
        GameObject placeholderObj = new GameObject("Placeholder", typeof(RectTransform), typeof(TextMeshProUGUI));
        placeholderObj.transform.SetParent(inputObj.transform, false);
        RectTransform phRect = placeholderObj.GetComponent<RectTransform>();
        phRect.anchorMin = Vector2.zero;
        phRect.anchorMax = Vector2.one;
        phRect.offsetMin = new Vector2(20, 0);
        phRect.offsetMax = new Vector2(-20, 0);

        TextMeshProUGUI phComp = placeholderObj.GetComponent<TextMeshProUGUI>();
        if (font != null)
        {
            phComp.font = font;
            phComp.fontSharedMaterial = font.material;
        }
        phComp.text = "Nhập mã 6 số...";
        phComp.fontSize = 26;
        phComp.fontStyle = FontStyles.Italic;
        phComp.color = new Color(0.7f, 0.7f, 0.7f, 0.6f);
        phComp.alignment = TextAlignmentOptions.Center;

        roomCodeInput = inputObj.GetComponent<TMP_InputField>();
        roomCodeInput.textViewport = rect;
        roomCodeInput.textComponent = textComp;
        roomCodeInput.placeholder = phComp;
    }

    private void CreateStatusTextUI(Transform canvasTransform)
    {
        GameObject statusObj = new GameObject("NetworkStatusText", typeof(RectTransform), typeof(TextMeshProUGUI));
        statusObj.transform.SetParent(canvasTransform, false);
        statusObj.transform.SetAsLastSibling();

        bool isSignedIn = AuthManager.Instance != null && AuthManager.Instance.IsSignedIn;
        statusObj.SetActive(isSignedIn);

        RectTransform rect = statusObj.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(0.5f, 0.5f);
        rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);

        Vector2 pos = new Vector2(-134, -240);
        if (clientButton != null)
        {
            RectTransform cbRect = clientButton.GetComponent<RectTransform>();
            pos = new Vector2(cbRect.anchoredPosition.x, cbRect.anchoredPosition.y - 85);
        }
        rect.anchoredPosition = pos;
        rect.sizeDelta = new Vector2(680, 50);

        statusText = statusObj.GetComponent<TextMeshProUGUI>();
        TMP_FontAsset font = AuthUI.GetVietnameseFont();
        if (font != null)
        {
            statusText.font = font;
            statusText.fontSharedMaterial = font.material;
        }
        statusText.fontSize = 24;
        statusText.alignment = TextAlignmentOptions.Center;
        statusText.textWrappingMode = TextWrappingModes.Normal;
    }

    private void SetupAuthEvents()
    {
        if (AuthManager.Instance != null)
        {
            AuthManager.Instance.OnAuthStateChanged += OnAuthStateChanged;
        }
    }

    private void TeardownAuthEvents()
    {
        var auth = AuthManager.ExistingInstance;
        if (auth != null)
        {
            auth.OnAuthStateChanged -= OnAuthStateChanged;
        }
    }

    private void OnAuthStateChanged(AuthManager.AuthState state, string playerId, string username)
    {
        bool isSignedIn = state == AuthManager.AuthState.RegisteredUser || state == AuthManager.AuthState.Guest;
        UpdateAuthGating(isSignedIn, playerId, username);
    }

    private void UpdateAuthGating(bool isSignedIn, string playerId, string username)
    {
        if (hostButton != null)
        {
            hostButton.gameObject.SetActive(isSignedIn);
            hostButton.interactable = isSignedIn;
        }

        if (clientButton != null)
        {
            clientButton.gameObject.SetActive(isSignedIn);
            clientButton.interactable = isSignedIn;
        }

        if (roomCodeInput != null)
        {
            roomCodeInput.gameObject.SetActive(isSignedIn);
            roomCodeInput.interactable = isSignedIn;
        }

        if (statusText != null)
        {
            statusText.gameObject.SetActive(isSignedIn);
        }

        if (isSignedIn)
        {
            SetStatus("Sẵn sàng. Tạo phòng hoặc nhập mã 6 số để tham gia.", Color.white);
        }
        else
        {
            SetStatus(string.Empty, Color.clear);
        }
    }

    private void SetupButtonListeners()
    {
        if (hostButton != null)
        {
            hostButton.onClick.RemoveAllListeners();
            hostButton.onClick.AddListener(StartHost);
        }

        if (clientButton != null)
        {
            clientButton.onClick.RemoveAllListeners();
            clientButton.onClick.AddListener(StartClient);
        }
    }

    private void OnRoomCodeInputChanged(string val)
    {
        // Tự động chuẩn hóa chỉ nhận chữ số và tối đa 6 ký tự
        if (string.IsNullOrEmpty(val)) return;

        string filtered = "";
        foreach (char c in val)
        {
            if (char.IsDigit(c) && filtered.Length < 6)
                filtered += c;
        }

        if (filtered != val)
        {
            roomCodeInput.text = filtered;
        }
    }

    private void SetStatus(string msg, Color col)
    {
        if (statusText != null)
        {
            statusText.text = msg;
            statusText.color = col;
        }
        Debug.Log($"NETWORK UI | Trạng thái: {msg}");
    }

    // =========================================================
    // 2. TẠO PHÒNG (HOST) VỚI MÃ 6 CHỮ SỐ
    // =========================================================

    public async void StartHost()
    {
        if (isConnecting)
            return;

        if (AuthManager.Instance == null || !AuthManager.Instance.IsSignedIn)
        {
            SetStatus("Vui lòng Đăng nhập, Đăng ký hoặc chọn Chơi ngay trước khi tạo phòng!", Color.red);
            return;
        }

        Debug.Log("NETWORK UI | Nhấn nút Tạo Phòng (Host)");

        if (NetworkManager.Singleton == null)
        {
            SetStatus("Lỗi: Không tìm thấy NetworkManager trong scene!", Color.red);
            return;
        }

        if (NetworkManager.Singleton.IsListening)
        {
            SetStatus("Cảnh báo: NetworkManager đã đang hoạt động!", Color.yellow);
            return;
        }

        isConnecting = true;
        isHostCreatingSession = true;
        isHostStartingLobby = false;
        hostTransportFailed = false;
        StopConnectionWatchdog();
        StopHostLobbyWatchdog();
        activeTargetRoomCode = string.Empty;
        activeClientSession = null;
        SceneLoader.CleanupNetworkSession();
        SetStatus("Đang tạo phiên phòng mới và cấp phát Relay...", Color.yellow);

        try
        {
            const int maxHostRelayAttempts = 2;
            RoomManager.RoomSessionData session = null;
            UnityTransport transport = null;
            bool hostReady = false;
            ushort boundPort = RoomManager.BASE_PORT;

            for (int hostAttempt = 1; hostAttempt <= maxHostRelayAttempts; hostAttempt++)
            {
                isHostCreatingSession = true;
                isHostStartingLobby = false;
                hostTransportFailed = false;

                if (hostAttempt > 1)
                {
                    SetStatus($"Relay lần {hostAttempt - 1} chưa kịp thiết lập, đang thử cấp phát lại (lần {hostAttempt}/{maxHostRelayAttempts})...", Color.yellow);
                    RoomManager.InvalidateCachedRelayRegion();
                }

                // 1. Cấp phát Relay Allocation trước (chưa công bố Lobby ngay) để UnityTransport bind Relay ngay lập tức
                session = await RoomManager.CreateRoomSessionAsync(RoomManager.DEFAULT_MAX_PLAYERS, deferLobbyPublish: true);
                if (session == null || session.isClosed)
                {
                    isConnecting = false;
                    isHostCreatingSession = false;
                    string stage = session != null && !string.IsNullOrEmpty(session.errorStage) ? session.errorStage : "CreateRoomSession";
                    string errMsg = session != null && !string.IsNullOrEmpty(session.errorMessage)
                        ? session.errorMessage
                        : "Không thể khởi tạo phiên phòng trực tuyến.";
                    Debug.LogError($"[HOST ERROR] Dừng tạo phòng tại bước {stage}: {errMsg}");
                    SetStatus($"Tạo phòng thất bại ({stage}): {errMsg}", Color.red);
                    return;
                }

                SetStatus($"Đã cấp phát Relay cho mã {session.roomCode}. Đang thiết lập kết nối Relay Host...", Color.yellow);

                transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
                if (transport == null)
                {
                    isConnecting = false;
                    isHostCreatingSession = false;
                    await RoomManager.CloseCurrentRoomAsync();
                    Debug.LogError("[HOST ERROR] Không tìm thấy UnityTransport trên NetworkManager.");
                    SetStatus("Lỗi: Không tìm thấy UnityTransport trên NetworkManager!", Color.red);
                    return;
                }

                // Đồng bộ ConnectionApproval & ConnectionData giữa Host và Client (xóa cache tên cũ nếu còn sót)
                ThuongMainFlow.Clear();
                ThuongMainFlow.PrepareLobbyNetwork(NetworkManager.Singleton);

                // Đăng ký callback trước khi StartHost
                RegisterNetworkCallbacks();

                bool result = false;
                boundPort = session.hostPort;

                if (session.usesRelay)
                {
                    if (session.hostAllocation == null)
                    {
                        isConnecting = false;
                        isHostCreatingSession = false;
                        UnregisterNetworkCallbacks();
                        await RoomManager.CloseCurrentRoomAsync();
                        Debug.LogError("[HOST ERROR] session.usesRelay=true nhưng hostAllocation bị null.");
                        SetStatus("Lỗi Relay Allocation: Thiếu thông tin Relay Host.", Color.red);
                        return;
                    }

                    string protocol = string.IsNullOrEmpty(session.relayProtocol) ? "dtls" : session.relayProtocol;
                    RelayServerData relayServerData = session.hostAllocation.ToRelayServerData(protocol);
                    ConfigureTransportTimeouts(transport);
                    transport.SetRelayServerData(relayServerData);

                    Debug.Log($"[HOST 6/7] UnityTransport configured (Attempt {hostAttempt}/{maxHostRelayAttempts}) | Mode=Relay ({protocol}) | RoomCode={session.roomCode} | RelayJoinCode={session.relayJoinCode} | Region={session.hostAllocation.Region} | DisconnectTimeoutMS={transport.DisconnectTimeoutMS} | HeartbeatTimeoutMS={transport.HeartbeatTimeoutMS} | ConnectTimeoutMS={transport.ConnectTimeoutMS}");

                    result = NetworkManager.Singleton.StartHost();
                    Debug.Log($"[HOST 7/7] NetworkManager StartHost result={result} | IsListening={NetworkManager.Singleton.IsListening} | IsHost={NetworkManager.Singleton.IsHost} | TransportProtocol={transport.Protocol}");
                }
                else if (!Application.isMobilePlatform)
                {
                    // Chế độ Local Direct chỉ dùng khi offline trên PC Editor / MPPM
                    ushort initialPort = session.hostPort;
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        ushort portToTest = (ushort)(initialPort + attempt);
                        ConfigureTransportTimeouts(transport);
                        transport.SetConnectionData("127.0.0.1", portToTest, "127.0.0.1");

                        result = NetworkManager.Singleton.StartHost();
                        if (result)
                        {
                            boundPort = portToTest;
                            break;
                        }
                        else
                        {
                            Debug.LogWarning($"NETWORK UI | Cổng {portToTest} bị từ chối hoặc đang được dùng. Đang thử cổng tiếp theo ({portToTest + 1})...");
                        }
                    }

                    Debug.Log($"[HOST 6/7] UnityTransport configured | Mode=LocalDirect | Port={boundPort}");
                    Debug.Log($"[HOST 7/7] NetworkManager StartHost result={result} | IsListening={NetworkManager.Singleton.IsListening} | IsHost={NetworkManager.Singleton.IsHost}");
                }
                else
                {
                    Debug.LogError("[HOST ERROR] Mobile build không được phép fallback sang Local Direct 127.0.0.1.");
                }

                if (!result || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening || hostTransportFailed)
                {
                    await CleanupFailedHostAttemptAsync();
                    if (session.usesRelay && hostAttempt < maxHostRelayAttempts)
                    {
                        await Task.Delay(250);
                        continue;
                    }
                    isConnecting = false;
                    isHostCreatingSession = false;
                    SetStatus("Khởi động Host thất bại! Đã đóng phòng tạm để tránh phòng ma. Vui lòng thử lại.", Color.red);
                    return;
                }

                session.hostPort = boundPort;

                if (session.usesRelay)
                {
                    // Chờ UnityTransport nhận BindReceived (RelayConnectionStatus.Established) trước khi công bố Lobby
                    RelayConnectionStatus relayStatus = await WaitForHostRelayEstablishedAsync(transport, HostRelayBindWaitSeconds);
                    Debug.Log($"[HOST 7.5/8] Relay bind check (Attempt {hostAttempt}) | Status={relayStatus} | HostTransportFailed={hostTransportFailed} | IsListening={NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening}");

                    if (relayStatus != RelayConnectionStatus.Established || hostTransportFailed || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening)
                    {
                        Debug.LogWarning($"[HOST] Relay chưa đạt Established (Status={relayStatus}, Failed={hostTransportFailed}) trên lần {hostAttempt}/{maxHostRelayAttempts}.");
                        await CleanupFailedHostAttemptAsync();
                        if (hostAttempt < maxHostRelayAttempts)
                        {
                            await Task.Delay(300);
                            continue;
                        }

                        isConnecting = false;
                        isHostCreatingSession = false;
                        SetStatus($"Không thể thiết lập kết nối Relay Host (Status={relayStatus}). Hãy kiểm tra mạng UDP và thử lại!", Color.red);
                        return;
                    }

                    session = await RoomManager.PublishLobbyForSessionAsync(session);
                    if (session == null || session.isClosed || hostTransportFailed || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening)
                    {
                        await CleanupFailedHostAttemptAsync();
                        isConnecting = false;
                        isHostCreatingSession = false;
                        string publishErr = session != null && !string.IsNullOrEmpty(session.errorMessage)
                            ? session.errorMessage
                            : "Không thể công bố Lobby hoặc Relay Host bị gián đoạn.";
                        SetStatus($"Tạo phòng thất bại: {publishErr}", Color.red);
                        return;
                    }
                }
                else
                {
                    RoomManager.RegisterRoomInLocalRegistry(session);
                }

                hostReady = true;
                break;
            }

            if (hostReady && session != null && NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening && !hostTransportFailed)
            {
                isHostCreatingSession = false;
                SetStatus(
                    session.usesRelay
                        ? $"Tạo phòng {session.roomCode} thành công (Relay)! Đang vào Lobby..."
                        : $"Tạo phòng {session.roomCode} thành công (Local cổng {boundPort})! Đang vào Lobby...",
                    Color.green);

                isConnecting = false;
                if (NetworkManager.Singleton.SceneManager == null)
                {
                    Debug.LogError("[HOST ERROR] NetworkManager.Singleton.SceneManager bị null khi chuẩn bị vào Lobby!");
                    UnregisterNetworkCallbacks();
                    NetworkManager.Singleton.Shutdown();
                    await RoomManager.CloseCurrentRoomAsync();
                    SetStatus($"Lỗi tạo phòng {session.roomCode}: NetworkSceneManager chưa sẵn sàng.", Color.red);
                    return;
                }

                isHostStartingLobby = true;
                hostLobbyLoadOp = null;
                NetworkManager.Singleton.SceneManager.OnLoad -= OnHostSceneLoadStarted;
                NetworkManager.Singleton.SceneManager.OnLoad += OnHostSceneLoadStarted;

                lastHostLoadStatus = NetworkManager.Singleton.SceneManager.LoadScene("Lobby", LoadSceneMode.Single);
                if (lastHostLoadStatus == SceneEventProgressStatus.InvalidSceneName)
                {
                    Debug.LogWarning("[HOST] LoadScene('Lobby') trả về InvalidSceneName, thử lại bằng đường dẫn đầy đủ Assets/Scenes/Loi/Lobby.unity...");
                    lastHostLoadStatus = NetworkManager.Singleton.SceneManager.LoadScene("Assets/Scenes/Loi/Lobby.unity", LoadSceneMode.Single);
                }

                Debug.Log($"[HOST 8/8] NetworkSceneManager.LoadScene('Lobby') status={lastHostLoadStatus} | HasAsyncOp={hostLobbyLoadOp != null} | IsListening={NetworkManager.Singleton.IsListening} | EnableSceneManagement={NetworkManager.Singleton.NetworkConfig.EnableSceneManagement}");

                if (lastHostLoadStatus != SceneEventProgressStatus.Started)
                {
                    isHostStartingLobby = false;
                    Debug.LogError($"[HOST ERROR] Không thể chuyển sang Lobby: SceneEventProgressStatus={lastHostLoadStatus}");
                    UnregisterNetworkCallbacks();
                    if (NetworkManager.Singleton.IsListening)
                    {
                        NetworkManager.Singleton.Shutdown();
                    }
                    await RoomManager.CloseCurrentRoomAsync();
                    SetStatus($"Không thể vào Lobby (SceneStatus={lastHostLoadStatus}). Hãy kiểm tra Build Settings.", Color.red);
                    return;
                }

                hostLobbyWatchdogCoroutine = StartCoroutine(HostLobbyLoadWatchdog(6f, session.roomCode));
            }
            else
            {
                await CleanupFailedHostAttemptAsync();
                isConnecting = false;
                isHostCreatingSession = false;
                SetStatus("Khởi động Host thất bại! Đã đóng phòng tạm để tránh phòng ma. Vui lòng thử lại.", Color.red);
            }
        }
        catch (Exception ex)
        {
            isConnecting = false;
            isHostCreatingSession = false;
            await CleanupFailedHostAttemptAsync();
            SetStatus($"Lỗi khi tạo phòng: {ex.Message}", Color.red);
            Debug.LogError($"[HOST ERROR] Exception in StartHost: {ex}");
        }
    }

    private static RelayConnectionStatus GetRelayStatusSafe(UnityTransport transport, out bool isDriverCreated)
    {
        isDriverCreated = false;
        if (transport == null)
        {
            return RelayConnectionStatus.NotUsingRelay;
        }

        ref var driver = ref transport.GetNetworkDriver();
        if (!driver.IsCreated)
        {
            return RelayConnectionStatus.NotEstablished;
        }

        isDriverCreated = true;
        return driver.GetRelayConnectionStatus();
    }

    private async Task<RelayConnectionStatus> WaitForHostRelayEstablishedAsync(UnityTransport transport, float timeoutSeconds)
    {
        float deadline = Time.realtimeSinceStartup + timeoutSeconds;
        RelayConnectionStatus lastStatus = RelayConnectionStatus.NotEstablished;

        while (Time.realtimeSinceStartup < deadline)
        {
            if (hostTransportFailed || NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening)
            {
                return RelayConnectionStatus.AllocationInvalid;
            }

            RelayConnectionStatus status = GetRelayStatusSafe(transport, out bool driverCreated);
            if (driverCreated)
            {
                lastStatus = status;
                if (lastStatus == RelayConnectionStatus.Established ||
                    lastStatus == RelayConnectionStatus.AllocationInvalid)
                {
                    return lastStatus;
                }
            }

            await Task.Yield();
        }

        return lastStatus;
    }

    private async Task CleanupFailedHostAttemptAsync()
    {
        UnregisterNetworkCallbacks();
        if (NetworkManager.Singleton != null && (NetworkManager.Singleton.IsListening || NetworkManager.Singleton.ShutdownInProgress))
        {
            if (!NetworkManager.Singleton.ShutdownInProgress)
            {
                NetworkManager.Singleton.Shutdown();
            }

            float waitDeadline = Time.realtimeSinceStartup + 2f;
            while (NetworkManager.Singleton != null &&
                   (NetworkManager.Singleton.IsListening || NetworkManager.Singleton.ShutdownInProgress) &&
                   Time.realtimeSinceStartup < waitDeadline)
            {
                await Task.Yield();
            }
        }
        await RoomManager.CloseCurrentRoomAsync();
    }

    // =========================================================
    // 3. VÀO PHÒNG (CLIENT) BẰNG MÃ 6 CHỮ SỐ
    // =========================================================

    public async void StartClient()
    {
        if (isConnecting)
            return;

        if (AuthManager.Instance == null || !AuthManager.Instance.IsSignedIn)
        {
            SetStatus("Vui lòng Đăng nhập, Đăng ký hoặc chọn Chơi ngay trước khi vào phòng!", Color.red);
            return;
        }

        string code = roomCodeInput != null ? roomCodeInput.text.Trim() : "";

        // Kiểm tra tính hợp lệ của mã phòng
        if (!RoomManager.IsValidRoomCode(code))
        {
            SetStatus("Vui lòng nhập đúng mã phòng gồm 6 chữ số (ví dụ: 004281)!", Color.red);
            return;
        }

        if (NetworkManager.Singleton == null)
        {
            SetStatus("Lỗi: Không tìm thấy NetworkManager trong scene!", Color.red);
            return;
        }

        if (NetworkManager.Singleton.IsListening)
        {
            SetStatus("Cảnh báo: NetworkManager đã đang hoạt động!", Color.yellow);
            return;
        }

        isConnecting = true;
        StopConnectionWatchdog();
        clientConnectStage = ClientConnectStage.LookupRoom;
        activeTargetRoomCode = code;
        activeClientSession = null;

        // Dọn dẹp session cũ TRƯỚC KHI tìm kiếm và kết nối phòng mới
        SceneLoader.CleanupNetworkSession();
        SetStatus($"Đang tìm kiếm phòng '{code}' và kết nối Relay...", Color.yellow);

        try
        {
            // 1. Tra cứu UGS Lobby bằng RoomCode, join Lobby, đọc RelayJoinCode và JoinAllocation (bước 1..6)
            RoomLookupResult lookup = await RoomManager.LookupRoomAsync(code);

            if (lookup == null || !lookup.success || lookup.sessionData == null)
            {
                isConnecting = false;
                string failedStage = lookup != null && !string.IsNullOrEmpty(lookup.failedStage) ? lookup.failedStage : "LookupRoom";
                Debug.LogWarning($"[CLIENT ERROR] Dừng kết nối tại bước {failedStage}: {lookup?.errorMessage}");
                SetStatus(lookup?.errorMessage ?? $"Không tìm thấy phòng {code}!", Color.red);
                clientConnectStage = ClientConnectStage.None;
                return;
            }

            RoomManager.RoomSessionData session = lookup.sessionData;
            activeClientSession = session;
            RoomManager.CurrentRoomCode = session.roomCode;
            RoomManager.CurrentVoiceChannelId = session.voiceChannelId;
            RoomManager.IsHostOfCurrentRoom = false;

            SetStatus($"Đã tìm thấy phòng {session.roomCode}. Đang cấu hình Transport...", Color.yellow);

            // 2. Cấu hình Transport & ConnectionApproval đồng bộ với Host
            clientConnectStage = ClientConnectStage.ConfigureTransport;
            var transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
            if (transport == null)
            {
                isConnecting = false;
                clientConnectStage = ClientConnectStage.None;
                await RoomManager.CloseCurrentRoomAsync();
                Debug.LogError("[CLIENT ERROR] Không tìm thấy UnityTransport trên NetworkManager.");
                SetStatus("Lỗi: Không tìm thấy UnityTransport trên NetworkManager!", Color.red);
                return;
            }

            ThuongMainFlow.Clear();
            ThuongMainFlow.PrepareLobbyNetwork(NetworkManager.Singleton);
            ConfigureTransportTimeouts(transport);

            if (session.usesRelay)
            {
                if (session.clientJoinAllocation == null)
                {
                    isConnecting = false;
                    clientConnectStage = ClientConnectStage.None;
                    await RoomManager.CloseCurrentRoomAsync();
                    Debug.LogError("[CLIENT ERROR] session.usesRelay=true nhưng clientJoinAllocation bị null.");
                    SetStatus("Lỗi Relay Join Allocation: Thiếu thông tin kết nối Relay.", Color.red);
                    return;
                }

                string protocol = string.IsNullOrEmpty(session.relayProtocol) ? "dtls" : session.relayProtocol;
                RelayServerData relayServerData = session.clientJoinAllocation.ToRelayServerData(protocol);
                transport.SetRelayServerData(relayServerData);

                Debug.Log($"[CLIENT 7/10] UnityTransport configured | Mode=Relay ({protocol}) | RoomCode={session.roomCode} | RelayJoinCode={session.relayJoinCode} | DisconnectTimeoutMS={transport.DisconnectTimeoutMS} | HeartbeatTimeoutMS={transport.HeartbeatTimeoutMS}");
            }
            else if (!Application.isMobilePlatform)
            {
                transport.SetConnectionData(session.hostAddress, session.hostPort);
                Debug.Log($"[CLIENT 7/10] UnityTransport configured | Mode=LocalDirect | Endpoint={session.hostAddress}:{session.hostPort} | RoomCode={session.roomCode}");
            }
            else
            {
                isConnecting = false;
                clientConnectStage = ClientConnectStage.None;
                await RoomManager.CloseCurrentRoomAsync();
                Debug.LogError("[CLIENT ERROR] Mobile build từ chối kết nối Local Direct 127.0.0.1 vì thiếu Relay.");
                SetStatus("Không thể kết nối: Phòng này không có dữ liệu Relay cho thiết bị di động.", Color.red);
                return;
            }

            // 3. Đăng ký callback trước khi StartClient
            RegisterNetworkCallbacks();

            // 4. Khởi động Client
            clientConnectStage = ClientConnectStage.StartClient;
            bool result = NetworkManager.Singleton.StartClient();
            Debug.Log($"[CLIENT 8/10] NetworkManager StartClient result={result} | TransportProtocol={transport.Protocol}");

            if (!result)
            {
                isConnecting = false;
                clientConnectStage = ClientConnectStage.None;
                UnregisterNetworkCallbacks();
                await RoomManager.CloseCurrentRoomAsync();
                Debug.LogError($"[CLIENT ERROR] StartClient trả về false tại phòng {code}.");
                SetStatus($"Không thể khởi động kết nối Client tới phòng {code}!", Color.red);
            }
            else
            {
                clientConnectStage = ClientConnectStage.WaitForNetcodeHandshake;
                SetStatus($"Đang bắt tay Relay tới phòng {code}... Vui lòng đợi.", Color.yellow);
                connectionWatchdogCoroutine = StartCoroutine(ClientConnectionTimeoutWatchdog(ClientConnectTimeoutSeconds));
            }
        }
        catch (Exception ex)
        {
            isConnecting = false;
            var failedAt = clientConnectStage;
            clientConnectStage = ClientConnectStage.None;
            UnregisterNetworkCallbacks();
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
            {
                NetworkManager.Singleton.Shutdown();
            }
            await RoomManager.CloseCurrentRoomAsync();
            SetStatus($"Lỗi kết nối phòng tại bước {failedAt}: {ex.Message}", Color.red);
            Debug.LogError($"[CLIENT ERROR] Exception in StartClient at {failedAt}: {ex}");
        }
    }

    private void ConfigureTransportTimeouts(UnityTransport transport)
    {
        if (transport == null) return;
        transport.DisconnectTimeoutMS = RelayDisconnectTimeoutMs;
        transport.HeartbeatTimeoutMS = RelayHeartbeatTimeoutMs;
        transport.ConnectTimeoutMS = RelayConnectTimeoutMs;
        transport.MaxConnectAttempts = RelayMaxConnectAttempts;
    }

    private void RegisterNetworkCallbacks()
    {
        if (NetworkManager.Singleton == null) return;
        NetworkManager.Singleton.OnClientConnectedCallback -= OnClientConnected;
        NetworkManager.Singleton.OnClientConnectedCallback += OnClientConnected;
        NetworkManager.Singleton.OnClientDisconnectCallback -= OnClientDisconnected;
        NetworkManager.Singleton.OnClientDisconnectCallback += OnClientDisconnected;
        NetworkManager.Singleton.OnTransportFailure -= OnTransportFailure;
        NetworkManager.Singleton.OnTransportFailure += OnTransportFailure;
        NetworkManager.Singleton.OnServerStopped -= OnServerStopped;
        NetworkManager.Singleton.OnServerStopped += OnServerStopped;
    }

    private void UnregisterNetworkCallbacks()
    {
        if (NetworkManager.Singleton == null) return;
        NetworkManager.Singleton.OnClientConnectedCallback -= OnClientConnected;
        NetworkManager.Singleton.OnClientDisconnectCallback -= OnClientDisconnected;
        NetworkManager.Singleton.OnTransportFailure -= OnTransportFailure;
        NetworkManager.Singleton.OnServerStopped -= OnServerStopped;
        if (NetworkManager.Singleton.SceneManager != null)
        {
            NetworkManager.Singleton.SceneManager.OnLoad -= OnHostSceneLoadStarted;
        }
    }

    private void OnHostSceneLoadStarted(ulong clientId, string sceneName, LoadSceneMode loadSceneMode, AsyncOperation asyncOperation)
    {
        if (NetworkManager.Singleton == null || clientId != NetworkManager.Singleton.LocalClientId)
        {
            return;
        }

        if (string.Equals(sceneName, "Lobby", StringComparison.OrdinalIgnoreCase) ||
            sceneName.EndsWith("/Lobby.unity", StringComparison.OrdinalIgnoreCase))
        {
            hostLobbyLoadOp = asyncOperation;
        }
    }

    private void StopConnectionWatchdog()
    {
        if (connectionWatchdogCoroutine != null)
        {
            StopCoroutine(connectionWatchdogCoroutine);
            connectionWatchdogCoroutine = null;
        }
    }

    private void StopHostLobbyWatchdog()
    {
        if (hostLobbyWatchdogCoroutine != null)
        {
            StopCoroutine(hostLobbyWatchdogCoroutine);
            hostLobbyWatchdogCoroutine = null;
        }
    }

    private IEnumerator HostLobbyLoadWatchdog(float timeoutSeconds, string roomCode)
    {
        float timer = 0f;
        bool updatedSlowStatus = false;
        while (timer < timeoutSeconds)
        {
            if (SceneManager.GetActiveScene().name == "Lobby")
            {
                isHostStartingLobby = false;
                hostLobbyWatchdogCoroutine = null;
                yield break;
            }

            if (!updatedSlowStatus && timer >= 1.5f)
            {
                updatedSlowStatus = true;
                string opState = hostLobbyLoadOp != null
                    ? $"Op={hostLobbyLoadOp.progress * 100f:0}%, Done={hostLobbyLoadOp.isDone}"
                    : "Op=null";
                SetStatus($"Tạo phòng {roomCode} thành công! Đang chuyển Lobby ({opState})...", Color.yellow);
            }

            timer += Time.unscaledDeltaTime;
            yield return null;
        }

        hostLobbyWatchdogCoroutine = null;
        if (SceneManager.GetActiveScene().name != "Lobby" && isHostStartingLobby)
        {
            isHostStartingLobby = false;
            var nm = NetworkManager.Singleton;
            var transport = nm != null ? nm.GetComponent<UnityTransport>() : null;
            string protocol = transport != null ? transport.Protocol.ToString() : "unknown";
            bool isListening = nm != null && nm.IsListening;
            bool isServer = nm != null && nm.IsServer;
            bool sceneMgmt = nm != null && nm.NetworkConfig != null && nm.NetworkConfig.EnableSceneManagement;
            string opState = hostLobbyLoadOp != null
                ? $"Op={hostLobbyLoadOp.progress * 100f:0}%, Done={hostLobbyLoadOp.isDone}"
                : "Op=null";

            Debug.LogError(
                $"[HOST ERROR] Scene 'Lobby' không chuyển sau {timeoutSeconds:0}s | RoomCode={roomCode} | LoadStatus={lastHostLoadStatus} | {opState} | ActiveScene={SceneManager.GetActiveScene().name} | IsListening={isListening} | IsServer={isServer} | EnableSceneManagement={sceneMgmt} | Protocol={protocol}");

            SetStatus(
                $"Vào Lobby thất bại sau {timeoutSeconds:0}s (LoadStatus={lastHostLoadStatus}, {opState}, Listening={isListening}, Protocol={protocol}).",
                Color.red);

            UnregisterNetworkCallbacks();
            if (nm != null && nm.IsListening)
            {
                nm.Shutdown();
            }
            _ = RoomManager.CloseCurrentRoomAsync();
        }
    }

    private void OnTransportFailure()
    {
        var nm = NetworkManager.Singleton;
        bool wasConnectingClient = isConnecting && !isHostCreatingSession;
        bool wasCreatingHost = isHostCreatingSession;
        bool wasStartingHost = isHostStartingLobby;
        ClientConnectStage failedStage = clientConnectStage;
        if (wasCreatingHost || wasStartingHost)
        {
            hostTransportFailed = true;
            // Khi đang trong vòng retry tự động ở StartHost(), chỉ đánh dấu cờ để vòng lặp tự xử lý/thử lại
            if (wasCreatingHost)
            {
                Debug.LogWarning("[HOST] OnTransportFailure fired trong pha khởi tạo Host (sẽ tự dọn dẹp/thử lại).");
                return;
            }
        }

        string relayStatus = "Unknown";
        var transport = nm != null ? nm.GetComponent<UnityTransport>() : null;
        if (transport != null)
        {
            RelayConnectionStatus status = GetRelayStatusSafe(transport, out bool driverCreated);
            relayStatus = driverCreated ? status.ToString() : "Disposed";
        }

        isConnecting = false;
        isHostCreatingSession = false;
        isHostStartingLobby = false;
        clientConnectStage = ClientConnectStage.None;
        StopConnectionWatchdog();
        StopHostLobbyWatchdog();

        string relayCode = activeClientSession != null ? activeClientSession.relayJoinCode : RoomManager.CurrentRoomCode;
        string region = activeClientSession?.clientJoinAllocation != null ? activeClientSession.clientJoinAllocation.Region : "unknown";
        Debug.LogError(
            $"[NETWORK ERROR] OnTransportFailure fired! WasConnectingClient={wasConnectingClient} | WasCreatingHost={wasCreatingHost} | WasStartingHost={wasStartingHost} | Stage={failedStage} | Room={activeTargetRoomCode} | JoinCode={relayCode} | Region={region} | RelayStatus={relayStatus} | ActiveScene={SceneManager.GetActiveScene().name}");

        if (SceneManager.GetActiveScene().name == "MainMenu" && (wasConnectingClient || wasStartingHost))
        {
            UnregisterNetworkCallbacks();
            if (nm != null && nm.IsListening && !nm.ShutdownInProgress)
            {
                nm.Shutdown();
            }
            _ = RoomManager.CloseCurrentRoomAsync();

            if (wasConnectingClient)
            {
                SetStatus(
                    $"Lỗi Relay khi vào phòng '{activeTargetRoomCode}' (JoinCode={relayCode}, Status={relayStatus}, Region={region}). Relay của Host đã mất hoặc mạng UDP bị gián đoạn.",
                    Color.red);
            }
            else
            {
                SetStatus($"Lỗi Transport/Relay trên Host trước khi vào Lobby (Status={relayStatus}). Vui lòng thử tạo lại phòng.", Color.red);
            }
        }
    }

    private void OnServerStopped(bool isHost)
    {
        if (isHostCreatingSession)
        {
            hostTransportFailed = true;
            Debug.LogWarning("[HOST] OnServerStopped fired trong pha khởi tạo Host.");
            return;
        }
        if (!isHostStartingLobby) return;
        hostTransportFailed = true;
        isConnecting = false;
        isHostCreatingSession = false;
        isHostStartingLobby = false;
        StopHostLobbyWatchdog();
        Debug.LogError("[HOST ERROR] OnServerStopped fired trước khi vào được scene Lobby!");
        UnregisterNetworkCallbacks();
        _ = RoomManager.CloseCurrentRoomAsync();
        SetStatus("Host đã bị dừng trước khi vào Lobby (OnServerStopped).", Color.red);
    }

    private IEnumerator ClientConnectionTimeoutWatchdog(float timeoutSeconds)
    {
        float timer = 0f;
        while (isConnecting && timer < timeoutSeconds)
        {
            timer += Time.unscaledDeltaTime;
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsConnectedClient)
            {
                connectionWatchdogCoroutine = null;
                yield break;
            }
            yield return null;
        }

        connectionWatchdogCoroutine = null;
        if (isConnecting && (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsConnectedClient))
        {
            ClientConnectStage failedStage = clientConnectStage;
            clientConnectStage = ClientConnectStage.None;
            isConnecting = false;

            string disconnectReason = NetworkManager.Singleton != null ? NetworkManager.Singleton.DisconnectReason : string.Empty;
            var transport = NetworkManager.Singleton != null ? NetworkManager.Singleton.GetComponent<UnityTransport>() : null;
            string protocol = transport != null ? transport.Protocol.ToString() : "unknown";
            string relayCode = activeClientSession != null ? activeClientSession.relayJoinCode : string.Empty;
            bool usesRelay = activeClientSession != null && activeClientSession.usesRelay;

            Debug.LogError(
                $"[CLIENT ERROR] Connection Timeout sau {timeoutSeconds:0}s | Stage={failedStage} | RoomCode={activeTargetRoomCode} | UsesRelay={usesRelay} | RelayJoinCode={relayCode} | TransportProtocol={protocol} | DisconnectReason='{disconnectReason}'");

            string detailMsg = string.IsNullOrEmpty(disconnectReason)
                ? $"Kết nối quá thời gian chờ tại bước {failedStage} (RelayCode={relayCode}, Protocol={protocol}). Kiểm tra mạng hoặc Host."
                : $"Kết nối quá thời gian chờ tại bước {failedStage}: {disconnectReason}";

            SetStatus(detailMsg, Color.red);

            UnregisterNetworkCallbacks();
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
            {
                NetworkManager.Singleton.Shutdown();
            }
            _ = RoomManager.CloseCurrentRoomAsync();
        }
    }

    private void OnClientConnected(ulong clientId)
    {
        if (NetworkManager.Singleton != null && clientId == NetworkManager.Singleton.LocalClientId)
        {
            isConnecting = false;
            clientConnectStage = ClientConnectStage.Connected;
            StopConnectionWatchdog();

            if (!NetworkManager.Singleton.IsServer)
            {
                Debug.Log($"[CLIENT 9/10] Netcode OnClientConnected fired | LocalClientId={clientId} | IsConnectedClient={NetworkManager.Singleton.IsConnectedClient}");
                Debug.Log($"[CLIENT 10/10] Đang đồng bộ Scene Lobby từ Host (EnableSceneManagement={NetworkManager.Singleton.NetworkConfig.EnableSceneManagement})...");
            }

            SetStatus("Kết nối thành công! Đang chuyển vào Lobby...", Color.green);
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (NetworkManager.Singleton != null && clientId == NetworkManager.Singleton.LocalClientId)
        {
            bool wasConnecting = isConnecting;
            ClientConnectStage failedStage = clientConnectStage;
            clientConnectStage = ClientConnectStage.None;
            isConnecting = false;
            StopConnectionWatchdog();

            string disconnectReason = NetworkManager.Singleton.DisconnectReason;
            Debug.LogWarning(
                $"[CLIENT ERROR] OnClientDisconnected | ClientId={clientId} | WasConnecting={wasConnecting} | Stage={failedStage} | RoomCode={activeTargetRoomCode} | Reason='{disconnectReason}'");

            if (wasConnecting)
            {
                UnregisterNetworkCallbacks();
                _ = RoomManager.CloseCurrentRoomAsync();
                string msg = string.IsNullOrEmpty(disconnectReason)
                    ? $"Không thể hoàn tất kết nối tại bước {failedStage}. Host có thể đã đóng phòng hoặc Relay bị từ chối."
                    : $"Kết nối bị từ chối ({failedStage}): {disconnectReason}";
                SetStatus(msg, Color.red);
            }
            else
            {
                SetStatus(
                    string.IsNullOrEmpty(disconnectReason)
                        ? "Mất kết nối hoặc bị ngắt kết nối khỏi Host."
                        : $"Mất kết nối khỏi Host: {disconnectReason}",
                    Color.red);
            }
        }
    }
}
