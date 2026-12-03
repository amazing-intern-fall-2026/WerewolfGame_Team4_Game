using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Vivox;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

public class NetworkVoiceManager : MonoBehaviour
{
    private static NetworkVoiceManager _instance;
    public static NetworkVoiceManager Existing => _instance;
    public static NetworkVoiceManager Instance
    {
        get
        {
            if (_instance == null)
            {
                _instance = FindFirstObjectByType<NetworkVoiceManager>();
                if (_instance == null)
                {
                    var go = new GameObject("NetworkVoiceManager");
                    _instance = go.AddComponent<NetworkVoiceManager>();
                }
            }
            return _instance;
        }
        private set => _instance = value;
    }

    public bool IsInitialized { get; private set; }
    public bool IsInLobbyVoice { get; private set; }
    public string CurrentChannelName { get; private set; }

    private bool _isMicrophoneMuted = true;
    public bool IsMicrophoneMuted
    {
        get
        {
            if (IsInitialized && VivoxService.Instance != null && VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized)
            {
                return VivoxService.Instance.IsInputDeviceMuted;
            }
            return _isMicrophoneMuted;
        }
        private set => _isMicrophoneMuted = value;
    }

    private bool _isOutputMuted = false;
    private bool _requestedOutputMuted;
    private UnityEngine.Object _gameplayOwner;
    private bool _gameplayPolicyActive;
    private bool _channelCleanupFailed;
    private bool _gameplayCanTransmit = true, _gameplayCanReceive = true;
    private readonly SemaphoreSlim _channelSwitchLock = new SemaphoreSlim(1, 1);
    private long _channelRevision;
    public bool GameplayCanTransmit => (!_gameplayPolicyActive || _gameplayCanTransmit) && !_channelCleanupFailed;
    public bool GameplayCanReceive => (!_gameplayPolicyActive || _gameplayCanReceive) && !_channelCleanupFailed;
    public bool IsOutputMuted
    {
        get
        {
            if (IsInitialized && VivoxService.Instance != null && VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized)
            {
                return VivoxService.Instance.IsOutputDeviceMuted;
            }
            return _isOutputMuted;
        }
        private set => _isOutputMuted = value;
    }

    public static event Action<bool> OnMicrophoneMuteChanged;
    public static event Action<bool> OnOutputMuteChanged;
    public static event Action<bool> OnLocalSpeakingChanged;
    public static event Action<string, bool> OnParticipantSpeakingChanged;

    private readonly SemaphoreSlim _voiceLock = new SemaphoreSlim(1, 1);
    private Task _ongoingLeaveTask;
    private bool _isJoiningChannel;
    private string _targetJoiningChannelName;
    private bool _isApplicationQuitting;
    private bool _vivoxParticipantEventsHooked;
    private bool _micPermissionPromptedThisSession;
    private bool _isRequestingMicPermission;
    private Task<bool> _ongoingPermissionTask;
    private readonly Dictionary<VivoxParticipant, Action> _participantSpeechHandlers = new Dictionary<VivoxParticipant, Action>();
    private readonly Dictionary<string, bool> _participantSpeakingStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public bool IsLocalSpeaking { get; private set; }

    private async void Awake()
    {
        if (_instance != null && _instance != this)
        {
            Destroy(gameObject);
            return;
        }

        _instance = this;
        DontDestroyOnLoad(gameObject);

        // Mặc định an toàn: Micro luôn TẮT (Muted)
        _isMicrophoneMuted = true;
        _isOutputMuted = false;
    }

    private void Start()
    {
        if (AuthManager.Instance != null)
        {
            AuthManager.Instance.OnAuthStateChanged += OnAuthStateChanged;
            if (AuthManager.Instance.IsSignedIn)
            {
                _ = EnsureInitializedAndLoggedInAsync();
            }
        }
    }

    private void OnDestroy()
    {
        UnhookVivoxParticipantEvents();
        if (AuthManager.Instance != null)
        {
            AuthManager.Instance.OnAuthStateChanged -= OnAuthStateChanged;
        }
    }

    private void OnAuthStateChanged(AuthManager.AuthState state, string playerId, string username)
    {
        bool isSignedIn = state == AuthManager.AuthState.RegisteredUser || state == AuthManager.AuthState.Guest;
        if (isSignedIn)
        {
            Debug.Log("[VOICE] Nhận thông báo xác thực từ AuthManager. Bắt đầu chuẩn bị Vivox...");
            _ = EnsureInitializedAndLoggedInAsync();
        }
        else
        {
            if (VivoxService.Instance != null && VivoxService.Instance.IsLoggedIn)
            {
                _ = VivoxService.Instance.LogoutAsync();
            }
            IsInitialized = false;
        }
    }

    private void OnApplicationQuit()
    {
        _isApplicationQuitting = true;
        Debug.Log("[VOICE] Ứng dụng đang đóng (OnApplicationQuit).");
        CurrentChannelName = null;
        IsInLobbyVoice = false;
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (hasFocus && !_isApplicationQuitting && IsInitialized)
        {
            ConfigureAndroidAudioRoutingForVoice(IsInLobbyVoice);
        }
    }

    /// <summary>
    /// Trên Android, khi Vivox chuyển sang MODE_IN_COMMUNICATION hoặc ngắt kênh thoại,
    /// đảm bảo âm thanh không bị kẹt ở loa thoại trong (earpiece) khi không cắm tai nghe/Bluetooth,
    /// và khôi phục MODE_NORMAL cho STREAM_MUSIC (BGM/SFX) khi không ở trong kênh thoại.
    /// </summary>
    public static void ConfigureAndroidAudioRoutingForVoice(bool voiceChannelActive)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            if (activity == null) return;

            using var audioManager = activity.Call<AndroidJavaObject>("getSystemService", "audio");
            if (audioManager == null) return;

            int sdkInt = 0;
            using (var version = new AndroidJavaClass("android.os.Build$VERSION"))
            {
                sdkInt = version.GetStatic<int>("SDK_INT");
            }

            if (voiceChannelActive)
            {
                bool externalAudioConnected = IsExternalAndroidAudioRouteConnected(audioManager, sdkInt);
                if (!externalAudioConnected)
                {
                    if (sdkInt >= 31)
                    {
                        TrySelectBuiltInSpeakerCommunicationDevice(audioManager);
                    }
                    else
                    {
                        audioManager.Call("setSpeakerphoneOn", true);
                    }

                    TrySetVivoxSpeakerphoneEnabled(true);
                }
            }
            else
            {
                if (sdkInt >= 31)
                {
                    audioManager.Call("clearCommunicationDevice");
                }
                else
                {
                    audioManager.Call("setSpeakerphoneOn", false);
                }

                int mode = audioManager.Call<int>("getMode");
                if (mode != 0) // AudioManager.MODE_NORMAL == 0
                {
                    audioManager.Call("setMode", 0);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VOICE] Không thể cập nhật định tuyến AudioManager Android: {ex.Message}");
        }
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private static bool IsExternalAndroidAudioRouteConnected(AndroidJavaObject audioManager, int sdkInt)
    {
        try
        {
            if (sdkInt >= 23)
            {
                // AudioManager.GET_DEVICES_OUTPUTS == 2
                using var devices = audioManager.Call<AndroidJavaObject>("getDevices", 2);
                int length = devices != null ? devices.Get<int>("length") : 0;
                using var arrayClass = new AndroidJavaClass("java.lang.reflect.Array");
                for (int i = 0; i < length; i++)
                {
                    using var device = arrayClass.CallStatic<AndroidJavaObject>("get", devices, i);
                    if (device == null) continue;
                    int type = device.Call<int>("getType");
                    // WiredHeadset(3), WiredHeadphones(4), BluetoothSco(7), BluetoothA2dp(8), UsbDevice(11), UsbHeadset(22), BleHeadset(26)
                    if (type == 3 || type == 4 || type == 7 || type == 8 || type == 11 || type == 22 || type == 26)
                    {
                        return true;
                    }
                }
                return false;
            }

            return audioManager.Call<bool>("isWiredHeadsetOn") ||
                   audioManager.Call<bool>("isBluetoothScoOn") ||
                   audioManager.Call<bool>("isBluetoothA2dpOn");
        }
        catch
        {
            return false;
        }
    }

    private static void TrySelectBuiltInSpeakerCommunicationDevice(AndroidJavaObject audioManager)
    {
        using var devices = audioManager.Call<AndroidJavaObject>("getAvailableCommunicationDevices");
        if (devices == null) return;
        int size = devices.Call<int>("size");
        for (int i = 0; i < size; i++)
        {
            using var device = devices.Call<AndroidJavaObject>("get", i);
            if (device != null && device.Call<int>("getType") == 2) // AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
            {
                audioManager.Call<bool>("setCommunicationDevice", device);
                return;
            }
        }
    }

    private static void TrySetVivoxSpeakerphoneEnabled(bool enabled)
    {
        try
        {
            using var aclClass = new AndroidJavaClass("com.vivox.sdk.AudioChangeListener");
            using var instance = aclClass.CallStatic<AndroidJavaObject>("getInstance");
            instance?.Call("setSpeakerphoneEnabled", enabled);
        }
        catch
        {
            // Tùy chọn bổ sung nếu Vivox Java AudioChangeListener đã khởi tạo
        }
    }
#endif

    // =========================================================
    // KHỞI TẠO VÀ ĐĂNG NHẬP VIVOX
    // =========================================================

    public async Task<bool> EnsureInitializedAndLoggedInAsync()
    {
        if (_isApplicationQuitting)
        {
            return false;
        }

        try
        {
            if (UnityServices.State != ServicesInitializationState.Initialized)
            {
                Debug.Log("[VOICE] Đang khởi tạo UnityServices...");
                await UnityServices.InitializeAsync();
            }

            if (!AuthenticationService.Instance.IsSignedIn)
            {
                Debug.Log("[VOICE] Chưa đăng nhập Authentication. Chờ người chơi hoàn tất đăng nhập hoặc Chơi ngay...");
                return false;
            }

            if (VivoxService.Instance == null)
            {
                Debug.LogError("[VOICE] VivoxService.Instance là null!");
                return false;
            }

            if (VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                // Yêu cầu quyền Microphone trước khi Vivox mở audio capture stream trên Android
                await EnsureAndroidMicrophonePermissionAsync(forcePrompt: false);
#endif
                Debug.Log("[VOICE] Đang khởi tạo Vivox SDK (InitializeAsync)...");
                var vivoxOptions = new VivoxConfigurationOptions
                {
                    DisableAudioDucking = true
                };
                await VivoxService.Instance.InitializeAsync(vivoxOptions);
            }

            if (!VivoxService.Instance.IsLoggedIn)
            {
                Debug.Log("[VOICE] Đang đăng nhập Vivox (LoginAsync)...");
                await VivoxService.Instance.LoginAsync();
            }

            IsInitialized = (VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized && VivoxService.Instance.IsLoggedIn);
            Debug.Log($"[VOICE] Vivox login thành công. IsInitialized={IsInitialized}");

            if (IsInitialized)
            {
                // Áp dụng trạng thái mute an toàn vào Vivox ngay khi login xong
                if (_isMicrophoneMuted)
                {
                    VivoxService.Instance.MuteInputDevice();
                }
                else
                {
                    VivoxService.Instance.UnmuteInputDevice();
                }

                if (_isOutputMuted)
                {
                    VivoxService.Instance.MuteOutputDevice();
                }
                else
                {
                    VivoxService.Instance.UnmuteOutputDevice();
                }
                HookVivoxParticipantEvents();
                ConfigureAndroidAudioRoutingForVoice(IsInLobbyVoice);
                await EnsureVivoxInputDeviceReadyAsync();
                Debug.Log($"[VOICE] Đã thiết lập trạng thái mute ban đầu cho Vivox: MicMuted={_isMicrophoneMuted}, OutputMuted={_isOutputMuted}");
            }

            return IsInitialized;
        }
        catch (Exception e)
        {
            Debug.LogError($"[VOICE] Khởi tạo Vivox thất bại: {e}");
            return false;
        }
    }

    // =========================================================
    // THAM GIA KÊNH THOẠI (JOIN CHANNEL)
    // =========================================================

    public async void JoinVoiceChannel(string channelName)
    {
        await JoinVoiceChannelAsync(channelName);
    }

    public async Task JoinVoiceChannelAsync(string channelName)
    {
        if (string.IsNullOrEmpty(channelName) || _isApplicationQuitting) return;
        if (IsInLobbyVoice && CurrentChannelName == channelName) return;
        long revision = ++_channelRevision;
        SetMicrophoneMuted(true);
        await _channelSwitchLock.WaitAsync();
        try
        {
            if (revision != _channelRevision || _isApplicationQuitting) return;
            await JoinVoiceChannelCoreAsync(channelName, revision);
        }
        finally { _channelSwitchLock.Release(); }
    }

    private async Task JoinVoiceChannelCoreAsync(string channelName, long revision)
    {
        if (_isApplicationQuitting)
        {
            return;
        }

        if (string.IsNullOrEmpty(channelName))
        {
            Debug.LogError("VOICE | JoinVoiceChannel: channelName rỗng. Không thể join.");
            return;
        }

        // Đảm bảo Vivox đã được khởi tạo và đăng nhập
        if (!IsInitialized || VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized || !VivoxService.Instance.IsLoggedIn)
        {
            Debug.LogWarning($"VOICE | Vivox chưa sẵn sàng. Đang tiến hành khởi tạo/đăng nhập để vào kênh: {channelName}");
            bool ready = await EnsureInitializedAndLoggedInAsync();
            if (!ready)
            {
                Debug.LogWarning($"VOICE | Không thể vào kênh '{channelName}' do Vivox chưa sẵn sàng.");
                return;
            }
        }
        if (revision != _channelRevision || _isApplicationQuitting) return;

        if (IsInLobbyVoice && CurrentChannelName == channelName)
        {
            Debug.Log($"VOICE | Đã ở trong kênh '{channelName}'.");
            return;
        }

        if (_isJoiningChannel && _targetJoiningChannelName == channelName)
        {
            return;
        }

        // Nếu đang ở kênh khác, rời kênh cũ trước theo đúng quy định của Vivox
        if (VivoxService.Instance.ActiveChannels.Count > 0)
        {
            Debug.Log($"VOICE | Đang rời kênh cũ '{CurrentChannelName}' trước khi vào kênh mới '{channelName}'...");
            await LeaveVoiceChannelInternalAsync();
        }
        if (_channelCleanupFailed) return;

        _isJoiningChannel = true;
        _targetJoiningChannelName = channelName;

        try
        {
            Debug.Log($"VOICE | Bắt đầu JoinGroupChannelAsync vào kênh: {channelName}...");
            await VivoxService.Instance.JoinGroupChannelAsync(
                channelName,
                ChatCapability.AudioOnly
            );

            if (revision != _channelRevision || _isApplicationQuitting)
            {
                await LeaveVoiceChannelInternalAsync();
                return;
            }

            CurrentChannelName = channelName;
            IsInLobbyVoice = true;

            // QUY TẮC BẢO MẬT VOICE: Tuyệt đối KHÔNG tự bật micro khi vào kênh thoại!
            // Áp dụng trạng thái người chơi đã chọn (_isMicrophoneMuted mặc định = true)
            SetMicrophoneMuted(_isMicrophoneMuted);
            ApplyOutputMute();
            ConfigureAndroidAudioRoutingForVoice(true);
            _ = EnsureVivoxInputDeviceReadyAsync();

            Debug.Log($"VOICE | Đã tham gia thành công kênh thoại: {channelName}. MicMuted={IsMicrophoneMuted}, OutputMuted={IsOutputMuted}");
        }
        catch (Exception e)
        {
            Debug.LogError($"VOICE | Không vào được kênh '{channelName}': {e.Message}");
            IsInLobbyVoice = false;
        }
        finally
        {
            _isJoiningChannel = false;
            _targetJoiningChannelName = null;
        }
    }

    public void JoinLobbyVoice()
    {
        string channel = CurrentChannelName;
        if (!string.IsNullOrEmpty(channel))
        {
            JoinVoiceChannel(channel);
        }
        else
        {
            Debug.LogWarning("VOICE | JoinLobbyVoice được gọi nhưng chưa có channel ID. Hãy dùng JoinVoiceChannel(channelName) trực tiếp.");
        }
    }

    // =========================================================
    // RỜI KÊNH THOẠI (LEAVE CHANNEL)
    // =========================================================

    public Task LeaveVoiceChannelAsync()
    {
        ++_channelRevision;
        SetMicrophoneMuted(true);
        // Chống race condition: nếu đã có một tác vụ leave đang thực thi, dùng chung tác vụ đó
        if (_ongoingLeaveTask != null && !_ongoingLeaveTask.IsCompleted)
        {
            Debug.Log("[VOICE] Tiến trình rời kênh đang thực thi, chờ tiến trình này hoàn tất...");
            return _ongoingLeaveTask;
        }

        _ongoingLeaveTask = LeaveVoiceChannelSerializedAsync();
        return _ongoingLeaveTask;
    }

    private async Task LeaveVoiceChannelSerializedAsync()
    {
        await _channelSwitchLock.WaitAsync();
        try { await LeaveVoiceChannelInternalAsync(); }
        finally { _channelSwitchLock.Release(); }
    }

    private async Task LeaveVoiceChannelInternalAsync()
    {
        if (_isApplicationQuitting)
        {
            Debug.Log("[VOICE] Ứng dụng đang đóng, bỏ qua gọi LeaveAllChannelsAsync.");
            CurrentChannelName = null;
            IsInLobbyVoice = false;
            _channelCleanupFailed = false;
            return;
        }

        // Kiểm tra trạng thái Vivox SDK thực tế
        if (VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
        {
            Debug.Log("[VOICE] Vivox SDK chưa khởi tạo hoặc đã uninitialized, bỏ qua gọi API LeaveAllChannelsAsync.");
            CurrentChannelName = null;
            IsInLobbyVoice = false;
            _channelCleanupFailed = false;
            return;
        }

        if (!VivoxService.Instance.IsLoggedIn)
        {
            Debug.Log("[VOICE] Vivox chưa đăng nhập, bỏ qua LeaveAllChannelsAsync.");
            CurrentChannelName = null;
            IsInLobbyVoice = false;
            _channelCleanupFailed = false;
            return;
        }

        if (string.IsNullOrEmpty(CurrentChannelName) && !IsInLobbyVoice && VivoxService.Instance.ActiveChannels.Count == 0)
        {
            _channelCleanupFailed = false;
            Debug.Log("[VOICE] Hiện không ở trong kênh thoại nào, không cần gọi LeaveAllChannelsAsync.");
            return;
        }

        _channelCleanupFailed = true;
        try
        {
            Debug.Log($"[VOICE] [1/3] Đang rời kênh thoại Vivox ({CurrentChannelName ?? "Tất cả kênh"})...");
            await VivoxService.Instance.LeaveAllChannelsAsync();
            _channelCleanupFailed = VivoxService.Instance.ActiveChannels.Count > 0;
            Debug.Log("[VOICE] [1/3] Đã rời kênh thoại Vivox thành công.");
        }
        catch (OperationCanceledException oce)
        {
            Debug.Log($"[VOICE] Thao tác rời kênh bị hủy (SDK đang uninitialize hoặc ứng dụng đang tắt): {oce.Message}");
        }
        catch (Exception e)
        {
            if (e.Message.Contains("uninitialized") || e.Message.Contains("Uninitialized"))
            {
                Debug.Log($"[VOICE] Vivox SDK uninitialized trong quá trình rời kênh: {e.Message}");
            }
            else
            {
                Debug.LogWarning($"VOICE | Lỗi khi rời kênh thoại: {e.Message}");
            }
        }
        finally
        {
            CurrentChannelName = null;
            IsInLobbyVoice = false;
            ClearAllParticipantSpeakingStates();
            ConfigureAndroidAudioRoutingForVoice(false);
        }
    }

    public void LeaveVoiceChannel()
    {
        _ = LeaveVoiceChannelAsync();
    }

    // =========================================================
    // ĐĂNG XUẤT VÀ UNINITIALIZE VIVOX (LOGOUT & SHUTDOWN)
    // =========================================================

    /// <summary>
    /// Đăng xuất Vivox sau khi đảm bảo thao tác rời kênh thoại đã hoàn tất.
    /// </summary>
    public async Task LogoutVivoxAsync()
    {
        if (_isApplicationQuitting)
        {
            Debug.Log("[VOICE] Ứng dụng đang đóng, bỏ qua LogoutAsync.");
            return;
        }

        // Đảm bảo kênh thoại đã được rời hoàn tất trước khi Logout
        await LeaveVoiceChannelAsync();

        if (VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
        {
            Debug.Log("[VOICE] Vivox SDK chưa khởi tạo hoặc đã uninitialized, bỏ qua LogoutAsync.");
            return;
        }

        if (!VivoxService.Instance.IsLoggedIn)
        {
            Debug.Log("[VOICE] Vivox chưa đăng nhập hoặc đã đăng xuất trước đó.");
            return;
        }

        try
        {
            Debug.Log("[VOICE] [2/3] Đang đăng xuất Vivox (LogoutAsync)...");
            await VivoxService.Instance.LogoutAsync();
            Debug.Log("[VOICE] [2/3] Đã đăng xuất Vivox thành công.");
        }
        catch (OperationCanceledException oce)
        {
            Debug.Log($"[VOICE] Đăng xuất Vivox bị hủy do SDK teardown: {oce.Message}");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[VOICE] Lỗi khi đăng xuất Vivox: {e.Message}");
        }
    }

    /// <summary>
    /// Uninitialize Vivox SDK an toàn, đưa SDK về trạng thái Uninitialized.
    /// </summary>
    public void UninitializeVivox()
    {
        if (VivoxService.Instance == null)
        {
            return;
        }

        if (VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
        {
            Debug.Log($"[VOICE] Vivox SDK đang ở trạng thái {VivoxService.Instance.InitializationState}, bỏ qua Uninitialize.");
            IsInitialized = false;
            return;
        }

        try
        {
            Debug.Log("[VOICE] [3/3] Đang uninitialize Vivox SDK...");
            UnhookVivoxParticipantEvents();
            VivoxService.Instance.Uninitialize();
            IsInitialized = false;
            CurrentChannelName = null;
            IsInLobbyVoice = false;
            ClearAllParticipantSpeakingStates();
            ConfigureAndroidAudioRoutingForVoice(false);
            Debug.Log("[VOICE] [3/3] Đã uninitialize Vivox SDK hoàn tất.");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[VOICE] Lỗi khi uninitialize Vivox: {e.Message}");
        }
    }

    /// <summary>
    /// Quy trình tắt hoàn chỉnh theo thứ tự chuẩn: Leave Channel → Logout → Uninitialize.
    /// </summary>
    public async Task ShutdownVivoxAsync()
    {
        await _voiceLock.WaitAsync();
        try
        {
            Debug.Log("[VOICE] Bắt đầu quy trình tắt Vivox theo thứ tự: Leave Channel → Logout → Uninitialize");

            // [1/3] Rời kênh
            await LeaveVoiceChannelAsync();

            // [2/3] Đăng xuất
            await LogoutVivoxAsync();

            // [3/3] Uninitialize
            UninitializeVivox();

            Debug.Log("[VOICE] Hoàn tất quy trình tắt Vivox an toàn.");
        }
        finally
        {
            _voiceLock.Release();
        }
    }

    // =========================================================
    // ĐIỀU KHIỂN MICROPHONE (INPUT)
    // =========================================================

    public static bool HasAndroidMicrophonePermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        return Permission.HasUserAuthorizedPermission(Permission.Microphone);
#else
        return true;
#endif
    }

    private Task<bool> EnsureAndroidMicrophonePermissionAsync(bool forcePrompt)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (Permission.HasUserAuthorizedPermission(Permission.Microphone))
        {
            return Task.FromResult(true);
        }

        if (_ongoingPermissionTask != null && !_ongoingPermissionTask.IsCompleted)
        {
            return _ongoingPermissionTask;
        }

        if (!forcePrompt && _micPermissionPromptedThisSession)
        {
            return Task.FromResult(false);
        }

        _micPermissionPromptedThisSession = true;
        _isRequestingMicPermission = true;
        var tcs = new TaskCompletionSource<bool>();
        var callbacks = new PermissionCallbacks();
        callbacks.PermissionGranted += _ =>
        {
            _isRequestingMicPermission = false;
            tcs.TrySetResult(true);
        };
        callbacks.PermissionDenied += _ =>
        {
            _isRequestingMicPermission = false;
            tcs.TrySetResult(false);
        };
        callbacks.PermissionDeniedAndDontAskAgain += _ =>
        {
            _isRequestingMicPermission = false;
            tcs.TrySetResult(false);
        };

        try
        {
            Debug.Log("[VOICE] Đang xin quyền RECORD_AUDIO (Microphone) trên Android...");
            Permission.RequestUserPermission(Permission.Microphone, callbacks);
        }
        catch (Exception ex)
        {
            _isRequestingMicPermission = false;
            Debug.LogWarning($"[VOICE] Không thể hiển thị hộp thoại xin quyền Microphone: {ex.Message}");
            tcs.TrySetResult(false);
        }

        _ongoingPermissionTask = CompletePermissionWithTimeoutAsync(tcs);
        return _ongoingPermissionTask;
#else
        return Task.FromResult(true);
#endif
    }

    private static async Task<bool> CompletePermissionWithTimeoutAsync(TaskCompletionSource<bool> tcs)
    {
        Task finished = await Task.WhenAny(tcs.Task, Task.Delay(15000));
        if (finished == tcs.Task)
        {
            return await tcs.Task;
        }
#if UNITY_ANDROID && !UNITY_EDITOR
        return Permission.HasUserAuthorizedPermission(Permission.Microphone);
#else
        return true;
#endif
    }

    private async Task EnsureVivoxInputDeviceReadyAsync()
    {
        if (!IsInitialized || VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
        {
            return;
        }

        if (!HasAndroidMicrophonePermission())
        {
            return;
        }

        try
        {
            if (VivoxService.Instance.InputDeviceVolume < 0)
            {
                VivoxService.Instance.SetInputDeviceVolume(0);
            }

            var available = VivoxService.Instance.AvailableInputDevices;
            if (available == null || available.Count == 0)
            {
                return;
            }

            var effective = VivoxService.Instance.EffectiveInputDevice;
            var active = VivoxService.Instance.ActiveInputDevice;
            if (effective == null || active == null)
            {
                VivoxInputDevice preferred = available[0];
                for (int i = 0; i < available.Count; i++)
                {
                    var dev = available[i];
                    if (dev != null && !string.IsNullOrEmpty(dev.DeviceName) &&
                        dev.DeviceName.IndexOf("default", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        preferred = dev;
                        break;
                    }
                }
                if (preferred != null)
                {
                    await VivoxService.Instance.SetActiveInputDeviceAsync(preferred);
                    Debug.Log($"[VOICE] Đã chọn thiết bị thu âm mặc định cho Vivox: '{preferred.DeviceName}'");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VOICE] Không thể cấu hình thiết bị Input Vivox: {ex.Message}");
        }
    }

    private async void RequestPermissionAndUnmuteAsync()
    {
        if (_isRequestingMicPermission)
        {
            if (_ongoingPermissionTask != null)
            {
                bool grantedExisting = await _ongoingPermissionTask;
                if (grantedExisting && this != null && !_isApplicationQuitting && GameplayCanTransmit)
                {
                    await EnsureVivoxInputDeviceReadyAsync();
                    SetMicrophoneMuted(false);
                }
            }
            return;
        }

        bool granted = await EnsureAndroidMicrophonePermissionAsync(forcePrompt: true);
        if (this == null || _isApplicationQuitting) return;

        if (granted)
        {
            await EnsureVivoxInputDeviceReadyAsync();
            ConfigureAndroidAudioRoutingForVoice(IsInLobbyVoice);
            if (GameplayCanTransmit)
            {
                SetMicrophoneMuted(false);
            }
        }
        else
        {
            Debug.LogWarning("[VOICE] Người dùng chưa cấp quyền Microphone trên Android -> giữ Micro TẮT.");
            SetMicrophoneMuted(true);
        }
    }

    public void ToggleMicrophone()
    {
        SetMicrophoneMuted(!IsMicrophoneMuted);
    }

    public void SetMicrophoneMuted(bool muted)
    {
        muted |= !GameplayCanTransmit;

        if (!muted && !HasAndroidMicrophonePermission())
        {
            _isMicrophoneMuted = true;
            if (IsInitialized && VivoxService.Instance != null && VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized)
            {
                VivoxService.Instance.MuteInputDevice();
            }
            OnMicrophoneMuteChanged?.Invoke(true);
            RequestPermissionAndUnmuteAsync();
            return;
        }

        _isMicrophoneMuted = muted;

        if (IsInitialized && VivoxService.Instance != null && VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized)
        {
            if (muted)
            {
                VivoxService.Instance.MuteInputDevice();
            }
            else
            {
                VivoxService.Instance.UnmuteInputDevice();
                if (VivoxService.Instance.InputDeviceVolume < 0)
                {
                    VivoxService.Instance.SetInputDeviceVolume(0);
                }
                ConfigureAndroidAudioRoutingForVoice(IsInLobbyVoice);
            }
        }

        bool actualState = IsMicrophoneMuted;
        if (actualState && IsLocalSpeaking)
        {
            IsLocalSpeaking = false;
            OnLocalSpeakingChanged?.Invoke(false);
        }
        Debug.Log($"VOICE | Microphone: {(actualState ? "OFF (MUTED)" : "ON (UNMUTED)")} (Vivox={actualState})");
        OnMicrophoneMuteChanged?.Invoke(actualState);
    }

    public bool IsParticipantSpeaking(string participantKey)
    {
        if (string.IsNullOrWhiteSpace(participantKey)) return false;
        return _participantSpeakingStates.TryGetValue(participantKey.Trim(), out bool speaking) && speaking;
    }

    public void SetParticipantSpeakingState(string participantKey, bool isSelf, bool speaking)
    {
        if (isSelf)
        {
            bool effectiveLocalSpeaking = speaking && !IsMicrophoneMuted;
            if (IsLocalSpeaking != effectiveLocalSpeaking)
            {
                IsLocalSpeaking = effectiveLocalSpeaking;
                OnLocalSpeakingChanged?.Invoke(effectiveLocalSpeaking);
            }
        }

        if (!string.IsNullOrWhiteSpace(participantKey))
        {
            string key = participantKey.Trim();
            bool effectiveSpeaking = speaking && (!isSelf || !IsMicrophoneMuted);
            bool changed = !_participantSpeakingStates.TryGetValue(key, out bool prev) || prev != effectiveSpeaking;
            _participantSpeakingStates[key] = effectiveSpeaking;
            if (changed)
            {
                OnParticipantSpeakingChanged?.Invoke(key, effectiveSpeaking);
            }
        }
    }

    private void HookVivoxParticipantEvents()
    {
        if (_vivoxParticipantEventsHooked || VivoxService.Instance == null) return;
        VivoxService.Instance.ParticipantAddedToChannel += HandleVivoxParticipantAdded;
        VivoxService.Instance.ParticipantRemovedFromChannel += HandleVivoxParticipantRemoved;
        _vivoxParticipantEventsHooked = true;
    }

    private void UnhookVivoxParticipantEvents()
    {
        if (_vivoxParticipantEventsHooked && VivoxService.Instance != null)
        {
            VivoxService.Instance.ParticipantAddedToChannel -= HandleVivoxParticipantAdded;
            VivoxService.Instance.ParticipantRemovedFromChannel -= HandleVivoxParticipantRemoved;
        }
        _vivoxParticipantEventsHooked = false;
        ClearAllParticipantSpeakingStates();
    }

    private void HandleVivoxParticipantAdded(VivoxParticipant participant)
    {
        if (participant == null || _participantSpeechHandlers.ContainsKey(participant)) return;
        Action handler = () => HandleVivoxParticipantSpeechChanged(participant);
        _participantSpeechHandlers[participant] = handler;
        participant.ParticipantSpeechDetected += handler;
        HandleVivoxParticipantSpeechChanged(participant);
    }

    private void HandleVivoxParticipantRemoved(VivoxParticipant participant)
    {
        if (participant == null) return;
        if (_participantSpeechHandlers.TryGetValue(participant, out var handler))
        {
            participant.ParticipantSpeechDetected -= handler;
            _participantSpeechHandlers.Remove(participant);
        }

        string key = !string.IsNullOrWhiteSpace(participant.DisplayName) ? participant.DisplayName : participant.PlayerId;
        SetParticipantSpeakingState(key, participant.IsSelf, false);
        if (!string.IsNullOrWhiteSpace(participant.PlayerId) && participant.PlayerId != key)
        {
            SetParticipantSpeakingState(participant.PlayerId, participant.IsSelf, false);
        }
    }

    private void HandleVivoxParticipantSpeechChanged(VivoxParticipant participant)
    {
        if (participant == null) return;
        string key = !string.IsNullOrWhiteSpace(participant.DisplayName) ? participant.DisplayName : participant.PlayerId;
        bool speaking = participant.SpeechDetected && !participant.IsMuted;
        SetParticipantSpeakingState(key, participant.IsSelf, speaking);
        if (!string.IsNullOrWhiteSpace(participant.PlayerId) && participant.PlayerId != key)
        {
            SetParticipantSpeakingState(participant.PlayerId, participant.IsSelf, speaking);
        }
    }

    private void ClearAllParticipantSpeakingStates()
    {
        foreach (var pair in _participantSpeechHandlers)
        {
            if (pair.Key != null && pair.Value != null)
            {
                pair.Key.ParticipantSpeechDetected -= pair.Value;
            }
        }
        _participantSpeechHandlers.Clear();
        _participantSpeakingStates.Clear();

        if (IsLocalSpeaking)
        {
            IsLocalSpeaking = false;
            OnLocalSpeakingChanged?.Invoke(false);
        }
    }

    public void SetMicrophoneActive(bool active)
    {
        SetMicrophoneMuted(!active);
    }

    /// <summary>
    /// Đặt lại micro về trạng thái TẮT an toàn (ví dụ khi vào Game Scene, đổi Scene, bắt đầu ván mới).
    /// </summary>
    public void ResetToSafeDefaultMute()
    {
        SetMicrophoneMuted(true);
    }

    // =========================================================
    // ĐIỀU KHIỂN LOA (OUTPUT)
    // =========================================================

    public void ToggleOutputAudio()
    {
        SetOutputMuted(!IsOutputMuted);
    }

    public void SetOutputMuted(bool muted)
    {
        _requestedOutputMuted = muted;
        ApplyOutputMute();
    }

    private void ApplyOutputMute()
    {
        bool muted = _requestedOutputMuted || !GameplayCanReceive;
        _isOutputMuted = muted;

        if (IsInitialized && VivoxService.Instance != null && VivoxService.Instance.InitializationState == VivoxInitializationState.Initialized)
        {
            if (muted)
            {
                VivoxService.Instance.MuteOutputDevice();
            }
            else
            {
                VivoxService.Instance.UnmuteOutputDevice();
            }
        }

        bool actualState = IsOutputMuted;
        Debug.Log($"VOICE | Output (Loa): {(actualState ? "OFF (MUTED)" : "ON (UNMUTED)")} (Vivox={actualState})");
        OnOutputMuteChanged?.Invoke(actualState);
    }

    public void SetOutputActive(bool active)
    {
        SetOutputMuted(!active);
    }

    public void SetGameplayPermissions(UnityEngine.Object owner, bool canTransmit, bool canReceive)
    {
        if (owner == null) throw new ArgumentNullException(nameof(owner));
        bool ownerChanged = _gameplayOwner != owner;
        _gameplayOwner = owner;
        _gameplayPolicyActive = true;
        _gameplayCanTransmit = canTransmit;
        _gameplayCanReceive = canReceive;
        if (ownerChanged || !canTransmit) SetMicrophoneMuted(true);
        ApplyOutputMute();
    }

    public void ReleaseGameplayPermissions(UnityEngine.Object owner)
    {
        if (_gameplayOwner != owner) return;
        _gameplayOwner = null;
        _gameplayPolicyActive = false;
        _gameplayCanTransmit = _gameplayCanReceive = true;
        SetMicrophoneMuted(true);
        ApplyOutputMute();
    }

    // =========================================================
    // COROUTINE CHỜ KHỞI TẠO VÀ THAM GIA KÊNH
    // =========================================================

    public IEnumerator WaitAndJoinVoiceChannel(string channelName)
    {
        if (string.IsNullOrEmpty(channelName))
        {
            Debug.LogError("VOICE | WaitAndJoinVoiceChannel: channelName rỗng. Không thể join.");
            yield break;
        }

        if (_isApplicationQuitting)
        {
            yield break;
        }

        // Nếu chưa khởi tạo/đăng nhập, kích hoạt quy trình EnsureInitializedAndLoggedInAsync
        if (!IsInitialized || VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized || !VivoxService.Instance.IsLoggedIn)
        {
            Task<bool> initTask = EnsureInitializedAndLoggedInAsync();
            while (!initTask.IsCompleted)
            {
                yield return null;
            }
        }

        float timeout = 15f;
        float elapsed = 0f;

        while ((!IsInitialized || VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized || !VivoxService.Instance.IsLoggedIn) && elapsed < timeout)
        {
            elapsed += Time.unscaledDeltaTime;
            yield return null;
        }

        if (!IsInitialized || VivoxService.Instance == null || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized || !VivoxService.Instance.IsLoggedIn)
        {
            Debug.LogError($"VOICE | Vivox chưa sẵn sàng sau {timeout}s. Không thể vào kênh: {channelName}");
            yield break;
        }

        JoinVoiceChannel(channelName);
    }

    public IEnumerator WaitAndJoinLobbyVoice()
    {
        // Chỉ dùng nếu đã có CurrentChannelName
        string channel = CurrentChannelName;
        if (!string.IsNullOrEmpty(channel))
        {
            yield return WaitAndJoinVoiceChannel(channel);
        }
        else
        {
            Debug.LogWarning("VOICE | WaitAndJoinLobbyVoice được gọi nhưng chưa có channel ID.");
        }
    }
}
