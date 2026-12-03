using System;
using System.Collections;
using Thuong.Online;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

/// <summary>
/// Quản lý nhạc nền (BGM) duy nhất xuyên Scene cho toàn bộ game Ma Sói:
/// - MainMenu & Lobby: 03_Limbo2 (giữ liên tục khi chuyển qua lại giữa MainMenu <-> Lobby).
/// - Night / ResolveNight: 02_Darkness (Loop).
/// - Day (DayStart, Event, Task, Discussion, Voting, ResolveVote, DayResolution, HunterRevenge): call_to_adventure_loop (Loop).
/// - Chỉ dùng đúng 1 AudioSource chính để không bao giờ phát chồng nhạc; chuyển bài mượt bằng Fade Out / Fade In.
/// - Hoàn toàn cục bộ trên từng máy theo Scene và Phase đã đồng bộ từ Server/Host, không gửi âm thanh qua mạng
///   và không ảnh hưởng tới SFX hay Voice Chat hiện có.
/// </summary>
[Preserve]
[DisallowMultipleComponent]
public sealed class WerewolfBgmManager : MonoBehaviour
{
    public enum FadeStage
    {
        Idle = 0,
        FadingOut = 1,
        FadingIn = 2
    }

    private enum SceneKind
    {
        Other = 0,
        MenuOrLobby = 1,
        Gameplay = 2
    }

    public static WerewolfBgmManager Instance { get; private set; }

    [Header("Playback Settings")]
    [SerializeField] private float defaultVolume = 0.35f;
    [SerializeField] private float defaultSfxVolume = 0.55f;
    [SerializeField] private float fadeOutDuration = 0.35f;
    [SerializeField] private float fadeInDuration = 0.45f;

    [Header("Catalog (Optional Override)")]
    [SerializeField] private WerewolfBgmCatalog catalog;
    [SerializeField] private WerewolfSfxCatalog sfxCatalog;

    private AudioSource bgmSource;
    private AudioSource sfxSource;
    private AudioClip menuAndLobbyClip;
    private AudioClip nightClip;
    private AudioClip dayClip;

    private AudioClip voteConfirmedClip;
    private AudioClip matchWinClip;
    private AudioClip matchLossClip;
    private AudioClip roleConfigStepClip;
    private AudioClip roleConfigConfirmClip;

    private BgmTrack currentTrack = BgmTrack.None;
    private BgmTrack desiredTrack = BgmTrack.None;
    private FadeStage fadeStage = FadeStage.Idle;
    private float masterVolume = 0.35f;
    private float sfxMasterVolume = 0.55f;
    private bool isMuted;

    private SceneKind activeSceneKind = SceneKind.Other;
    private string lastSceneName = string.Empty;
    private GamePhase? lastConfirmedPhase;

    private NetworkPhaseSync boundPhaseSync;
    private GameRoleManager boundGameRoleManager;
    private WinConditionManager boundOfflineWinManager;
    private bool offlineOutcomePlayed;
    private bool offlineVoteTracked;
    private int offlineVoteChoice = int.MinValue;
    private Coroutine waitBindCoroutine;
    private bool sceneHooksRegistered;
    private bool audioConfigHookRegistered;
    private bool allowSceneHooks = true;
    private float nextPlaybackWatchdogAt;
    private AudioListener fallbackAudioListener;

    // Diagnostic / verification properties (zero-reflection testing support)
    public BgmTrack CurrentTrack => currentTrack;
    public BgmTrack DesiredTrack => desiredTrack;
    public FadeStage CurrentFadeStage => fadeStage;
    public float CurrentVolume => bgmSource != null ? bgmSource.volume : 0f;
    public float TargetVolume => isMuted ? 0f : masterVolume;
    public AudioClip ActiveClip => bgmSource != null ? bgmSource.clip : null;
    public bool IsLooping => bgmSource != null && bgmSource.loop;
    public int PlayInvocationCount { get; private set; }
    public int ResumeRecoveryCount { get; private set; }
    public int AudioConfigResetCount { get; private set; }
    public int BgmAudioSourceCount => GetComponents<AudioSource>().Length;
    public int SfxAudioSourceCount => CountSfxAudioSources();
    public int SfxPlayCount { get; private set; }
    public SfxCue LastPlayedSfxCue { get; private set; }
    public AudioClip LastPlayedSfxClip { get; private set; }
    public float LastPlayedSfxVolume { get; private set; }
    public bool IsBgmPlaying => bgmSource != null && bgmSource.isPlaying;
    public string LastConfirmedSceneName => lastSceneName;
    public GamePhase? LastConfirmedPhase => lastConfirmedPhase;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        Instance = null;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void BootstrapBeforeSceneLoad()
    {
        EnsureInstance();
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void SyncAfterFirstSceneLoad()
    {
        WerewolfBgmManager manager = EnsureInstance();
        if (manager != null)
        {
            manager.SyncWithActiveScene();
        }
    }

    public static WerewolfBgmManager EnsureInstance()
    {
        if (Instance != null)
        {
            return Instance;
        }

        WerewolfBgmManager existing = FindAnyObjectByType<WerewolfBgmManager>();
        if (existing != null)
        {
            Instance = existing;
            existing.InitializeRuntimeState();
            return existing;
        }

        GameObject root = new GameObject("[Singleton] WerewolfBgmManager");
        WerewolfBgmManager created = root.AddComponent<WerewolfBgmManager>();
        return created;
    }

    public static WerewolfBgmManager CreateForTesting(
        AudioClip menuClip,
        AudioClip night,
        AudioClip day,
        bool subscribeGlobalSceneEvents = false)
    {
        GameObject root = new GameObject("TestWerewolfBgmManager");
        WerewolfBgmManager manager = root.AddComponent<WerewolfBgmManager>();
        manager.allowSceneHooks = subscribeGlobalSceneEvents;
        manager.InjectClipsForTesting(menuClip, night, day);
        return manager;
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        if (Application.isPlaying)
        {
            DontDestroyOnLoad(gameObject);
        }

        InitializeRuntimeState();
    }

    private void InitializeRuntimeState()
    {
        masterVolume = Mathf.Clamp01(defaultVolume);
        sfxMasterVolume = Mathf.Clamp01(defaultSfxVolume);
        EnsureSingleAudioSource();
        EnsureSfxAudioSource();
        EnsureClipsLoaded();
        EnsureSfxClipsLoaded();
        if (Application.isPlaying && allowSceneHooks)
        {
            RegisterSceneHooks();
        }
    }

    private void OnEnable()
    {
        if (Application.isPlaying && allowSceneHooks && Instance == this)
        {
            RegisterSceneHooks();
        }
    }

    private void OnDestroy()
    {
        UnregisterSceneHooks();
        UnbindPhaseSources();

        if (waitBindCoroutine != null)
        {
            StopCoroutine(waitBindCoroutine);
            waitBindCoroutine = null;
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }

    private void Update()
    {
        if (fadeStage != FadeStage.Idle)
        {
            StepFade(Time.unscaledDeltaTime);
        }

        if (Application.isPlaying &&
            allowSceneHooks &&
            Application.isFocused &&
            desiredTrack != BgmTrack.None &&
            fadeStage == FadeStage.Idle &&
            bgmSource != null &&
            bgmSource.clip != null &&
            !bgmSource.isPlaying &&
            Time.unscaledTime >= nextPlaybackWatchdogAt)
        {
            nextPlaybackWatchdogAt = Time.unscaledTime + 0.75f;
            RecoverAudioPlaybackOnResume("Watchdog");
        }
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (Application.isPlaying && allowSceneHooks && hasFocus && Instance == this)
        {
            RecoverAudioPlaybackOnResume("OnApplicationFocus");
        }
    }

    private void OnApplicationPause(bool pauseStatus)
    {
        if (Application.isPlaying && allowSceneHooks && !pauseStatus && Instance == this)
        {
            RecoverAudioPlaybackOnResume("OnApplicationPause");
        }
    }

    public void InjectClipsForTesting(AudioClip menu, AudioClip night, AudioClip day)
    {
        menuAndLobbyClip = menu;
        nightClip = night;
        dayClip = day;
    }

    public void InjectSfxClipsForTesting(
        AudioClip voteConfirmed,
        AudioClip matchWin,
        AudioClip matchLoss,
        AudioClip roleConfigStep,
        AudioClip roleConfigConfirm)
    {
        voteConfirmedClip = voteConfirmed;
        matchWinClip = matchWin;
        matchLossClip = matchLoss;
        roleConfigStepClip = roleConfigStep;
        roleConfigConfirmClip = roleConfigConfirm;
    }

    public void ResetSfxDiagnosticsForTesting()
    {
        SfxPlayCount = 0;
        LastPlayedSfxCue = SfxCue.None;
        LastPlayedSfxClip = null;
        LastPlayedSfxVolume = 0f;
    }

    public void SetMasterSfxVolume(float volume)
    {
        sfxMasterVolume = Mathf.Clamp01(volume);
    }

    public bool PlayVoteConfirmedSfx() => PlaySfx(SfxCue.VoteConfirmed);
    public bool PlayWinSfx() => PlaySfx(SfxCue.MatchWin);
    public bool PlayLossSfx() => PlaySfx(SfxCue.MatchLoss);
    public bool PlayRoleConfigStepSfx() => PlaySfx(SfxCue.RoleConfigStep);
    public bool PlayRoleConfigConfirmSfx() => PlaySfx(SfxCue.RoleConfigConfirm);

    public bool PlaySfx(SfxCue cue)
    {
        if (cue == SfxCue.None)
        {
            return false;
        }

        EnsureSfxAudioSource();
        EnsureSfxClipsLoaded();

        if (isMuted || sfxSource == null)
        {
            return false;
        }

        AudioClip clip = GetClipForSfx(cue);
        if (clip == null)
        {
            Debug.LogWarning($"[WerewolfBgmManager] Thiếu AudioClip cho SFX {cue}.");
            return false;
        }

        EnsureClipAudioDataLoaded(clip);
        EnsureActiveAudioListenerAndUnpaused();

        float effectiveVolume = Mathf.Clamp01(sfxMasterVolume * GetSfxCueVolumeScale(cue));
        if (effectiveVolume <= 0.0001f)
        {
            return false;
        }

        sfxSource.PlayOneShot(clip, effectiveVolume);
        SfxPlayCount++;
        LastPlayedSfxCue = cue;
        LastPlayedSfxClip = clip;
        LastPlayedSfxVolume = effectiveVolume;
        return true;
    }

    public AudioClip GetClipForSfx(SfxCue cue)
    {
        EnsureSfxClipsLoaded();
        return cue switch
        {
            SfxCue.VoteConfirmed => voteConfirmedClip,
            SfxCue.MatchWin => matchWinClip,
            SfxCue.MatchLoss => matchLossClip,
            SfxCue.RoleConfigStep => roleConfigStepClip,
            SfxCue.RoleConfigConfirm => roleConfigConfirmClip,
            _ => null
        };
    }

    private static float GetSfxCueVolumeScale(SfxCue cue)
    {
        return cue switch
        {
            SfxCue.RoleConfigStep => 0.55f,
            SfxCue.RoleConfigConfirm => 0.90f,
            SfxCue.VoteConfirmed => 0.90f,
            SfxCue.MatchWin => 0.95f,
            SfxCue.MatchLoss => 0.85f,
            _ => 1.00f
        };
    }

    public void SetMasterBgmVolume(float volume)
    {
        masterVolume = Mathf.Clamp01(volume);
        if (bgmSource != null && fadeStage == FadeStage.Idle && currentTrack != BgmTrack.None)
        {
            bgmSource.volume = TargetVolume;
        }
    }

    public void SetMuted(bool muted)
    {
        isMuted = muted;
        if (bgmSource != null && fadeStage == FadeStage.Idle && currentTrack != BgmTrack.None)
        {
            bgmSource.volume = TargetVolume;
        }
    }

    public void SyncWithActiveScene()
    {
        Scene active = SceneManager.GetActiveScene();
        if (active.IsValid())
        {
            HandleSceneLoaded(active, LoadSceneMode.Single);
        }
    }

    public void NotifySceneChangedForTesting(string sceneName, GamePhase? initialPhase = null)
    {
        HandleSceneTransition(sceneName, bindLiveSceneObjects: false, explicitInitialPhase: initialPhase);
    }

    public void HandleConfirmedGamePhase(GamePhase phase)
    {
        if (activeSceneKind != SceneKind.Gameplay)
        {
            return;
        }

        lastConfirmedPhase = phase;
        RequestTrack(ResolveTrackForPhase(phase));
    }

    public void StepFadeForTesting(float deltaTime, int steps = 1)
    {
        for (int i = 0; i < steps; i++)
        {
            StepFade(deltaTime);
        }
    }

    public void CompleteFadeImmediatelyForTesting()
    {
        const int maxSafetySteps = 120;
        int guard = 0;
        while (fadeStage != FadeStage.Idle && guard++ < maxSafetySteps)
        {
            StepFade(0.1f);
        }
    }

    public static BgmTrack ResolveTrackForPhase(GamePhase phase)
    {
        switch (phase)
        {
            case GamePhase.Night:
            case GamePhase.ResolveNight:
                return BgmTrack.Night;

            case GamePhase.DayStart:
            case GamePhase.Event:
            case GamePhase.Task:
            case GamePhase.Discussion:
            case GamePhase.Voting:
            case GamePhase.ResolveVote:
            case GamePhase.DayResolution:
            case GamePhase.HunterRevenge:
                return BgmTrack.Day;

            case GamePhase.Setup:
            case GamePhase.RoleReveal:
            case GamePhase.GameOver:
            default:
                return BgmTrack.None;
        }
    }

    public AudioClip GetClipForTrack(BgmTrack track)
    {
        EnsureClipsLoaded();
        return track switch
        {
            BgmTrack.MenuAndLobby => menuAndLobbyClip,
            BgmTrack.Night => nightClip,
            BgmTrack.Day => dayClip,
            _ => null
        };
    }

    private void RegisterSceneHooks()
    {
        if (!sceneHooksRegistered)
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            SceneManager.sceneLoaded += HandleSceneLoaded;
            sceneHooksRegistered = true;
        }

        if (!audioConfigHookRegistered)
        {
            AudioSettings.OnAudioConfigurationChanged -= HandleAudioConfigurationChanged;
            AudioSettings.OnAudioConfigurationChanged += HandleAudioConfigurationChanged;
            audioConfigHookRegistered = true;
        }
    }

    private void UnregisterSceneHooks()
    {
        if (sceneHooksRegistered)
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            sceneHooksRegistered = false;
        }

        if (audioConfigHookRegistered)
        {
            AudioSettings.OnAudioConfigurationChanged -= HandleAudioConfigurationChanged;
            audioConfigHookRegistered = false;
        }
    }

    private void HandleAudioConfigurationChanged(bool deviceWasChanged)
    {
        if (this == null || Instance != this)
        {
            return;
        }

        AudioConfigResetCount++;
        RecoverAudioPlaybackOnResume(deviceWasChanged ? "AudioDeviceChanged" : "AudioReset");
    }

    public void RecoverAudioPlaybackOnResumeForTesting(string reason = "Test")
    {
        RecoverAudioPlaybackOnResume(reason);
    }

    private void RecoverAudioPlaybackOnResume(string reason)
    {
        EnsureSingleAudioSource();
        EnsureSfxAudioSource();
        EnsureClipsLoaded();
        EnsureSfxClipsLoaded();
        EnsureActiveAudioListenerAndUnpaused();

        if (desiredTrack == BgmTrack.None)
        {
            return;
        }

        AudioClip clip = GetClipForTrack(desiredTrack);
        if (clip == null)
        {
            return;
        }

        EnsureClipAudioDataLoaded(clip);

        if (bgmSource != null)
        {
            if (bgmSource.clip != clip)
            {
                bgmSource.clip = clip;
            }
            bgmSource.loop = true;
            bgmSource.mute = false;

            if (!bgmSource.isPlaying)
            {
                bgmSource.Play();
                ResumeRecoveryCount++;
                Debug.Log($"[WerewolfBgmManager] Phục hồi BGM ({desiredTrack}) sau sự kiện {reason}.");
            }

            if (fadeStage == FadeStage.Idle)
            {
                bgmSource.volume = TargetVolume;
            }
        }
    }

    private static void EnsureClipAudioDataLoaded(AudioClip clip)
    {
        if (clip != null && clip.loadState == AudioDataLoadState.Unloaded)
        {
            clip.LoadAudioData();
        }
    }

    private void EnsureActiveAudioListenerAndUnpaused()
    {
        if (!Application.isPlaying)
        {
            return;
        }

        if (AudioListener.pause)
        {
            AudioListener.pause = false;
        }

        if (AudioListener.volume <= 0.0001f)
        {
            AudioListener.volume = 1f;
        }

        AudioListener[] listeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
        bool hasOtherActiveListener = false;
        for (int i = 0; i < listeners.Length; i++)
        {
            AudioListener candidate = listeners[i];
            if (candidate != null && candidate != fallbackAudioListener && candidate.enabled && candidate.gameObject.activeInHierarchy)
            {
                hasOtherActiveListener = true;
                break;
            }
        }

        if (hasOtherActiveListener)
        {
            if (fallbackAudioListener != null)
            {
                Destroy(fallbackAudioListener);
                fallbackAudioListener = null;
            }
            return;
        }

        if (fallbackAudioListener == null && allowSceneHooks)
        {
            fallbackAudioListener = gameObject.AddComponent<AudioListener>();
            Debug.LogWarning("[WerewolfBgmManager] Không tìm thấy AudioListener đang bật trong Scene — đã bật AudioListener dự phòng.");
        }
    }

    private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (this == null || Instance != this)
        {
            return;
        }

        HandleSceneTransition(scene.name, bindLiveSceneObjects: true, explicitInitialPhase: null);
    }

    private void HandleSceneTransition(string sceneName, bool bindLiveSceneObjects, GamePhase? explicitInitialPhase)
    {
        lastSceneName = sceneName ?? string.Empty;
        activeSceneKind = ClassifyScene(lastSceneName);
        if (bindLiveSceneObjects)
        {
            EnsureActiveAudioListenerAndUnpaused();
        }

        UnbindPhaseSources();
        if (waitBindCoroutine != null)
        {
            StopCoroutine(waitBindCoroutine);
            waitBindCoroutine = null;
        }

        if (activeSceneKind == SceneKind.MenuOrLobby)
        {
            lastConfirmedPhase = null;
            RequestTrack(BgmTrack.MenuAndLobby);
            return;
        }

        if (activeSceneKind == SceneKind.Gameplay)
        {
            lastConfirmedPhase = null;

            if (explicitInitialPhase.HasValue)
            {
                HandleConfirmedGamePhase(explicitInitialPhase.Value);
                return;
            }

            if (bindLiveSceneObjects)
            {
                if (!TryBindGameplayPhaseSources() && gameObject.activeInHierarchy)
                {
                    waitBindCoroutine = StartCoroutine(WaitAndBindGameplayPhaseSources());
                }
            }
            return;
        }

        // Các scene phụ khác (nếu có, ví dụ Result): tạm lắng nhạc gameplay mượt mà.
        lastConfirmedPhase = null;
        RequestTrack(BgmTrack.None);
    }

    private static SceneKind ClassifyScene(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName))
        {
            return SceneKind.Other;
        }

        if (sceneName.Equals("MainMenu", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("ThuongMainMenu", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("Lobby", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("OnlineSceneLobby", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("SceneLobby", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("GameStart", StringComparison.OrdinalIgnoreCase) ||
            sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0 ||
            sceneName.IndexOf("Lobby", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return SceneKind.MenuOrLobby;
        }

        if (sceneName.Equals("Game", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals(ThuongOnlineBootstrap.SceneName, StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("ThuongGameplayPrototype", StringComparison.OrdinalIgnoreCase) ||
            sceneName.Equals("WerewolfLogicPrototype", StringComparison.OrdinalIgnoreCase))
        {
            return SceneKind.Gameplay;
        }

        return SceneKind.Other;
    }

    private bool TryBindGameplayPhaseSources()
    {
        ThuongOnlineSession onlineSession = FindAnyObjectByType<ThuongOnlineSession>();
        if (onlineSession != null)
        {
            HandleConfirmedGamePhase(onlineSession.GetVisiblePhase());

            // Trên Host (hoặc standalone), GameRoleManager.PhaseChanged phát sự kiện ngay khi Host chuyển phase.
            // Trên Client thuần của OnlineSceneGamePlay, phase xác nhận đến từ ReceiveSnapshot -> OnOnlinePhaseChanged.
            if (IsServerOrLocalAuthority())
            {
                BindGameRoleManagerIfAvailable();
            }
            return true;
        }

        bool boundAny = false;
        NetworkPhaseSync.OnPhaseChangedGlobal -= HandleGlobalPhaseChanged;
        NetworkPhaseSync.OnPhaseChangedGlobal += HandleGlobalPhaseChanged;

        if (NetworkPhaseSync.Instance != null)
        {
            boundPhaseSync = NetworkPhaseSync.Instance;
            if (boundPhaseSync.CurrentPhase != null)
            {
                boundPhaseSync.CurrentPhase.OnValueChanged -= HandleNetworkPhaseValueChanged;
                boundPhaseSync.CurrentPhase.OnValueChanged += HandleNetworkPhaseValueChanged;
            }

            if (boundPhaseSync.IsSpawned)
            {
                HandleConfirmedGamePhase(boundPhaseSync.CurrentPhase.Value);
                boundAny = true;
            }
        }

        if (!boundAny)
        {
            if (IsServerOrLocalAuthority() && BindGameRoleManagerIfAvailable())
            {
                HandleConfirmedGamePhase(boundGameRoleManager.currentPhase);
            }
            else if (DesiredTrack == BgmTrack.MenuAndLobby)
            {
                // Vừa rời Lobby vào Game nhưng NetworkPhaseSync chưa spawn: fade out nhạc Lobby.
                RequestTrack(BgmTrack.None);
            }
        }

        return boundPhaseSync != null && boundPhaseSync.IsSpawned;
    }

    private IEnumerator WaitAndBindGameplayPhaseSources()
    {
        const float maxWaitSeconds = 10f;
        float elapsed = 0f;

        while (activeSceneKind == SceneKind.Gameplay && elapsed < maxWaitSeconds)
        {
            if (TryBindGameplayPhaseSources())
            {
                waitBindCoroutine = null;
                yield break;
            }

            elapsed += Time.unscaledDeltaTime;
            yield return null;
        }

        waitBindCoroutine = null;
    }

    private bool BindGameRoleManagerIfAvailable()
    {
        GameRoleManager roleManager = GameRoleManager.Instance;
        if (roleManager == null)
        {
            roleManager = FindAnyObjectByType<GameRoleManager>();
        }

        if (roleManager == null)
        {
            return false;
        }

        if (boundGameRoleManager != roleManager)
        {
            if (boundGameRoleManager != null)
            {
                boundGameRoleManager.PhaseChanged -= HandleGameRoleManagerPhaseChanged;
            }

            boundGameRoleManager = roleManager;
            boundGameRoleManager.PhaseChanged -= HandleGameRoleManagerPhaseChanged;
            boundGameRoleManager.PhaseChanged += HandleGameRoleManagerPhaseChanged;
        }

        BindOfflinePrototypeAudioIfApplicable();
        return true;
    }

    private void BindOfflinePrototypeAudioIfApplicable()
    {
        if (ThuongOnlineSession.Active != null ||
            (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening))
        {
            return;
        }

        WinConditionManager winMgr = WinConditionManager.Instance != null
            ? WinConditionManager.Instance
            : FindAnyObjectByType<WinConditionManager>();
        if (winMgr != null && boundOfflineWinManager != winMgr)
        {
            if (boundOfflineWinManager != null)
            {
                boundOfflineWinManager.MatchStateChanged -= HandleOfflineMatchStateChanged;
            }
            boundOfflineWinManager = winMgr;
            boundOfflineWinManager.MatchStateChanged -= HandleOfflineMatchStateChanged;
            boundOfflineWinManager.MatchStateChanged += HandleOfflineMatchStateChanged;
        }
    }

    private void UnbindPhaseSources()
    {
        NetworkPhaseSync.OnPhaseChangedGlobal -= HandleGlobalPhaseChanged;

        if (boundPhaseSync != null && boundPhaseSync.CurrentPhase != null)
        {
            boundPhaseSync.CurrentPhase.OnValueChanged -= HandleNetworkPhaseValueChanged;
        }
        boundPhaseSync = null;

        if (boundGameRoleManager != null)
        {
            boundGameRoleManager.PhaseChanged -= HandleGameRoleManagerPhaseChanged;
        }
        boundGameRoleManager = null;

        if (boundOfflineWinManager != null)
        {
            boundOfflineWinManager.MatchStateChanged -= HandleOfflineMatchStateChanged;
        }
        boundOfflineWinManager = null;
        offlineOutcomePlayed = false;
        offlineVoteTracked = false;
        offlineVoteChoice = int.MinValue;
    }

    private static bool IsServerOrLocalAuthority()
    {
        NetworkManager nm = NetworkManager.Singleton;
        return nm == null || !nm.IsListening || nm.IsServer;
    }

    private void HandleGlobalPhaseChanged(GamePhase newPhase)
    {
        HandleConfirmedGamePhase(newPhase);
    }

    private void HandleNetworkPhaseValueChanged(GamePhase oldPhase, GamePhase newPhase)
    {
        HandleConfirmedGamePhase(newPhase);
    }

    private void HandleGameRoleManagerPhaseChanged(GamePhase previous, GamePhase current)
    {
        // Nếu có ThuongOnlineSession và đây là Client thuần, luôn dùng snapshot xác nhận từ ThuongOnlineSession.
        if (!IsServerOrLocalAuthority())
        {
            return;
        }

        HandleConfirmedGamePhase(current);
        HandleOfflinePrototypePhaseAudio(previous, current);
    }

    private void HandleOfflinePrototypePhaseAudio(GamePhase previous, GamePhase current)
    {
        if (ThuongOnlineSession.Active != null ||
            (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening))
        {
            return;
        }

        if (previous == GamePhase.Voting || current == GamePhase.Voting)
        {
            offlineVoteTracked = false;
            offlineVoteChoice = int.MinValue;
        }

        if (current == GamePhase.Setup || current == GamePhase.RoleReveal)
        {
            offlineOutcomePlayed = false;
        }

        if (current == GamePhase.GameOver && !offlineOutcomePlayed && boundGameRoleManager != null)
        {
            offlineOutcomePlayed = true;
            GameHUD hud = FindAnyObjectByType<GameHUD>();
            int localId = hud != null ? hud.localVoterID : 0;
            PlayerData localPlayer = PlayerManager.Instance?.GetplayerByID(localId);
            if (localPlayer != null)
            {
                bool isLoverWinner = localPlayer.isAlive && localPlayer.loverID >= 0;
                SfxCue cue = NetworkGameOverManager.ResolveLocalOutcomeCue(
                    boundGameRoleManager.Winner,
                    localPlayer.roleType,
                    localPlayer.isWhiteHoundAwakened || localPlayer.faction == FactionType.Monster,
                    isLoverWinner);
                if (cue != SfxCue.None)
                {
                    PlaySfx(cue);
                }
            }
        }
    }

    private void HandleOfflineMatchStateChanged()
    {
        if (ThuongOnlineSession.Active != null ||
            (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening))
        {
            return;
        }

        if (boundGameRoleManager == null || boundGameRoleManager.currentState != GameState.Voting)
        {
            return;
        }

        GameHUD hud = FindAnyObjectByType<GameHUD>();
        int localId = hud != null ? hud.localVoterID : 0;
        PlayerData localPlayer = PlayerManager.Instance?.GetplayerByID(localId);
        if (localPlayer == null || !localPlayer.hasVoted || VoteManager.Instance == null)
        {
            offlineVoteTracked = false;
            offlineVoteChoice = int.MinValue;
            return;
        }

        int choice = VoteManager.Instance.VotedNoElimination(localId)
            ? -1
            : VoteManager.Instance.GetVotedTarget(localId);

        bool changed = !offlineVoteTracked || offlineVoteChoice != choice;
        offlineVoteTracked = true;
        offlineVoteChoice = choice;
        if (changed)
        {
            PlayVoteConfirmedSfx();
        }
    }

    public void RequestTrack(BgmTrack targetTrack)
    {
        EnsureSingleAudioSource();
        EnsureClipsLoaded();

        desiredTrack = targetTrack;
        AudioClip targetClip = GetClipForTrack(targetTrack);

        if (targetTrack != BgmTrack.None && targetClip == null)
        {
            Debug.LogWarning($"[WerewolfBgmManager] Thiếu AudioClip cho track {targetTrack}.");
            return;
        }

        if (desiredTrack == currentTrack)
        {
            if (targetTrack == BgmTrack.None)
            {
                return;
            }

            // Nếu vừa đang FadeOut mà quay lại đúng track hiện tại (VD: MainMenu <-> Lobby), giữ tiếp không phát lại từ đầu.
            if (fadeStage == FadeStage.FadingOut)
            {
                fadeStage = FadeStage.FadingIn;
            }
            return;
        }

        // Nếu hiện chưa có bài nào đang phát (hoặc âm lượng đang ở 0), bật sang bài mới và Fade In ngay.
        if (currentTrack == BgmTrack.None || bgmSource.clip == null || bgmSource.volume <= 0.0001f)
        {
            SwitchToDesiredTrackAndFadeIn();
            return;
        }

        // Đang phát bài khác -> Fade Out trước rồi mới đổi bài để tránh chồng âm hoặc ngắt đột ngột.
        fadeStage = FadeStage.FadingOut;
    }

    private void SwitchToDesiredTrackAndFadeIn()
    {
        if (desiredTrack == BgmTrack.None)
        {
            bgmSource.Stop();
            bgmSource.clip = null;
            bgmSource.volume = 0f;
            currentTrack = BgmTrack.None;
            fadeStage = FadeStage.Idle;
            return;
        }

        AudioClip nextClip = GetClipForTrack(desiredTrack);
        if (nextClip == null)
        {
            bgmSource.Stop();
            bgmSource.clip = null;
            bgmSource.volume = 0f;
            currentTrack = BgmTrack.None;
            fadeStage = FadeStage.Idle;
            return;
        }

        EnsureClipAudioDataLoaded(nextClip);
        EnsureActiveAudioListenerAndUnpaused();

        bgmSource.clip = nextClip;
        bgmSource.loop = true;
        bgmSource.mute = false;
        bgmSource.volume = (fadeInDuration > 0f && TargetVolume > 0f) ? Mathf.Min(0.02f, TargetVolume) : TargetVolume;
        bgmSource.Play();
        PlayInvocationCount++;
        currentTrack = desiredTrack;
        fadeStage = fadeInDuration > 0f ? FadeStage.FadingIn : FadeStage.Idle;
    }

    private void StepFade(float deltaTime)
    {
        if (bgmSource == null || fadeStage == FadeStage.Idle)
        {
            return;
        }

        float dt = Mathf.Max(0f, deltaTime);

        if (fadeStage == FadeStage.FadingOut)
        {
            float outRate = fadeOutDuration > 0.001f
                ? Mathf.Max(0.05f, masterVolume) / fadeOutDuration
                : 100f;

            bgmSource.volume = Mathf.MoveTowards(bgmSource.volume, 0f, outRate * dt);
            if (bgmSource.volume <= 0.0001f)
            {
                bgmSource.volume = 0f;
                bgmSource.Stop();
                SwitchToDesiredTrackAndFadeIn();
            }
            return;
        }

        if (fadeStage == FadeStage.FadingIn)
        {
            float targetVol = TargetVolume;
            float inRate = fadeInDuration > 0.001f
                ? Mathf.Max(0.05f, masterVolume) / fadeInDuration
                : 100f;

            bgmSource.volume = Mathf.MoveTowards(bgmSource.volume, targetVol, inRate * dt);
            if (Mathf.Abs(bgmSource.volume - targetVol) <= 0.0001f)
            {
                bgmSource.volume = targetVol;
                fadeStage = FadeStage.Idle;
            }
        }
    }

    private void EnsureSingleAudioSource()
    {
        AudioSource[] existing = GetComponents<AudioSource>();
        if (existing.Length == 0)
        {
            bgmSource = gameObject.AddComponent<AudioSource>();
        }
        else
        {
            bgmSource = existing[0];
            for (int i = 1; i < existing.Length; i++)
            {
                if (Application.isPlaying) Destroy(existing[i]);
                else DestroyImmediate(existing[i]);
            }
        }

        bgmSource.playOnAwake = false;
        bgmSource.loop = true;
        bgmSource.mute = false;
        bgmSource.spatialBlend = 0f;
        bgmSource.dopplerLevel = 0f;
        bgmSource.priority = 64;
        bgmSource.ignoreListenerPause = false;
        bgmSource.bypassEffects = false;
        bgmSource.bypassListenerEffects = false;
        bgmSource.bypassReverbZones = false;
    }

    private void EnsureClipsLoaded()
    {
        if (menuAndLobbyClip != null && nightClip != null && dayClip != null)
        {
            return;
        }

        if (catalog == null)
        {
            catalog = Resources.Load<WerewolfBgmCatalog>(WerewolfBgmCatalog.ResourcesLoadPath);
        }

        if (catalog != null)
        {
            if (menuAndLobbyClip == null) menuAndLobbyClip = catalog.MenuAndLobbyClip;
            if (nightClip == null) nightClip = catalog.NightClip;
            if (dayClip == null) dayClip = catalog.DayClip;
        }

#if UNITY_EDITOR
        if (menuAndLobbyClip == null)
        {
            menuAndLobbyClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.MenuAndLobbyAssetPath);
        }
        if (nightClip == null)
        {
            nightClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.NightAssetPath);
        }
        if (dayClip == null)
        {
            dayClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfBgmCatalog.DayAssetPath);
        }
#endif

        EnsureClipAudioDataLoaded(menuAndLobbyClip);
        EnsureClipAudioDataLoaded(nightClip);
        EnsureClipAudioDataLoaded(dayClip);
    }

    private const string SfxChildName = "SfxAudioSource";

    private int CountSfxAudioSources()
    {
        int count = 0;
        for (int i = 0; i < transform.childCount; i++)
        {
            Transform child = transform.GetChild(i);
            if (child != null && child.name == SfxChildName)
            {
                count += child.GetComponents<AudioSource>().Length;
            }
        }
        return count;
    }

    private void EnsureSfxAudioSource()
    {
        Transform primaryChild = null;
        for (int i = transform.childCount - 1; i >= 0; i--)
        {
            Transform child = transform.GetChild(i);
            if (child == null || child.name != SfxChildName)
            {
                continue;
            }

            if (primaryChild == null)
            {
                primaryChild = child;
            }
            else
            {
                if (Application.isPlaying) Destroy(child.gameObject);
                else DestroyImmediate(child.gameObject);
            }
        }

        if (primaryChild == null)
        {
            var sfxGo = new GameObject(SfxChildName);
            sfxGo.transform.SetParent(transform, false);
            primaryChild = sfxGo.transform;
        }

        AudioSource[] sources = primaryChild.GetComponents<AudioSource>();
        if (sources.Length == 0)
        {
            sfxSource = primaryChild.gameObject.AddComponent<AudioSource>();
        }
        else
        {
            sfxSource = sources[0];
            for (int i = 1; i < sources.Length; i++)
            {
                if (Application.isPlaying) Destroy(sources[i]);
                else DestroyImmediate(sources[i]);
            }
        }

        sfxSource.playOnAwake = false;
        sfxSource.loop = false;
        sfxSource.mute = false;
        sfxSource.volume = 1f;
        sfxSource.spatialBlend = 0f;
        sfxSource.dopplerLevel = 0f;
        sfxSource.priority = 128;
        sfxSource.ignoreListenerPause = false;
        sfxSource.bypassEffects = false;
        sfxSource.bypassListenerEffects = false;
        sfxSource.bypassReverbZones = false;
    }

    private void EnsureSfxClipsLoaded()
    {
        if (voteConfirmedClip != null &&
            matchWinClip != null &&
            matchLossClip != null &&
            roleConfigStepClip != null &&
            roleConfigConfirmClip != null)
        {
            return;
        }

        if (sfxCatalog == null)
        {
            sfxCatalog = Resources.Load<WerewolfSfxCatalog>(WerewolfSfxCatalog.ResourcesLoadPath);
        }

        if (sfxCatalog != null)
        {
            if (voteConfirmedClip == null) voteConfirmedClip = sfxCatalog.VoteConfirmedClip;
            if (matchWinClip == null) matchWinClip = sfxCatalog.MatchWinClip;
            if (matchLossClip == null) matchLossClip = sfxCatalog.MatchLossClip;
            if (roleConfigStepClip == null) roleConfigStepClip = sfxCatalog.RoleConfigStepClip;
            if (roleConfigConfirmClip == null) roleConfigConfirmClip = sfxCatalog.RoleConfigConfirmClip;
        }

#if UNITY_EDITOR
        if (voteConfirmedClip == null)
        {
            voteConfirmedClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.VoteConfirmedAssetPath);
        }
        if (matchWinClip == null)
        {
            matchWinClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchWinAssetPath);
        }
        if (matchLossClip == null)
        {
            matchLossClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.MatchLossAssetPath);
        }
        if (roleConfigStepClip == null)
        {
            roleConfigStepClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigStepAssetPath);
        }
        if (roleConfigConfirmClip == null)
        {
            roleConfigConfirmClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(WerewolfSfxCatalog.RoleConfigConfirmAssetPath);
        }
#endif

        EnsureClipAudioDataLoaded(voteConfirmedClip);
        EnsureClipAudioDataLoaded(matchWinClip);
        EnsureClipAudioDataLoaded(matchLossClip);
        EnsureClipAudioDataLoaded(roleConfigStepClip);
        EnsureClipAudioDataLoaded(roleConfigConfirmClip);
    }
}
