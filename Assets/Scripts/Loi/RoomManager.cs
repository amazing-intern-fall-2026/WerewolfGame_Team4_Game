using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

/// <summary>
/// Quản lý việc tạo, tra cứu và duy trì phòng chơi (Lobby) 6 chữ số.
/// Hỗ trợ cả 2 chế độ:
/// 1. Local/MPPM Hub (qua Shared Registry giữa các process trên cùng máy/LAN)
/// 2. UGS Cloud (Unity Lobby Service & Relay nếu đã kích hoạt trên Unity Dashboard)
/// </summary>
public static class RoomManager
{
    public const int ROOM_CODE_LENGTH = 6;
    public const int DEFAULT_MAX_PLAYERS = 10;
    public const ushort BASE_PORT = 7777;

    public static string CurrentRoomCode { get; set; }
    public static string CurrentVoiceChannelId { get; set; }
    public static string CurrentLobbyId { get; set; } // UGS Lobby Id nếu có
    public static bool IsHostOfCurrentRoom { get; set; }
    public static Allocation CurrentHostAllocation { get; private set; }
    public static JoinAllocation CurrentClientJoinAllocation { get; private set; }
    private static CancellationTokenSource heartbeatCts;
    private static string cachedRelayRegion;

    public static void InvalidateCachedRelayRegion()
    {
        cachedRelayRegion = null;
    }

    private static readonly string SharedRegistryFilePath = Path.Combine(Path.GetTempPath(), "Werewolf_LocalLobbies.json");
    private static readonly object FileLock = new object();

    [Serializable]
    public class RoomSessionData
    {
        public string roomCode;
        public string sessionId;
        public string hostAddress;
        public ushort hostPort;
        public string voiceChannelId;
        public string relayJoinCode;
        public string relayProtocol = "dtls";
        public bool usesRelay;
        public int currentPlayers;
        public int maxPlayers;
        public long lastHeartbeat;
        public bool isClosed;
        public string errorStage;
        public string errorMessage;

        [NonSerialized] public Allocation hostAllocation;
        [NonSerialized] public JoinAllocation clientJoinAllocation;
    }

    [Serializable]
    private class RegistryWrapper
    {
        public List<RoomSessionData> rooms = new List<RoomSessionData>();
    }

    // =========================================================
    // 1. SINH VÀ VALIDATE MÃ PHÒNG 6 CHỮ SỐ
    // =========================================================

    /// <summary>
    /// Sinh mã phòng ngẫu nhiên gồm chính xác 6 chữ số (000000 - 999999).
    /// Giữ nguyên dạng string (bảo toàn số 0 ở đầu, ví dụ "004281").
    /// </summary>
    public static string GenerateRoomCode()
    {
        var rand = new System.Random();
        string code;
        int attempts = 0;

        do
        {
            code = rand.Next(0, 1000000).ToString("D6");
            attempts++;
        }
        while (IsRoomCodeActiveInLocalRegistry(code) && attempts < 100);

        return code;
    }

    /// <summary>
    /// Kiểm tra định dạng mã phòng có đúng 6 chữ số không.
    /// </summary>
    public static bool IsValidRoomCode(string code)
    {
        if (string.IsNullOrEmpty(code) || code.Length != ROOM_CODE_LENGTH)
            return false;

        for (int i = 0; i < code.Length; i++)
        {
            if (!char.IsDigit(code[i]))
                return false;
        }

        return true;
    }

    // =========================================================
    // 2. TÌM CỔNG UDP KHẢ DỤNG CHO HOST (TRÁNH XUNG ĐỘT TRÊN CÙNG MÁY)
    // =========================================================

    public static bool IsPortInUse(ushort port)
    {
        // 1. Kiểm tra xem port có đang được đăng ký bởi phòng nào còn active trong Local Registry không
        var wrapper = LoadRegistry();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var room in wrapper.rooms)
        {
            if (!room.isClosed && room.hostPort == port && room.roomCode != CurrentRoomCode)
            {
                // Nếu phòng còn hoạt động trong vòng 5 phút
                if (now - room.lastHeartbeat < 300)
                {
                    return true;
                }
            }
        }

        // 2. Thử bind socket thực tế với ExclusiveAddressUse trên cả 127.0.0.1 và Any
        try
        {
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            }
            using (var socket2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket2.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
                socket2.Bind(new IPEndPoint(IPAddress.Any, port));
            }
            return false; // Cổng hoàn toàn rảnh
        }
        catch
        {
            return true; // Cổng đã bị chiếm
        }
    }

    public static ushort GetAvailableUdpPort(ushort startingPort = BASE_PORT)
    {
        for (ushort port = startingPort; port < startingPort + 100; port++)
        {
            if (!IsPortInUse(port))
            {
                return port;
            }
        }
        return startingPort;
    }

    // =========================================================
    // 3. ĐĂNG KÝ VÀ QUẢN LÝ PHÒNG (HOST)
    // =========================================================

    public static RoomSessionData CreateLocalRoomSession(int maxPlayers = DEFAULT_MAX_PLAYERS)
    {
        string roomCode = GenerateRoomCode();
        ushort hostPort = GetAvailableUdpPort(BASE_PORT);
        string sessionId = "sess-" + roomCode + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        string voiceChannel = "ww-" + roomCode + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        var sessionData = new RoomSessionData
        {
            roomCode = roomCode,
            sessionId = sessionId,
            hostAddress = "127.0.0.1",
            hostPort = hostPort,
            voiceChannelId = voiceChannel,
            relayJoinCode = string.Empty,
            currentPlayers = 1,
            maxPlayers = maxPlayers,
            lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            isClosed = false
        };

        CurrentRoomCode = roomCode;
        CurrentVoiceChannelId = voiceChannel;
        IsHostOfCurrentRoom = true;

        RegisterRoomInLocalRegistry(sessionData);
        return sessionData;
    }

    public static Task<RoomSessionData> CreateRoomSessionAsync(int maxPlayers = DEFAULT_MAX_PLAYERS)
    {
        return CreateRoomSessionAsync(maxPlayers, deferLobbyPublish: false);
    }

    public static async Task<RoomSessionData> CreateRoomSessionAsync(int maxPlayers, bool deferLobbyPublish)
    {
        // 0. Nếu đang còn giữ Lobby cũ, đóng sạch sẽ trước khi tạo mới để tránh lỗi "Player already in lobby"
        if (!string.IsNullOrEmpty(CurrentLobbyId))
        {
            await CloseCurrentRoomAsync();
        }
        else
        {
            StopHeartbeat();
            CurrentRoomCode = null;
            CurrentVoiceChannelId = null;
            IsHostOfCurrentRoom = false;
            CurrentHostAllocation = null;
            CurrentClientJoinAllocation = null;
        }

        bool servicesInitialized = UnityServices.State == ServicesInitializationState.Initialized;
        bool isSignedIn = servicesInitialized && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;

        string roomCode = GenerateRoomCode();
        // Chế độ Relay không cần bind cổng local UDP 7777..7877, tránh quét socket gây trễ
        ushort hostPort = (servicesInitialized && isSignedIn) ? BASE_PORT : GetAvailableUdpPort(BASE_PORT);
        string sessionId = "sess-" + roomCode + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        string voiceChannel = "ww-" + roomCode + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        var sessionData = new RoomSessionData
        {
            roomCode = roomCode,
            sessionId = sessionId,
            hostAddress = "127.0.0.1",
            hostPort = hostPort,
            voiceChannelId = voiceChannel,
            relayJoinCode = string.Empty,
            relayProtocol = "dtls",
            usesRelay = false,
            currentPlayers = 1,
            maxPlayers = maxPlayers,
            lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            isClosed = false
        };

        CurrentRoomCode = roomCode;
        CurrentVoiceChannelId = voiceChannel;
        IsHostOfCurrentRoom = true;
        CurrentHostAllocation = null;
        CurrentClientJoinAllocation = null;

        Debug.Log($"[HOST 1/7] Unity Services initialized = {servicesInitialized} (State={UnityServices.State})");
        Debug.Log($"[HOST 2/7] Authentication status = {(isSignedIn ? "Success" : "NotSignedIn")} | PlayerId={(isSignedIn ? AuthenticationService.Instance.PlayerId : "none")}");

        if (!servicesInitialized || !isSignedIn)
        {
            if (Application.isMobilePlatform)
            {
                sessionData.isClosed = true;
                sessionData.errorStage = !servicesInitialized ? "UnityServicesInit" : "Authentication";
                sessionData.errorMessage = !servicesInitialized
                    ? "Chưa khởi tạo Unity Services để tạo phòng trực tuyến."
                    : "Chưa xác thực người chơi (Authentication) để tạo phòng trực tuyến.";
                await CloseCurrentRoomAsync();
                Debug.LogError($"[HOST ERROR] Dừng tạo phòng tại bước {sessionData.errorStage}: {sessionData.errorMessage}");
                return sessionData;
            }

            // Chỉ dùng Local Direct Registry khi test offline/MPPM không bật UGS trên PC Editor
            Debug.LogWarning("[HOST] UGS chưa đăng nhập -> chạy chế độ Local Direct (chỉ hỗ trợ trên cùng máy / MPPM).");
            RegisterRoomInLocalRegistry(sessionData);
            return sessionData;
        }

        // BƯỚC 3 & 4: Tạo Unity Relay Allocation và Relay Join Code TRƯỚC khi đăng Lobby
        try
        {
            int maxRelayConnections = Mathf.Max(1, maxPlayers - 1);
            Allocation allocation = null;
            if (!string.IsNullOrEmpty(cachedRelayRegion))
            {
                try
                {
                    allocation = await RelayService.Instance.CreateAllocationAsync(maxRelayConnections, cachedRelayRegion);
                }
                catch (Exception regionEx)
                {
                    Debug.LogWarning($"[HOST] Region cache '{cachedRelayRegion}' thất bại ({regionEx.Message}), tự động chọn lại region tối ưu...");
                    cachedRelayRegion = null;
                }
            }
            if (allocation == null)
            {
                allocation = await RelayService.Instance.CreateAllocationAsync(maxRelayConnections);
            }
            if (allocation == null)
            {
                throw new InvalidOperationException("RelayService.CreateAllocationAsync trả về null.");
            }
            if (!string.IsNullOrEmpty(allocation.Region))
            {
                cachedRelayRegion = allocation.Region;
            }

            Debug.Log($"[HOST 3/7] Relay Allocation created | AllocationId={allocation.AllocationId} | Region={allocation.Region} | MaxConnections={maxRelayConnections}");

            string relayJoinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);
            if (string.IsNullOrWhiteSpace(relayJoinCode))
            {
                throw new InvalidOperationException("RelayService.GetJoinCodeAsync trả về rỗng.");
            }

            Debug.Log($"[HOST 4/7] Relay Join Code generated | RoomCode={roomCode} | RelayJoinCode={relayJoinCode}");

            sessionData.hostAllocation = allocation;
            sessionData.relayJoinCode = relayJoinCode;
            sessionData.relayProtocol = "dtls";
            sessionData.usesRelay = true;
            CurrentHostAllocation = allocation;
        }
        catch (Exception relayEx)
        {
            sessionData.isClosed = true;
            sessionData.errorStage = "RelayAllocation";
            sessionData.errorMessage = $"Không thể tạo Unity Relay Allocation: {relayEx.Message}";
            Debug.LogError($"[HOST ERROR] Thất bại bước RelayAllocation: {relayEx}");
            await CloseCurrentRoomAsync();
            return sessionData;
        }

        if (deferLobbyPublish)
        {
            return sessionData;
        }

        return await PublishLobbyForSessionAsync(sessionData);
    }

    /// <summary>
    /// Đăng Lobby lên UGS sau khi Host đã cấu hình Transport và gọi StartHost()
    /// để UnityTransport kịp bind DTLS Relay trước khi Client thấy RoomCode/RelayJoinCode.
    /// </summary>
    public static async Task<RoomSessionData> PublishLobbyForSessionAsync(RoomSessionData sessionData)
    {
        if (sessionData == null || sessionData.isClosed)
        {
            return sessionData;
        }

        if (!sessionData.usesRelay)
        {
            RegisterRoomInLocalRegistry(sessionData);
            return sessionData;
        }

        // BƯỚC 5: Tạo Unity Lobby chứa RoomCode và RelayJoinCode đã tạo
        try
        {
            var options = new CreateLobbyOptions
            {
                IsPrivate = false,
                Data = new Dictionary<string, DataObject>
                {
                    { "RoomCode", new DataObject(DataObject.VisibilityOptions.Public, sessionData.roomCode, DataObject.IndexOptions.S1) },
                    { "VoiceChannelId", new DataObject(DataObject.VisibilityOptions.Public, sessionData.voiceChannelId) },
                    { "HostPort", new DataObject(DataObject.VisibilityOptions.Public, sessionData.hostPort.ToString()) },
                    { "RelayJoinCode", new DataObject(DataObject.VisibilityOptions.Public, sessionData.relayJoinCode) },
                    { "RelayProtocol", new DataObject(DataObject.VisibilityOptions.Public, sessionData.relayProtocol) }
                }
            };

            Lobby lobby = await LobbyService.Instance.CreateLobbyAsync("Werewolf_" + sessionData.roomCode, sessionData.maxPlayers, options);
            CurrentLobbyId = lobby.Id;
            sessionData.sessionId = lobby.Id;

            string dataKeys = options.Data != null ? string.Join(", ", options.Data.Keys) : "none";
            Debug.Log($"[HOST 5/7] Lobby created | LobbyId={lobby.Id} | RoomCode={sessionData.roomCode} | RelayJoinCode={sessionData.relayJoinCode} | Keys=[{dataKeys}]");

            StartHeartbeat(lobby.Id);
        }
        catch (Exception lobbyEx)
        {
            sessionData.isClosed = true;
            sessionData.errorStage = "LobbyCreate";
            sessionData.errorMessage = $"Không thể tạo Unity Lobby: {lobbyEx.Message}";
            Debug.LogError($"[HOST ERROR] Thất bại bước LobbyCreate: {lobbyEx}");
            await CloseCurrentRoomAsync();
            return sessionData;
        }

        // Lưu thêm vào Local Registry (kèm RelayJoinCode để MPPM trên cùng PC cũng dùng đúng luồng Relay)
        RegisterRoomInLocalRegistry(sessionData);
        return sessionData;
    }

    public static async Task UpdateHostPortInLobbyAsync(ushort newPort)
    {
        if (string.IsNullOrEmpty(CurrentLobbyId) || !IsHostOfCurrentRoom)
            return;

        try
        {
            if (UnityServices.State == ServicesInitializationState.Initialized &&
                AuthenticationService.Instance != null &&
                AuthenticationService.Instance.IsSignedIn)
            {
                var updateOptions = new UpdateLobbyOptions
                {
                    Data = new Dictionary<string, DataObject>
                    {
                        { "HostPort", new DataObject(DataObject.VisibilityOptions.Public, newPort.ToString()) }
                    }
                };
                await LobbyService.Instance.UpdateLobbyAsync(CurrentLobbyId, updateOptions);
                Debug.Log($"[RoomManager] Đã cập nhật HostPort={newPort} lên UGS Lobby {CurrentLobbyId}");
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[RoomManager] Lỗi khi cập nhật HostPort lên UGS Lobby: {ex.Message}");
        }
    }

    // =========================================================
    // 4. TRA CỨU PHÒNG (CLIENT)
    // =========================================================

    public static async Task<RoomLookupResult> LookupRoomAsync(string rawRoomCode)
    {
        string roomCode = rawRoomCode?.Trim();
        Debug.Log($"[CLIENT] RoomCode nhập vào: '{roomCode}'");

        if (!IsValidRoomCode(roomCode))
        {
            Debug.LogWarning($"[CLIENT ERROR] RoomCode '{roomCode}' sai định dạng (phải gồm đúng 6 chữ số).");
            return new RoomLookupResult
            {
                success = false,
                failedStage = "ValidateRoomCode",
                errorMessage = "Mã phòng không đúng định dạng (phải gồm đúng 6 chữ số)."
            };
        }

        // 1. Kiểm tra Local Registry cho chế độ offline/test nội bộ trên cùng máy (khi không dùng Relay)
        RoomSessionData localRoom = GetRoomFromLocalRegistry(roomCode);
        if (localRoom != null && !localRoom.usesRelay)
        {
            if (localRoom.isClosed)
            {
                return new RoomLookupResult
                {
                    success = false,
                    failedStage = "LocalRoomClosed",
                    errorMessage = "Phòng này đã đóng hoặc kết thúc."
                };
            }

            if (localRoom.currentPlayers >= localRoom.maxPlayers)
            {
                return new RoomLookupResult
                {
                    success = false,
                    failedStage = "LocalRoomFull",
                    errorMessage = "Phòng đã đầy người chơi."
                };
            }

            Debug.Log($"[CLIENT] Tìm thấy phòng Local Direct '{roomCode}' (Port: {localRoom.hostPort})");
            return new RoomLookupResult
            {
                success = true,
                sessionData = localRoom
            };
        }

        bool servicesInitialized = UnityServices.State == ServicesInitializationState.Initialized;
        bool isSignedIn = servicesInitialized && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        Debug.Log($"[CLIENT 1/10] Unity Services initialized = {servicesInitialized}");
        Debug.Log($"[CLIENT 2/10] Authentication status = {(isSignedIn ? "Success" : "Failure")} | PlayerId={(isSignedIn ? AuthenticationService.Instance.PlayerId : "none")}");

        if (!servicesInitialized || !isSignedIn)
        {
            return new RoomLookupResult
            {
                success = false,
                failedStage = !servicesInitialized ? "UnityServicesInit" : "Authentication",
                errorMessage = !servicesInitialized
                    ? "Lỗi ở bước khởi tạo Unity Services. Vui lòng kiểm tra kết nối mạng."
                    : "Lỗi ở bước xác thực người chơi (Authentication). Vui lòng đăng nhập lại."
            };
        }

        // Nếu đang kẹt trong Lobby cũ, rời trước khi tìm/vào Lobby mới
        if (!string.IsNullOrEmpty(CurrentLobbyId))
        {
            await CloseCurrentRoomAsync();
        }

        // 2. Tìm Unity Lobby theo RoomCode (S1 EQ roomCode)
        Lobby foundLobby = null;
        string lastFailureReason = null;
        try
        {
            Debug.Log($"[CLIENT] Đang truy vấn UGS Lobby với Filter S1 EQ '{roomCode}'...");
            var queryOptions = new QueryLobbiesOptions
            {
                Count = 10,
                Filters = new List<QueryFilter>
                {
                    new QueryFilter(QueryFilter.FieldOptions.S1, roomCode, QueryFilter.OpOptions.EQ)
                }
            };

            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                QueryResponse response = await LobbyService.Instance.QueryLobbiesAsync(queryOptions);
                int resultCount = response?.Results?.Count ?? 0;
                Debug.Log($"[CLIENT] Số Lobby nhận được: {resultCount} (Lần thử {attempt}/{maxAttempts})");

                if (response != null && response.Results != null && response.Results.Count > 0)
                {
                    foundLobby = response.Results[0];
                    break;
                }

                if (attempt < maxAttempts)
                {
                    int delayMs = 350 * attempt;
                    await Task.Delay(delayMs);
                }
            }
        }
        catch (Exception queryEx)
        {
            lastFailureReason = $"Ngoại lệ khi tìm Lobby: {queryEx.Message}";
            Debug.LogWarning($"[CLIENT ERROR] Thất bại bước LobbyLookup: {lastFailureReason}");
            return new RoomLookupResult
            {
                success = false,
                failedStage = "LobbyLookup",
                errorMessage = $"Lỗi khi tìm phòng '{roomCode}' trên máy chủ Lobby: {queryEx.Message}"
            };
        }

        if (foundLobby == null)
        {
            lastFailureReason = $"Không tìm thấy phòng với mã '{roomCode}'.";
            Debug.LogWarning($"[CLIENT ERROR] Thất bại bước LobbyLookup: {lastFailureReason}");
            return new RoomLookupResult
            {
                success = false,
                failedStage = "LobbyLookup",
                errorMessage = $"Không tìm thấy phòng với mã '{roomCode}'. Vui lòng kiểm tra lại!"
            };
        }

        Debug.Log($"[CLIENT 3/10] Lobby found | LobbyId={foundLobby.Id} | RoomCode={roomCode} | Slots={foundLobby.AvailableSlots}/{foundLobby.MaxPlayers} | IsLocked={foundLobby.IsLocked}");

        if (foundLobby.IsLocked)
        {
            return new RoomLookupResult
            {
                success = false,
                failedStage = "LobbyLocked",
                errorMessage = "Phòng đang bị khóa hoặc trận đấu đã bắt đầu."
            };
        }

        if (foundLobby.AvailableSlots <= 0)
        {
            return new RoomLookupResult
            {
                success = false,
                failedStage = "LobbyFull",
                errorMessage = "Phòng đã đầy người chơi."
            };
        }

        // 3. Tham gia Unity Lobby bằng JoinLobbyByIdAsync
        Lobby joinedLobby;
        try
        {
            joinedLobby = await LobbyService.Instance.JoinLobbyByIdAsync(foundLobby.Id);
            CurrentLobbyId = joinedLobby.Id;
            IsHostOfCurrentRoom = false;
            Debug.Log($"[CLIENT 4/10] Lobby joined | LobbyId={joinedLobby.Id} | Players={joinedLobby.Players?.Count ?? 0}/{joinedLobby.MaxPlayers}");
        }
        catch (LobbyServiceException lobbyJoinEx) when (
            lobbyJoinEx.Reason == LobbyExceptionReason.LobbyConflict ||
            lobbyJoinEx.Reason == LobbyExceptionReason.Conflict ||
            (lobbyJoinEx.Message != null && lobbyJoinEx.Message.IndexOf("already", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            joinedLobby = await LobbyService.Instance.GetLobbyAsync(foundLobby.Id);
            CurrentLobbyId = joinedLobby.Id;
            IsHostOfCurrentRoom = false;
            Debug.Log($"[CLIENT 4/10] Lobby already joined -> refreshed | LobbyId={joinedLobby.Id}");
        }
        catch (Exception joinLobbyEx)
        {
            Debug.LogError($"[CLIENT ERROR] Thất bại bước LobbyJoin: {joinLobbyEx}");
            return new RoomLookupResult
            {
                success = false,
                failedStage = "LobbyJoin",
                errorMessage = $"Không thể tham gia Lobby '{roomCode}': {joinLobbyEx.Message}"
            };
        }

        // 4. Đọc đúng RelayJoinCode từ dữ liệu Lobby (tuyệt đối không nhầm với RoomCode 6 số)
        string voiceChannel = joinedLobby.Data != null && joinedLobby.Data.ContainsKey("VoiceChannelId")
            ? joinedLobby.Data["VoiceChannelId"].Value
            : "ww-" + roomCode;

        string relayCode = joinedLobby.Data != null && joinedLobby.Data.ContainsKey("RelayJoinCode")
            ? joinedLobby.Data["RelayJoinCode"].Value?.Trim()
            : string.Empty;

        string relayProtocol = joinedLobby.Data != null && joinedLobby.Data.ContainsKey("RelayProtocol")
            ? joinedLobby.Data["RelayProtocol"].Value?.Trim()
            : "dtls";
        if (string.IsNullOrEmpty(relayProtocol)) relayProtocol = "dtls";

        ushort port = BASE_PORT;
        if (joinedLobby.Data != null && joinedLobby.Data.ContainsKey("HostPort"))
        {
            ushort.TryParse(joinedLobby.Data["HostPort"].Value, out port);
        }

        if (string.IsNullOrWhiteSpace(relayCode))
        {
            Debug.LogError($"[CLIENT ERROR] Thất bại bước RelayJoinCode: Lobby {joinedLobby.Id} (RoomCode={roomCode}) không chứa RelayJoinCode.");
            await CloseCurrentRoomAsync();
            return new RoomLookupResult
            {
                success = false,
                failedStage = "RelayJoinCode",
                errorMessage = $"Phòng '{roomCode}' chưa sẵn sàng Relay (thiếu RelayJoinCode từ Host)."
            };
        }

        Debug.Log($"[CLIENT 5/10] Relay Join Code retrieved | RoomCode={roomCode} | RelayJoinCode={relayCode} | Protocol={relayProtocol}");

        // 5. Tham gia Unity Relay bằng JoinAllocationAsync
        JoinAllocation joinAllocation;
        try
        {
            joinAllocation = await RelayService.Instance.JoinAllocationAsync(relayCode);
            if (joinAllocation == null)
            {
                throw new InvalidOperationException("RelayService.JoinAllocationAsync trả về null.");
            }
            if (!string.IsNullOrEmpty(joinAllocation.Region))
            {
                cachedRelayRegion = joinAllocation.Region;
            }
            CurrentClientJoinAllocation = joinAllocation;
            Debug.Log($"[CLIENT 6/10] Relay Join Allocation success | AllocationId={joinAllocation.AllocationId} | Region={joinAllocation.Region}");
        }
        catch (Exception relayJoinEx)
        {
            Debug.LogError($"[CLIENT ERROR] Thất bại bước RelayJoinAllocation (RelayJoinCode={relayCode}): {relayJoinEx}");
            await CloseCurrentRoomAsync();
            bool notFound = relayJoinEx.Message != null &&
                (relayJoinEx.Message.IndexOf("join code not found", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 relayJoinEx.Message.IndexOf("Not Found", StringComparison.OrdinalIgnoreCase) >= 0);
            string friendlyMsg = notFound
                ? $"Phòng '{roomCode}' có Relay đã hết hạn hoặc Host bị mất kết nối Relay (JoinCode={relayCode}). Hãy bảo Host tạo phòng mới!"
                : $"Không thể kết nối Relay cho phòng '{roomCode}' (JoinCode={relayCode}): {relayJoinEx.Message}";
            return new RoomLookupResult
            {
                success = false,
                failedStage = "RelayJoinAllocation",
                errorMessage = friendlyMsg
            };
        }

        var cloudSession = new RoomSessionData
        {
            roomCode = roomCode,
            sessionId = joinedLobby.Id,
            hostAddress = string.Empty,
            hostPort = port,
            voiceChannelId = voiceChannel,
            relayJoinCode = relayCode,
            relayProtocol = relayProtocol,
            usesRelay = true,
            clientJoinAllocation = joinAllocation,
            currentPlayers = joinedLobby.Players != null ? joinedLobby.Players.Count : 1,
            maxPlayers = joinedLobby.MaxPlayers,
            lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            isClosed = false
        };

        return new RoomLookupResult
        {
            success = true,
            sessionData = cloudSession
        };
    }

    // =========================================================
    // 5. ĐÓNG PHÒNG VÀ RỜI PHÒNG
    // =========================================================

    public static async Task CloseCurrentRoomAsync()
    {
        StopHeartbeat();

        bool wasHost = IsHostOfCurrentRoom;
        string codeToClose = CurrentRoomCode;
        string lobbyIdToClose = CurrentLobbyId;

        CurrentRoomCode = null;
        CurrentVoiceChannelId = null;
        CurrentLobbyId = null;
        IsHostOfCurrentRoom = false;
        CurrentHostAllocation = null;
        CurrentClientJoinAllocation = null;

        // Xóa / Đánh dấu đóng trong Local Registry nếu là Host
        if (wasHost && !string.IsNullOrEmpty(codeToClose))
        {
            RemoveRoomFromLocalRegistry(codeToClose);
        }

        // Đóng hoặc rời UGS Lobby nếu có LobbyId
        if (!string.IsNullOrEmpty(lobbyIdToClose))
        {
            try
            {
                if (UnityServices.State == ServicesInitializationState.Initialized &&
                    AuthenticationService.Instance != null &&
                    AuthenticationService.Instance.IsSignedIn)
                {
                    if (wasHost)
                    {
                        await LobbyService.Instance.DeleteLobbyAsync(lobbyIdToClose);
                        Debug.Log($"[RoomManager] Host đã xóa UGS Lobby {lobbyIdToClose}");
                    }
                    else
                    {
                        await LobbyService.Instance.RemovePlayerAsync(lobbyIdToClose, AuthenticationService.Instance.PlayerId);
                        Debug.Log($"[RoomManager] Client đã rời UGS Lobby {lobbyIdToClose}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[RoomManager] Lỗi khi {(wasHost ? "xóa" : "rời")} UGS Lobby {lobbyIdToClose}: {ex.Message}");
            }
        }
    }

    // =========================================================
    // 5B. HEARTBEAT CHO UGS LOBBY
    // =========================================================

    public static void StartHeartbeat(string lobbyId)
    {
        StopHeartbeat();
        if (string.IsNullOrEmpty(lobbyId))
            return;

        heartbeatCts = new CancellationTokenSource();
        var token = heartbeatCts.Token;
        _ = RunHeartbeatLoopAsync(lobbyId, token);
        Debug.Log($"[RoomManager] Đã bắt đầu Heartbeat cho UGS Lobby {lobbyId}");
    }

    public static void StopHeartbeat()
    {
        if (heartbeatCts != null)
        {
            try
            {
                heartbeatCts.Cancel();
            }
            catch { }
            heartbeatCts.Dispose();
            heartbeatCts = null;
            Debug.Log("[RoomManager] Đã dừng Heartbeat Lobby.");
        }
    }

    private static async Task RunHeartbeatLoopAsync(string lobbyId, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !string.IsNullOrEmpty(CurrentLobbyId) && CurrentLobbyId == lobbyId && IsHostOfCurrentRoom)
        {
            try
            {
                await Task.Delay(15000, token);
                if (token.IsCancellationRequested) break;

                if (UnityServices.State == ServicesInitializationState.Initialized &&
                    AuthenticationService.Instance != null &&
                    AuthenticationService.Instance.IsSignedIn)
                {
                    await LobbyService.Instance.SendHeartbeatPingAsync(lobbyId);
                    UpdateHeartbeatInLocalRegistry(CurrentRoomCode);
                    Debug.Log($"[RoomManager] Heartbeat ping gửi thành công cho Lobby {lobbyId}");
                }
            }
            catch (TaskCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[RoomManager] Cảnh báo Heartbeat ping cho Lobby {lobbyId}: {ex.Message}");
            }
        }
    }

    public static void UpdateHeartbeatInLocalRegistry(string roomCode)
    {
        if (string.IsNullOrEmpty(roomCode)) return;
        var wrapper = LoadRegistry();
        var room = wrapper.rooms.Find(r => r.roomCode == roomCode);
        if (room != null)
        {
            room.lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveRegistry(wrapper);
        }
    }

    // =========================================================
    // 6. THAO TÁC FILE LOCAL REGISTRY (THREAD-SAFE & MULTI-PROCESS SAFE)
    // =========================================================

    private static RegistryWrapper LoadRegistry()
    {
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(SharedRegistryFilePath))
                    return new RegistryWrapper();

                string json = File.ReadAllText(SharedRegistryFilePath);
                if (string.IsNullOrWhiteSpace(json))
                    return new RegistryWrapper();

                var wrapper = JsonUtility.FromJson<RegistryWrapper>(json);
                return wrapper ?? new RegistryWrapper();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"ROOM MANAGER | Lỗi khi đọc file registry: {ex.Message}");
                return new RegistryWrapper();
            }
        }
    }

    private static void SaveRegistry(RegistryWrapper wrapper)
    {
        lock (FileLock)
        {
            try
            {
                // Dọn dẹp các phòng quá 2 giờ không có hoạt động
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                wrapper.rooms.RemoveAll(r => (now - r.lastHeartbeat > 7200) || r.isClosed);

                string json = JsonUtility.ToJson(wrapper, true);
                File.WriteAllText(SharedRegistryFilePath, json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"ROOM MANAGER | Lỗi khi ghi file registry: {ex.Message}");
            }
        }
    }

    public static void RegisterRoomInLocalRegistry(RoomSessionData data)
    {
        var wrapper = LoadRegistry();
        wrapper.rooms.RemoveAll(r => r.roomCode == data.roomCode);
        wrapper.rooms.Add(data);
        SaveRegistry(wrapper);
        Debug.Log($"ROOM MANAGER | Đã lưu phòng '{data.roomCode}' vào Local Registry (Port: {data.hostPort}, Voice: {data.voiceChannelId})");
    }

    private static RoomSessionData GetRoomFromLocalRegistry(string roomCode)
    {
        var wrapper = LoadRegistry();
        return wrapper.rooms.Find(r => r.roomCode == roomCode && !r.isClosed);
    }

    private static bool IsRoomCodeActiveInLocalRegistry(string roomCode)
    {
        var wrapper = LoadRegistry();
        return wrapper.rooms.Exists(r => r.roomCode == roomCode && !r.isClosed);
    }

    private static void RemoveRoomFromLocalRegistry(string roomCode)
    {
        var wrapper = LoadRegistry();
        var room = wrapper.rooms.Find(r => r.roomCode == roomCode);
        if (room != null)
        {
            room.isClosed = true;
            SaveRegistry(wrapper);
            Debug.Log($"ROOM MANAGER | Đã đóng phòng '{roomCode}' trong Local Registry");
        }
    }

    public static void UpdatePlayerCountInRegistry(string roomCode, int delta)
    {
        if (string.IsNullOrEmpty(roomCode)) return;
        var wrapper = LoadRegistry();
        var room = wrapper.rooms.Find(r => r.roomCode == roomCode);
        if (room != null)
        {
            room.currentPlayers = Mathf.Max(1, room.currentPlayers + delta);
            room.lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveRegistry(wrapper);
        }
    }

    public static void SetPlayerCountInRegistry(string roomCode, int count)
    {
        if (string.IsNullOrEmpty(roomCode)) return;
        var wrapper = LoadRegistry();
        var room = wrapper.rooms.Find(r => r.roomCode == roomCode);
        if (room != null)
        {
            room.currentPlayers = Mathf.Max(1, count);
            room.lastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveRegistry(wrapper);
        }
    }
}

public class RoomLookupResult
{
    public bool success;
    public string failedStage;
    public string errorMessage;
    public RoomManager.RoomSessionData sessionData;
}
