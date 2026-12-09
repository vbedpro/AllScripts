using System;
using System.Collections;
using System.Collections.Concurrent;
using UnityEngine;
using Unity.Services.LevelPlay;

// Rewarded ads through Unity LevelPlay (mediation: Unity Ads + any other
// networks you enable in the LevelPlay dashboard compete for each ad).
// Requires the "Ads Mediation" package (com.unity.services.levelplay,
// version 9.0.0 or newer).
//
// Same public interface as before (IsRewardedAdReady / ShowRewardedAd), so
// nothing that calls into this needed to change.
//
// Self-healing: a small watchdog loop makes sure the SDK is initialized
// and there is ALWAYS either an ad ready or one loading. Failed init/loads
// retry with a growing delay (15s, 30s, 60s... up to 5 min), and retry
// immediately when the internet comes back or the app returns from the
// background.
public class AdManager : MonoBehaviour
{
    public static AdManager Instance { get; private set; }

    [Header("LevelPlay IDs (from the LevelPlay dashboard)")]
    [Tooltip("App Key of the ANDROID app in LevelPlay.")]
    public string androidAppKey = "";
    [Tooltip("Rewarded ad unit ID of the ANDROID app.")]
    public string androidRewardedAdUnitId = "";
    [Tooltip("App Key of the iOS app in LevelPlay.")]
    public string iosAppKey = "";
    [Tooltip("Rewarded ad unit ID of the iOS app.")]
    public string iosRewardedAdUnitId = "";

    [Header("Retry")]
    [Tooltip("Delay before the first retry after a failed init/load. Doubles after each failure in a row.")]
    public float firstRetryDelay = 15f;
    [Tooltip("Longest wait between retries.")]
    public float maxRetryDelay = 300f;
    [Tooltip("If init or a load hasn't answered after this many seconds, give up on it and try again.")]
    public float requestTimeout = 60f;

    [Header("Reward")]
    [Tooltip("LevelPlay can report 'rewarded' slightly AFTER 'closed'. After a close, wait this long for the reward before treating it as skipped.")]
    public float rewardGraceSeconds = 2f;

#if UNITY_IOS
    private string AppKey => iosAppKey;
    private string RewardedAdUnitId => iosRewardedAdUnitId;
#else
    private string AppKey => androidAppKey;
    private string RewardedAdUnitId => androidRewardedAdUnitId;
#endif

    private LevelPlayRewardedAd rewardedAd;

    // SDK state
    private bool sdkInitialized = false;
    private bool isInitializing = false;
    private float initStartTime;
    private float nextInitTime = 0f;
    private int initFailures = 0;

    // Load state
    private bool isLoadingAd = false;
    private float loadStartTime;
    private float nextLoadTime = 0f;
    private int loadFailures = 0;

    // Show state
    private bool isShowingAd = false;
    private float showStartTime;
    private bool rewardEarned = false;
    private bool adClosed = false;
    private Action pendingOnRewarded;
    private Action pendingOnFailed;
    private Coroutine rewardGraceCoroutine;

    // LevelPlay callbacks can arrive off the main thread on some devices —
    // everything they trigger is queued here and run in Update().
    private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
    }

    void OnEnable()
    {
        NetworkStatusManager.OnInternetStatusChanged += OnInternetStatusChanged;
        LevelPlay.OnInitSuccess += OnInitSuccess;
        LevelPlay.OnInitFailed += OnInitFailed;
    }

    void OnDisable()
    {
        NetworkStatusManager.OnInternetStatusChanged -= OnInternetStatusChanged;
        LevelPlay.OnInitSuccess -= OnInitSuccess;
        LevelPlay.OnInitFailed -= OnInitFailed;
    }

    void Start()
    {
        if (string.IsNullOrEmpty(AppKey) || string.IsNullOrEmpty(RewardedAdUnitId))
            Debug.LogWarning("AdManager: LevelPlay App Key / Rewarded Ad Unit ID not set in the Inspector — ads are disabled.");

        StartCoroutine(Watchdog());
    }

    void Update()
    {
        while (mainThreadQueue.TryDequeue(out Action action))
        {
            try { action(); }
            catch (Exception e) { Debug.LogError($"AdManager: {e}"); }
        }
    }

    // ── Watchdog (main thread, whole session) ───────────────────────────
    IEnumerator Watchdog()
    {
        var wait = new WaitForSecondsRealtime(1f);

        while (true)
        {
            float now = Time.realtimeSinceStartup;
            bool configured = !string.IsNullOrEmpty(AppKey) && !string.IsNullOrEmpty(RewardedAdUnitId);

            // Init that never answered → try again.
            if (isInitializing && now - initStartTime > requestTimeout)
            {
                isInitializing = false;
                nextInitTime = now + NextDelay(ref initFailures);
            }

            // Load that never answered → try again.
            if (isLoadingAd && now - loadStartTime > requestTimeout)
            {
                isLoadingAd = false;
                nextLoadTime = now + NextDelay(ref loadFailures);
            }

            // Safety net: the "closed" callback never arrived.
            if (isShowingAd && now - showStartTime > 600f)
                FinishShow(false);

            if (configured && NetworkStatusManager.HasInternet)
            {
                if (!sdkInitialized && !isInitializing && now >= nextInitTime)
                {
                    isInitializing = true;
                    initStartTime = now;
                    LevelPlay.Init(AppKey);
                }
                else if (sdkInitialized && rewardedAd != null && !isLoadingAd && !isShowingAd
                         && now >= nextLoadTime && !rewardedAd.IsAdReady())
                {
                    isLoadingAd = true;
                    loadStartTime = now;
                    rewardedAd.LoadAd();
                }
            }

            yield return wait;
        }
    }

    float NextDelay(ref int failures)
    {
        failures++;
        return Mathf.Min(maxRetryDelay, firstRetryDelay * Mathf.Pow(2f, failures - 1));
    }

    // Internet back / app back from background → retry right away.
    void OnInternetStatusChanged(bool hasInternet)
    {
        if (!hasInternet) return;
        ResetRetryDelays();
    }

    void OnApplicationPause(bool paused)
    {
        if (!paused) ResetRetryDelays();
    }

    void ResetRetryDelays()
    {
        initFailures = 0;
        loadFailures = 0;
        nextInitTime = 0f;
        nextLoadTime = 0f;
    }

    // ── Init callbacks ───────────────────────────────────────────────────
    void OnInitSuccess(LevelPlayConfiguration config)
    {
        mainThreadQueue.Enqueue(() =>
        {
            isInitializing = false;
            if (sdkInitialized) return;
            sdkInitialized = true;
            initFailures = 0;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            // Prints which networks are correctly integrated (dev builds only).
            LevelPlay.ValidateIntegration();
#endif

            rewardedAd = new LevelPlayRewardedAd(RewardedAdUnitId);
            rewardedAd.OnAdLoaded += OnAdLoaded;
            rewardedAd.OnAdLoadFailed += OnAdLoadFailed;
            rewardedAd.OnAdDisplayFailed += OnAdDisplayFailed;
            rewardedAd.OnAdRewarded += OnAdRewarded;
            rewardedAd.OnAdClosed += OnAdClosed;
            nextLoadTime = 0f; // watchdog loads the first ad right away
        });
    }

    void OnInitFailed(LevelPlayInitError error)
    {
        mainThreadQueue.Enqueue(() =>
        {
            Debug.LogWarning($"AdManager: LevelPlay init failed — {error}");
            isInitializing = false;
            nextInitTime = Time.realtimeSinceStartup + NextDelay(ref initFailures);
        });
    }

    // ── Load callbacks ───────────────────────────────────────────────────
    void OnAdLoaded(LevelPlayAdInfo adInfo)
    {
        mainThreadQueue.Enqueue(() =>
        {
            isLoadingAd = false;
            loadFailures = 0;
        });
    }

    void OnAdLoadFailed(LevelPlayAdError error)
    {
        mainThreadQueue.Enqueue(() =>
        {
            Debug.LogWarning($"AdManager: rewarded ad failed to load — {error}");
            isLoadingAd = false;
            nextLoadTime = Time.realtimeSinceStartup + NextDelay(ref loadFailures);
        });
    }

    // ── Public API (unchanged) ───────────────────────────────────────────
    public bool IsRewardedAdReady()
    {
        return sdkInitialized && rewardedAd != null && !isShowingAd && rewardedAd.IsAdReady();
    }

    public void ShowRewardedAd(Action onRewarded, Action onFailed)
    {
        if (!IsRewardedAdReady())
        {
            onFailed?.Invoke();
            nextLoadTime = 0f; // let the watchdog try again right away
            return;
        }

        pendingOnRewarded = onRewarded;
        pendingOnFailed = onFailed;
        rewardEarned = false;
        adClosed = false;
        isShowingAd = true;
        showStartTime = Time.realtimeSinceStartup;

        rewardedAd.ShowAd();
    }

    // ── Show callbacks ───────────────────────────────────────────────────
    // "Rewarded" (watched to the end) and "closed" can arrive in EITHER
    // order, so the outcome is only decided once we know both — or once
    // the close has happened and the grace period ran out with no reward.
    void OnAdRewarded(LevelPlayAdInfo adInfo, LevelPlayReward reward)
    {
        mainThreadQueue.Enqueue(() =>
        {
            if (!isShowingAd) return;
            rewardEarned = true;
            if (adClosed) FinishShow(true);
        });
    }

    void OnAdClosed(LevelPlayAdInfo adInfo)
    {
        mainThreadQueue.Enqueue(() =>
        {
            if (!isShowingAd) return;
            adClosed = true;

            if (rewardEarned)
            {
                FinishShow(true);
            }
            else
            {
                if (rewardGraceCoroutine != null) StopCoroutine(rewardGraceCoroutine);
                rewardGraceCoroutine = StartCoroutine(WaitForLateReward());
            }
        });
    }

    IEnumerator WaitForLateReward()
    {
        yield return new WaitForSecondsRealtime(rewardGraceSeconds);
        rewardGraceCoroutine = null;
        if (isShowingAd) FinishShow(rewardEarned); // still nothing → closed early, no reward
    }

    void OnAdDisplayFailed(LevelPlayAdInfo adInfo, LevelPlayAdError error)
    {
        mainThreadQueue.Enqueue(() =>
        {
            Debug.LogWarning($"AdManager: rewarded ad failed to show — {error}");
            if (isShowingAd) FinishShow(false);
        });
    }

    void FinishShow(bool rewarded)
    {
        if (!isShowingAd) return;
        isShowingAd = false;

        if (rewardGraceCoroutine != null)
        {
            StopCoroutine(rewardGraceCoroutine);
            rewardGraceCoroutine = null;
        }

        Action onRewarded = pendingOnRewarded;
        Action onFailed = pendingOnFailed;
        pendingOnRewarded = null;
        pendingOnFailed = null;

        if (rewarded) onRewarded?.Invoke();
        else onFailed?.Invoke();

        // The used ad can't be shown again — load the next one right away.
        loadFailures = 0;
        nextLoadTime = 0f;
    }
}
