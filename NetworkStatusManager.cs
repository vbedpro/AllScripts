using UnityEngine;
using System.Collections;

// Tracks, locally and with no network calls of its own, whether the
// device currently has ANY internet connection — Wi-Fi OR mobile data.
// Used to block specific buttons (IAP, Free Ad reward, Leaderboard) that
// need a real connection to do anything useful.
//
// (This used to require Wi-Fi specifically and treated mobile data as
// "offline" — now any connection counts. The old Wi-Fi-named members at
// the bottom still work, they just forward to the new ones, so older
// scripts calling them don't need to change.)
//
// It's only a local check: a phone connected to a Wi-Fi router with no
// working internet behind it still reports "connected" here. Combine with
// each call's own failure handling (IAPManager's OnPurchaseFailed,
// GuildManager's null-return-on-failure, etc.) for real network errors —
// this is just the instant, local, "don't even try" gate.
public class NetworkStatusManager : MonoBehaviour
{
    public static NetworkStatusManager Instance { get; private set; }

    [Tooltip("How often (seconds) to re-check Application.internetReachability. Cheap, local check — no actual network traffic.")]
    public float pollIntervalSeconds = 5f;

    [Tooltip("Shown (via CenterScreenMessage) when an internet-gated button is tapped while offline.")]
    public string noInternetMessage = "Please connect to the internet";

    public static bool HasInternet { get; private set; } = false;

    // Fired any time the connection state actually changes (not every poll
    // tick) — e.g. LeaderboardManager uses this to retry sign-in the
    // moment the player reconnects.
    public static event System.Action<bool> OnInternetStatusChanged;

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
    }

    void Start()
    {
        CheckNow();
        StartCoroutine(PollLoop());
    }

    IEnumerator PollLoop()
    {
        while (true)
        {
            yield return new WaitForSecondsRealtime(pollIntervalSeconds);
            CheckNow();
        }
    }

    // Also re-check the instant the app comes back from the background —
    // the player may have toggled Wi-Fi/data while away, no need to wait
    // for the next poll tick.
    void OnApplicationPause(bool paused)
    {
        if (!paused) CheckNow();
    }

    void CheckNow()
    {
        bool nowHasInternet = Application.internetReachability != NetworkReachability.NotReachable;
        if (nowHasInternet != HasInternet)
        {
            HasInternet = nowHasInternet;
            OnInternetStatusChanged?.Invoke(HasInternet);
        }
    }

    // Call this from any internet-gated button's click handler, right
    // before doing the real thing it's supposed to do. Returns true if it's
    // safe to proceed; shows the "no internet" message and returns false if not.
    public static bool RequireInternetOrShowMessage()
    {
        if (HasInternet) return true;

        string message = Instance != null ? Instance.noInternetMessage : "Please connect to the internet";
        CenterScreenMessage.Instance?.ShowMessage(message);
        return false;
    }

    // ── Old Wi-Fi-named members — kept so existing callers (IAPManager,
    // FreeAdRewardButton) keep compiling. They now mean "any internet". ──
    public static bool HasWifi => HasInternet;
    public static bool RequireWifiOrShowMessage() => RequireInternetOrShowMessage();
    public static event System.Action<bool> OnWifiStatusChanged
    {
        add => OnInternetStatusChanged += value;
        remove => OnInternetStatusChanged -= value;
    }
}
