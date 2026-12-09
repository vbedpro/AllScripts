using UnityEngine;
#if UNITY_ANDROID
using Unity.Notifications.Android;
#endif
#if UNITY_IOS
using Unity.Notifications.iOS;
#endif

// Requires the "Mobile Notifications" package (com.unity.mobile.notifications)
// installed via Package Manager. Handles LOCAL notifications — scheduled
// entirely on the phone, no server involved:
//   - "Your offline earnings have expired..." (when the offline cap runs out)
//   - "Come hatch some rabbits!" (every day at 6 PM, phone's local time)
//
// Notifications that depend on things the phone can't know in advance
// (rank taken, guild contest started/ended) come from the server instead —
// see PushNotificationManager.cs and index.js.
public class NotificationManager : MonoBehaviour
{
    public static NotificationManager Instance { get; private set; }

    [Header("Android Channel (required once, on first launch)")]
    public string androidChannelId = "rabbit_universe_default";
    public string androidChannelName = "Rabbit Universe";
    public string androidChannelDescription = "Game reminders";

    [Header("Offline Earnings Expired Notification")]
    public string offlineEarningsTitle = "Rabbit Universe";
    public string offlineEarningsBody = "Your offline earnings have expired. Come claim your rabbits!";

    [Header("Daily Reminder (every day at this hour, phone's local time)")]
    public string dailyReminderTitle = "Rabbit Universe";
    public string dailyReminderBody = "Come hatch some rabbits!";
    [Range(0, 23)] public int dailyReminderHour = 18; // 6 PM
    [Range(0, 59)] public int dailyReminderMinute = 0;

    // Fixed IDs so we can cancel/replace a specific pending notification
    // rather than accumulating duplicates across repeated pause/quit cycles.
    private const int OfflineEarningsNotificationId = 1001;
    private const int DailyReminderNotificationId = 1002;

    void Awake()
    {
        Instance = this;
        DontDestroyOnLoad(gameObject);

#if UNITY_ANDROID
        var channel = new AndroidNotificationChannel
        {
            Id = androidChannelId,
            Name = androidChannelName,
            Importance = Importance.Default,
            Description = androidChannelDescription
        };
        AndroidNotificationCenter.RegisterNotificationChannel(channel);
#endif
    }

    void Start()
    {
        // New players get asked right after confirming their nickname
        // (AuthenticationPopUp). Returning players, who already have a
        // nickname, get asked here at launch if they haven't answered yet.
        if (PlayerPrefs.GetInt("RabbitUniverse_HasSetNickname", 0) == 1)
            NotificationPermission.Request(false);
        ScheduleDailyReminder();
    }

    // The actual pop-up lives in NotificationPermission.cs.
    public void RequestPermission()
    {
        NotificationPermission.Request(false);
    }

    // "Come hatch some rabbits!" every day at dailyReminderHour:Minute,
    // phone's local time. Re-scheduled on every launch (replacing the old
    // one), so changing the time/text in a future update applies cleanly.
    public void ScheduleDailyReminder()
    {
#if UNITY_ANDROID
        AndroidNotificationCenter.CancelScheduledNotification(DailyReminderNotificationId);

        System.DateTime now = System.DateTime.Now;
        System.DateTime firstFire = new System.DateTime(now.Year, now.Month, now.Day, dailyReminderHour, dailyReminderMinute, 0);
        if (firstFire <= now) firstFire = firstFire.AddDays(1); // already past today's time → start tomorrow

        var notification = new AndroidNotification
        {
            Title = dailyReminderTitle,
            Text = dailyReminderBody,
            FireTime = firstFire,
            RepeatInterval = System.TimeSpan.FromDays(1),
            ShouldAutoCancel = true
        };
        AndroidNotificationCenter.SendNotificationWithExplicitID(notification, androidChannelId, DailyReminderNotificationId);
#endif

#if UNITY_IOS
        iOSNotificationCenter.RemoveScheduledNotification(DailyReminderNotificationId.ToString());

        var notification = new iOSNotification
        {
            Identifier = DailyReminderNotificationId.ToString(),
            Title = dailyReminderTitle,
            Body = dailyReminderBody,
            ShowInForeground = false,
            Trigger = new iOSNotificationCalendarTrigger
            {
                Hour = dailyReminderHour,
                Minute = dailyReminderMinute,
                Repeats = true // every day, local time
            }
        };
        iOSNotificationCenter.ScheduleNotification(notification);
#endif
    }

    // Called by SaveManager right when the app pauses/quits — schedules a
    // notification for exactly when the offline earnings cap will run out.
    public void ScheduleOfflineEarningsExpired(float delaySeconds)
    {
        CancelOfflineEarningsNotification(); // clear any previous pending one first

        if (delaySeconds <= 0f) return;

        System.DateTime fireTime = System.DateTime.Now.AddSeconds(delaySeconds);

#if UNITY_ANDROID
        var notification = new AndroidNotification
        {
            Title = offlineEarningsTitle,
            Text = offlineEarningsBody,
            FireTime = fireTime,
            ShouldAutoCancel = true // dismisses itself from the notification tray when tapped, instead of lingering
        };
        AndroidNotificationCenter.SendNotificationWithExplicitID(notification, androidChannelId, OfflineEarningsNotificationId);
#endif

#if UNITY_IOS
        var timeTrigger = new iOSNotificationTimeIntervalTrigger
        {
            TimeInterval = new System.TimeSpan(0, 0, Mathf.Max(1, Mathf.RoundToInt(delaySeconds))),
            Repeats = false
        };

        var notification = new iOSNotification
        {
            Identifier = OfflineEarningsNotificationId.ToString(),
            Title = offlineEarningsTitle,
            Body = offlineEarningsBody,
            ShowInForeground = false,
            Trigger = timeTrigger
        };
        iOSNotificationCenter.ScheduleNotification(notification);
#endif
    }

    // Called when the app resumes (player is back, no longer needs the
    // reminder) — cancels the pending notification so it doesn't fire
    // while they're actively playing.
    public void CancelOfflineEarningsNotification()
    {
#if UNITY_ANDROID
        AndroidNotificationCenter.CancelScheduledNotification(OfflineEarningsNotificationId);
#endif
#if UNITY_IOS
        iOSNotificationCenter.RemoveScheduledNotification(OfflineEarningsNotificationId.ToString());
#endif
    }

}
