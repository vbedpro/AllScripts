using System.Collections;
using UnityEngine;

// Shows the "Allow Rabbit Universe to send notifications?" system pop-up.
//
// Fully self-contained: it creates its own hidden GameObject the first time
// it's used, so there is NOTHING to set up in the scene or Inspector.
//
// Android: talks to Android directly (Activity.requestPermissions), without
// going through Unity's Permission class or the Mobile Notifications package.
//
// iOS: shows the standard iOS notification pop-up (and registers for push).
//
// Usage:  NotificationPermission.Request(true);   // after nickname Confirm
//         NotificationPermission.Request(false);  // at launch (returning players)
public class NotificationPermission : MonoBehaviour
{
    private const string LogTag = "[NotifPerm] ";

    private static NotificationPermission runner;
    private bool busy;
    private bool lostFocus;

    public static void Request(bool fromConfirm)
    {
        if (runner == null)
        {
            var go = new GameObject("NotificationPermission");
            DontDestroyOnLoad(go);
            runner = go.AddComponent<NotificationPermission>();
        }
        runner.StartRequest(fromConfirm);
    }

    private void StartRequest(bool fromConfirm)
    {
        if (busy) return;
#if UNITY_ANDROID && !UNITY_EDITOR
        StartCoroutine(AndroidFlow(fromConfirm));
#elif UNITY_IOS && !UNITY_EDITOR
        StartCoroutine(IOSFlow());
#else
        Debug.Log(LogTag + "skipped in the Editor (only works on a real phone)");
#endif
    }

    // The system pop-up takes focus away from the game while it's on screen.
    // That's how we know whether it actually appeared.
    void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus) lostFocus = true;
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private const string PostNotifications = "android.permission.POST_NOTIFICATIONS";

    private IEnumerator AndroidFlow(bool fromConfirm)
    {
        busy = true;

        AndroidJavaObject activity = null;
        bool enabled = false;
        bool requested = false;

        try
        {
            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            if (activity == null)
                activity = UnityEngine.Android.AndroidApplication.currentActivity;

            int sdk;
            using (var version = new AndroidJavaClass("android.os.Build$VERSION"))
                sdk = version.GetStatic<int>("SDK_INT");

            int targetSdk;
            using (var info = activity.Call<AndroidJavaObject>("getApplicationInfo"))
                targetSdk = info.Get<int>("targetSdkVersion");

            enabled = AreNotificationsEnabled(activity);

            Debug.Log(LogTag + "fromConfirm=" + fromConfirm + " android=" + sdk + " targetSdk=" + targetSdk + " enabled=" + enabled);

            // Android 13+ (API 33) with a target of 33+ is the only case that
            // has a runtime pop-up. Older phones have notifications on by default.
            if (!enabled && sdk >= 33 && targetSdk >= 33)
            {
                lostFocus = false;
                AndroidJavaObject act = activity;
                act.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                {
                    try
                    {
                        act.Call("requestPermissions", new string[] { PostNotifications }, 4242);
                    }
                    catch (System.Exception e)
                    {
                        Debug.LogError(LogTag + "requestPermissions failed: " + e);
                    }
                }));
                requested = true;
                Debug.Log(LogTag + "pop-up requested");
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError(LogTag + "setup failed: " + e);
        }

        if (enabled)
        {
            busy = false;
            yield break; // already allowed, nothing to do
        }

        if (requested)
        {
            // Give the pop-up up to 3 seconds to appear.
            float waited = 0f;
            while (!lostFocus && waited < 3f)
            {
                waited += Time.unscaledDeltaTime;
                yield return null;
            }

            if (lostFocus)
            {
                // The pop-up is on screen. Wait for the player to answer.
                while (!Application.isFocused) yield return null;
                yield return null;
                Debug.Log(LogTag + "player answered, enabled=" + SafeEnabled(activity));
                busy = false;
                yield break;
            }

            Debug.LogWarning(LogTag + "pop-up did not appear");
        }

        busy = false;
    }

    private static bool AreNotificationsEnabled(AndroidJavaObject activity)
    {
        using (var nm = activity.Call<AndroidJavaObject>("getSystemService", "notification"))
            return nm.Call<bool>("areNotificationsEnabled");
    }

    private static bool SafeEnabled(AndroidJavaObject activity)
    {
        try { return activity != null && AreNotificationsEnabled(activity); }
        catch { return false; }
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    private IEnumerator IOSFlow()
    {
        busy = true;
        // 1) Notifications. true = also register for remote (Firebase) push.
        using (var req = new Unity.Notifications.iOS.AuthorizationRequest(
            Unity.Notifications.iOS.AuthorizationOption.Alert
            | Unity.Notifications.iOS.AuthorizationOption.Sound
            | Unity.Notifications.iOS.AuthorizationOption.Badge, true))
        {
            while (!req.IsFinished) yield return null;
            Debug.Log(LogTag + "iOS notifications granted=" + req.Granted);
        }

        // 2) Ad tracking (ATT) pop-up, right after. Needs the "iOS 14
        // Advertising Support" package; looked up by name so this script
        // still compiles if the package is missing.
        yield return new WaitForSecondsRealtime(0.5f);
        yield return TrackingFlow();
        busy = false;
    }

    private IEnumerator TrackingFlow()
    {
        System.Type binding = System.Type.GetType(
            "Unity.Advertisement.IosSupport.ATTrackingStatusBinding, Unity.Advertisement.IosSupport");
        if (binding == null)
        {
            Debug.LogWarning(LogTag + "iOS 14 Advertising Support package not found, skipping ATT");
            yield break;
        }

        var getStatus = binding.GetMethod("GetAuthorizationTrackingStatus");
        var request = binding.GetMethod("RequestAuthorizationTracking");
        if (getStatus == null || request == null) yield break;

        string status = getStatus.Invoke(null, null).ToString();
        Debug.Log(LogTag + "ATT status before: " + status);
        if (status != "NOT_DETERMINED") yield break; // already answered

        request.Invoke(null, null);

        // Wait (max 2 min) for the player to answer.
        float waited = 0f;
        while (waited < 120f && getStatus.Invoke(null, null).ToString() == "NOT_DETERMINED")
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
        Debug.Log(LogTag + "ATT status after: " + getStatus.Invoke(null, null));
    }
#endif
}
