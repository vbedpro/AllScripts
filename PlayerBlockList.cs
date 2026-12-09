using UnityEngine;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Firebase.Functions;

// Players THIS device has blocked (via "Report & block" on the Global
// leaderboard). Stored locally in PlayerPrefs by player ID — nobody else
// is affected, and the blocked player is never told.
//
// Anywhere a player's row is drawn (LeaderboardRowUI / ContestParticipantRowUI),
// a blocked player shows as "PlayerName" with no cosmetics.
public static class PlayerBlockList
{
    public const string BlockedDisplayName = "PlayerName";
    private const string Key = "RabbitUniverse_BlockedPlayers";

    // Fired after a block is added — rows on screen refresh themselves.
    public static event Action OnChanged;

    private static HashSet<string> cache;

    static HashSet<string> Ids
    {
        get
        {
            if (cache == null)
            {
                cache = new HashSet<string>();
                string raw = PlayerPrefs.GetString(Key, "");
                foreach (string id in raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    cache.Add(id);
            }
            return cache;
        }
    }

    public static bool IsBlocked(string playerId)
    {
        return !string.IsNullOrEmpty(playerId) && Ids.Contains(playerId);
    }

    // Blocks locally right away, then files a report on the server
    // (fire-and-forget — the block works even if the report fails).
    public static void BlockAndReport(string playerId, string playerName)
    {
        if (string.IsNullOrEmpty(playerId)) return;

        if (Ids.Add(playerId))
        {
            PlayerPrefs.SetString(Key, string.Join(",", Ids));
            PlayerPrefs.Save();
        }

        OnChanged?.Invoke();
        _ = SendReportAsync(playerId, playerName);
    }

    static async Task SendReportAsync(string playerId, string playerName)
    {
        try
        {
            if (LeaderboardManager.Instance == null || !LeaderboardManager.Instance.IsFirebaseReady) return;

            var args = new Dictionary<string, object>
            {
                { "reportedPlayerId", playerId },
                { "reportedName", playerName ?? "" }
            };
            await FirebaseFunctions.DefaultInstance.GetHttpsCallable("reportPlayer").CallAsync(args);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"PlayerBlockList: report failed — {e.Message}");
        }
    }

    // Strips UGS's "#1234" suffix, same as the rows do.
    public static string CleanName(string ugsName)
    {
        string n = ugsName ?? "";
        int i = n.IndexOf('#');
        return i >= 0 ? n.Substring(0, i) : n;
    }

    // Called by account deletion — local wipe resets this too.
    public static void ClearCache() => cache = null;
}
