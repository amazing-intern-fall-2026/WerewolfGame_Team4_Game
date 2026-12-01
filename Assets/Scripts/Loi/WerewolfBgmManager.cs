using System;
using System.Collections;
using Thuong.Online;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Quản lý nhạc nền (BGM) duy nhất xuyên Scene cho toàn bộ game Ma Sói:
/// - MainMenu & Lobby: 03_Limbo2 (giữ liên tục khi chuyển qua lại giữa MainMenu <-> Lobby).
/// - Night / ResolveNight: 02_Darkness (Loop).
/// - Day (DayStart, Event, Task, Discussion, Voting, ResolveVote, DayResolution, HunterRevenge): call_to_adventure_loop (Loop).
/// - Chỉ dùng đúng 1 AudioSource chính để không bao giờ phát chồng nhạc; chuyển bài mượt bằng Fade Out / Fade In.
/// - Hoàn toàn cục bộ trên từng máy theo Scene và Phase đã đồng bộ từ Server/Host, không gửi âm thanh qua mạng
///   và không ảnh hưởng tới SFX hay Voice Chat hiện có.
/// </summary>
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
    [SerializeField] private float fadeOutDuration = 0.35f;
    [SerializeField] private float fadeInDuration = 0.45f;

    [Header("Catalog (Optional Override)")]
    [SerializeField] private WerewolfBgmCatalog catalog;

    private AudioSource bgmSource;
    private AudioClip menuAndLobbyClip;
    private AudioClip nightClip;
    private AudioClip dayClip;

    private BgmTrack currentTrack = BgmTrack.None;
    private BgmTrack desiredTrack = BgmTrack.None;
    private FadeStage fadeStage = FadeStage.Idle;
    private float masterVolume = 0.35f;
    private bool isMuted;

    private SceneKind activeSceneKind = SceneKind.Other;
    private string lastSceneName = string.Empty;
    private GamePhase? lastConfirmedPhase;

    private NetworkPhaseSync boundPhaseSync;
    private GameRoleManager boundGameRoleManager;
    private Coroutine waitBindCoroutine;
    private bool sceneHooksRegistered;
    private bool allowSceneHooks = true;

    // Diagnostic / verification properties (zero-reflection testing support)
    public BgmTrack CurrentTrack => currentTrack;
    public BgmTrack DesiredTrack => desiredTrack;
    public FadeStage CurrentFadeStage => fadeStage;
    public float CurrentVolume => bgmSource != null ? bgmSource.volume : 0f;
    public float TargetVolume => isMuted ? 0f : masterVolume;
    public AudioClip ActiveClip => bgmSource != null ? bgmSource.clip : null;
    public bool IsLooping => bgmSource != null && bgmSource.loop;
    public int PlayInvocationCount { get; private set; }
    public int BgmAudioSourceCount => GetComponents<AudioSource>().Length;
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
        EnsureSingleAudioSource();
        EnsureClipsLoaded();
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
    }

    public void InjectClipsForTesting(AudioClip menu, AudioClip night, AudioClip day)
    {
        menuAndLobbyClip = menu;
        nightClip = night;
        dayClip = day;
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
        if (sceneHooksRegistered)
        {
            return;
        }

        SceneManager.sceneLoaded -= HandleSceneLoaded;
        SceneManager.sceneLoaded += HandleSceneLoaded;
        sceneHooksRegistered = true;
    }

    private void UnregisterSceneHooks()
    {
        if (!sceneHooksRegistered)
        {
            return;
        }

        SceneManager.sceneLoaded -= HandleSceneLoaded;
        sceneHooksRegistered = false;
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

        return true;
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

        bgmSource.clip = nextClip;
        bgmSource.loop = true;
        bgmSource.volume = 0f;
        bgmSource.Play();
        PlayInvocationCount++;
        currentTrack = desiredTrack;
        fadeStage = fadeInDuration > 0f ? FadeStage.FadingIn : FadeStage.Idle;
        if (fadeStage == FadeStage.Idle)
        {
            bgmSource.volume = TargetVolume;
        }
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
        bgmSource.spatialBlend = 0f;
        bgmSource.dopplerLevel = 0f;
        bgmSource.priority = 64;
        bgmSource.ignoreListenerPause = false;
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
    }
}
