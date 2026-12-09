using UnityEngine;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Firebase.Messaging;
using Firebase.Functions;

// Server push notifications (Firebase Cloud Messaging). Requires the
// Firebase Messaging package (FirebaseMessaging.unitypackage, same version
// as your other Firebase packages).
//
// What this script does:
//   1. Gets this phone's FCM "address" (token) so the server can reach it.
//   2. Every time the game is opened or brought back from the background,
//      tells the server "player is here, current rank = X". That restarts
//      the server's 3-hour "someone took your rank" timer.
//
// The notifications themselves (rank taken, guild contest started/ended)
// are all decided and sent by the server (index.js) — nothing to do here.
//
// SETUP: put this on your persistent managers GameObject (same one as
// LeaderboardManager / NotificationManager).
public class PushNotificationManager : MonoBehaviour
{
    public static PushNotificationManager Instance { get; private set; }

    [Tooltip("Coming back to the game more often than this doesn't re-register the session (avoids spamming the server on quick app switches).")]
    public float minSecondsBetweenSessions = 30f;

    private bool messagingReady = false;
    private string fcmToken;
    private volatile string pendingNewToken; // set by Firebase's callback, handled on the main thread
    private bool sessionRegisteredOnce = false;
    private bool sessionNeedsRetry = false;
    private bool registering = false;
    private float lastSessionTime = -99999f;

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
    }

    void OnEnable()
    {
        NetworkStatusManager.OnInternetStatusChanged += OnInternetStatusChanged;
    }

    void OnDisable()
    {
        NetworkStatusManager.OnInternetStatusChanged -= OnInternetStatusChanged;
        if (messagingReady) FirebaseMessaging.TokenReceived -= OnTokenReceived;
    }

    IEnumerator Start()
    {
        // Firebase must be fully set up (dependencies checked + signed in)
        // before Messaging or Functions can be used.
        while (LeaderboardManager.Instance == null
               || !LeaderboardManager.Instance.IsReady
               || !LeaderboardManager.Instance.IsFirebaseReady)
            yield return new WaitForSecondsRealtime(1f);

        FirebaseMessaging.TokenReceived += OnTokenReceived;
        messagingReady = true;

        // The notification pop-up (iOS and Android) is shown by
        // NotificationPermission.cs after the nickname is confirmed.

        Task<string> tokenTask = FirebaseMessaging.GetTokenAsync();
        while (!tokenTask.IsCompleted) yield return null;
        if (!tokenTask.IsFaulted && !tokenTask.IsCanceled && !string.IsNullOrEmpty(tokenTask.Result))
            fcmToken = tokenTask.Result;

        _ = RegisterSessionAsync();

        // Main-thread loop for token refreshes (Firebase's callback may run
        // on a background thread).
        while (true)
        {
            string newToken = pendingNewToken;
            if (!string.IsNullOrEmpty(newToken))
            {
                pendingNewToken = null;
                if (newToken != fcmToken)
                {
                    fcmToken = newToken;
                    if (sessionRegisteredOnce) _ = UpdateTokenAsync(newToken);
                }
            }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

    void OnTokenReceived(object sender, TokenReceivedEventArgs e)
    {
        if (e != null && !string.IsNullOrEmpty(e.Token))
            pendingNewToken = e.Token; // plain field only — handled in Start's loop
    }

    // Back from the background = "opened the game" → restart the 3-hour timer.
    void OnApplicationPause(bool paused)
    {
        if (paused || !messagingReady) return;
        if (Time.realtimeSinceStartup - lastSessionTime < minSecondsBetweenSessions) return;
        _ = RegisterSessionAsync();
    }

    // The last registration failed (no internet) → try again once it's back.
    void OnInternetStatusChanged(bool hasInternet)
    {
        if (hasInternet && sessionNeedsRetry && messagingReady)
            _ = RegisterSessionAsync();
    }

    async Task RegisterSessionAsync()
    {
        if (registering) return;
        registering = true;
        lastSessionTime = Time.realtimeSinceStartup;

        try
        {
            // Current TRUE global rank (1-based), 0 if not on the board yet.
            int rank = 0;
            if (LeaderboardManager.Instance != null)
            {
                var own = await LeaderboardManager.Instance.FetchOwnScoreAsync();
                if (own != null) rank = own.Rank + 1; // service ranks are 0-based
            }

            var args = new Dictionary<string, object> { { "rank", rank } };
            if (!string.IsNullOrEmpty(fcmToken)) args["fcmToken"] = fcmToken;

            await FirebaseFunctions.DefaultInstance.GetHttpsCallable("registerPlayerSession").CallAsync(args);
            sessionRegisteredOnce = true;
            sessionNeedsRetry = false;
        }
        catch (Exception e)
        {
            sessionNeedsRetry = true;
            Debug.LogWarning($"PushNotificationManager: registerPlayerSession failed — {e.Message}");
        }
        finally
        {
            registering = false;
        }
    }

    async Task UpdateTokenAsync(string token)
    {
        try
        {
            var args = new Dictionary<string, object> { { "fcmToken", token } };
            await FirebaseFunctions.DefaultInstance.GetHttpsCallable("updateFcmToken").CallAsync(args);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"PushNotificationManager: updateFcmToken failed — {e.Message}");
        }
    }
}
