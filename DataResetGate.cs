using UnityEngine;

// One-time wipe for players coming from an older test build.
//
// Runs automatically before the first scene loads (no GameObject needed).
// If this device's saved "data epoch" is lower than CurrentEpoch, it wipes
// ALL local data (save, settings, guild state, tutorial progress...) and
// flags the sign-in to start over as a brand-new anonymous player. A fresh
// install already has nothing saved, so for real players this does nothing
// except remember the epoch.
//
// To force another full reset in a future build, just bump CurrentEpoch.
public static class DataResetGate
{
    // Bump this to wipe everyone who installed an older build.
    // 1 = official launch.
    public const int CurrentEpoch = 1;

    private const string EpochKey = "RabbitUniverse_DataEpoch";
    public const string PendingAuthResetKey = "RabbitUniverse_PendingAuthReset";

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void CheckEpoch()
    {
        if (PlayerPrefs.GetInt(EpochKey, 0) >= CurrentEpoch) return;

        PlayerPrefs.DeleteAll();
        PlayerPrefs.SetInt(EpochKey, CurrentEpoch);
        PlayerPrefs.SetInt(PendingAuthResetKey, 1); // LeaderboardManager drops the old sign-in
        PlayerPrefs.Save();
    }
}
