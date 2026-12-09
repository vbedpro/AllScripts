using UnityEngine;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Services.Core;
using Unity.Services.Authentication;
using Unity.Services.Leaderboards;
using Unity.Services.Leaderboards.Models;

// Handles Unity Gaming Services init/sign-in, periodic score submission
// (the player's lifetimeRabbits, used for ranking, plus extra display
// data carried in Metadata), and on-demand top-scores fetching.
//
// Requires the "Authentication" and "Leaderboards" UGS packages, and a
// project linked to Unity Cloud (Project Settings > Services).
//
// The leaderboard on the Dashboard should be configured with Update Type =
// Overwrite ("Latest score"). lifetimeRabbits never decreases, so this
// mostly behaves like "Keep Best" would anyway, but Overwrite keeps this
// robust if the ranking criteria ever changes back to a fluctuating stat.
public class LeaderboardManager : MonoBehaviour
{
    public static LeaderboardManager Instance;

    // Same key AuthenticationPopUp.cs uses — duplicated here since that
    // one's private, kept as an identical literal rather than exposing it
    // just for this one check.
    private const string HasSetNicknameKey = "RabbitUniverse_HasSetNickname";

    [Header("UGS")]
    [Tooltip("Must match the Leaderboard ID created in the Unity Cloud Dashboard.")]
    public string leaderboardId = "Leaderboard_V1";

    [Header("Score Submission")]
    [Tooltip("How often (seconds) this player's current rabbit count is pushed to the leaderboard.")]
    public float submitInterval = 30f;

    [Header("Fetch")]
    [Tooltip("Leaderboard displays a maximum of 999 ranked players.")]
    public int topEntryCount = 999;

    [Header("Reconnect")]
    [Tooltip("First retry delay (seconds) after a failed sign-in. Doubles after every failure, up to Max Retry Interval — so a long offline session doesn't hammer the network (or the Google Play Services prompt Firebase can show).")]
    public float retryIntervalSeconds = 5f;
    public float maxRetryIntervalSeconds = 60f;

    // True once Unity Gaming Services sign-in has succeeded — everything
    // leaderboard/nickname-related waits on this. Can flip true mid-session
    // (e.g. the player launched offline and reconnected later).
    public bool IsReady { get; private set; } = false;

    // True once Firebase sign-in has ALSO succeeded — guilds/contests wait
    // on this one (GuildManager), since Firestore calls fail without it.
    // Tracked separately so a Firebase hiccup never blocks the plain
    // leaderboard, which only needs UGS.
    public bool IsFirebaseReady { get; private set; } = false;

    private bool isSubmitting = false;
    private bool isInitializing = false;
    private float currentRetryInterval;

    void Awake()
    {
        if (Instance == null) Instance = this;
        else { Destroy(gameObject); return; }

        currentRetryInterval = retryIntervalSeconds;
    }

    void OnEnable()
    {
        if (CosmeticEquipManager.Instance != null)
            CosmeticEquipManager.Instance.OnEquipChanged += OnEquipChanged;
    }

    void OnDisable()
    {
        if (CosmeticEquipManager.Instance != null)
            CosmeticEquipManager.Instance.OnEquipChanged -= OnEquipChanged;
    }

    // Resubmit right away on equip/unequip, instead of waiting up to
    // submitInterval seconds — other players should see a new equip
    // change promptly rather than stale for a while.
    void OnEquipChanged(CosmeticType type)
    {
        if (IsReady) SubmitScoreNow();
    }

    void Start()
    {
        // Connection coming back (Wi-Fi or mobile data) = retry right away instead of waiting for the
        // next retry tick.
        NetworkStatusManager.OnInternetStatusChanged += OnInternetStatusChanged;

        StartCoroutine(SubmitLoop());
        StartCoroutine(RetryLoop());
        _ = TryInitializeAsync();
    }

    void OnDestroy()
    {
        NetworkStatusManager.OnInternetStatusChanged -= OnInternetStatusChanged;
    }

    void OnInternetStatusChanged(bool hasInternet)
    {
        if (!hasInternet) return;
        if (IsReady && IsFirebaseReady) return;

        currentRetryInterval = retryIntervalSeconds; // fresh connection — reset the backoff
        _ = TryInitializeAsync();
    }

    // Keeps retrying sign-in until BOTH UGS and Firebase are up. This is
    // what makes the online features come back on their own once the
    // player reconnects — previously sign-in was attempted exactly once at
    // launch, so launching offline left leaderboard/guilds dead until the
    // app was fully restarted. Works for cellular too (not just Wi-Fi),
    // since it checks plain internet reachability.
    IEnumerator RetryLoop()
    {
        while (!IsReady || !IsFirebaseReady)
        {
            yield return new WaitForSecondsRealtime(currentRetryInterval);

            if (IsReady && IsFirebaseReady) yield break;
            if (Application.internetReachability == NetworkReachability.NotReachable) continue; // no point trying, doesn't count as a failure

            _ = TryInitializeAsync();
        }
    }

    async Task TryInitializeAsync()
    {
        if (isInitializing) return;
        if (IsReady && IsFirebaseReady) return;
        isInitializing = true;

        try
        {
            // ── Unity Gaming Services (leaderboard, nickname) ──
            if (!IsReady)
            {
                if (UnityServices.State != ServicesInitializationState.Initialized)
                    await UnityServices.InitializeAsync();

                // Coming from an old test build (see DataResetGate): forget
                // the old account so this device signs in as a brand-new
                // player with a new Player ID.
                if (PlayerPrefs.GetInt(DataResetGate.PendingAuthResetKey, 0) == 1)
                {
                    if (AuthenticationService.Instance.IsSignedIn)
                        AuthenticationService.Instance.SignOut();
                    AuthenticationService.Instance.ClearSessionToken();
                    PlayerPrefs.DeleteKey(DataResetGate.PendingAuthResetKey);
                    PlayerPrefs.Save();
                }

                if (!AuthenticationService.Instance.IsSignedIn)
                    await AuthenticationService.Instance.SignInAnonymouslyAsync();

                IsReady = true;
            }

            // ── Firebase (guilds/contests), same Player ID ──
            if (!IsFirebaseReady)
            {
                IsFirebaseReady = FirebaseBridge.Instance == null || await FirebaseBridge.Instance.SignInToFirebase();
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("LeaderboardManager: sign-in attempt failed (will retry) — " + e.Message);
        }
        finally
        {
            isInitializing = false;
        }

        if (IsReady && IsFirebaseReady)
            currentRetryInterval = retryIntervalSeconds;
        else
            currentRetryInterval = Mathf.Min(currentRetryInterval * 2f, maxRetryIntervalSeconds);
    }

    IEnumerator SubmitLoop()
    {
        // Small delay so GameManager/SaveManager have loaded the real
        // totalRabbits value before we ever submit a score.
        yield return new WaitForSeconds(2f);
        while (true)
        {
            if (IsReady) SubmitScoreNow();
            yield return new WaitForSeconds(submitInterval);
        }
    }

    // Submits immediately whenever the app goes to background or closes,
    // instead of leaving the leaderboard stale by up to submitInterval
    // seconds for the entire time the player is offline. This doesn't
    // (and can't) make other players see this player's score continue
    // rising while their app is genuinely closed — that would need
    // server-side logic — but it does close the gap between "true score
    // at the moment of closing" and "what was last actually submitted."
    void OnApplicationPause(bool paused)
    {
        if (paused && IsReady) SubmitScoreNow();
    }

    void OnApplicationQuit()
    {
        if (IsReady) SubmitScoreNow();
    }

    // Fire-and-forget submission of the player's lifetime rabbit count
    // (used for ranking/sorting) plus extra row data via Metadata.
    public async void SubmitScoreNow()
    {
        if (!IsReady || GameManager.Instance == null) return;
        if (isSubmitting) return;

        // Never submit a score before the player has actually set a
        // nickname. Every anonymous UGS sign-in (which happens fresh on
        // every test install/reinstall/cleared app data) would otherwise
        // immediately submit a junk 0-score entry the instant the game
        // launches, polluting the leaderboard with orphaned test entries
        // that never represent a real player.
        if (!PlayerPrefs.HasKey(HasSetNicknameKey)) return;

        isSubmitting = true;
        try
        {
            double score = (double)GameManager.Instance.lifetimeRabbits;

            LeaderboardScoreMetadata metadata = new LeaderboardScoreMetadata
            {
                bigBangCount    = PrestigeManager.Instance != null ? PrestigeManager.Instance.prestigeCount : 0,
                lifetimeRabbits = GameManager.Instance.lifetimeRabbits,
                country         = LocationService.Instance != null && LocationService.Instance.IsReady ? LocationService.Instance.CountryCode : "",
                latitude        = LocationService.Instance != null && LocationService.Instance.IsReady ? LocationService.Instance.Latitude : 0f,
                longitude       = LocationService.Instance != null && LocationService.Instance.IsReady ? LocationService.Instance.Longitude : 0f,
                lastOfflineEarnings = SaveManager.LastOfflineEarnings,
                equippedNickname    = CosmeticEquipManager.Instance != null ? (CosmeticEquipManager.Instance.GetEquipped(CosmeticType.Nickname) ?? "") : "",
                nicknameColorIndex  = CosmeticEquipManager.Instance != null && !string.IsNullOrEmpty(CosmeticEquipManager.Instance.GetEquipped(CosmeticType.Nickname))
                                        ? CosmeticEquipManager.Instance.GetActivationCount(CosmeticEquipManager.Instance.GetEquipped(CosmeticType.Nickname))
                                        : 0,
                equippedBackground  = CosmeticEquipManager.Instance != null ? (CosmeticEquipManager.Instance.GetEquipped(CosmeticType.Background) ?? "") : "",
                guildId          = GuildManager.Instance != null ? (GuildManager.Instance.MyGuildId ?? "") : "",
                guildName        = GuildManager.Instance != null ? (GuildManager.Instance.MyGuildName ?? "") : "",
                guildLogoShape   = GuildManager.Instance != null ? (GuildManager.Instance.MyGuildLogoShape ?? "") : "",
                guildLogoColor   = GuildManager.Instance != null ? (GuildManager.Instance.MyGuildLogoColor ?? "") : "",
                contestProgress  = GuildManager.Instance != null ? GuildManager.Instance.MyContestProgress : 0
            };

            await LeaderboardsService.Instance.AddPlayerScoreAsync(
                leaderboardId,
                score,
                new AddPlayerScoreOptions { Metadata = metadata }
            );

            // Same cadence as the leaderboard score itself — keeps the
            // guild's denormalized totalLifetimeRabbits fresh server-side,
            // which is what lets a guild's BreedRabbits contest target
            // scale off its own members' real lifetime rabbit count at
            // match time (see GuildManager.ReportLifetimeRabbitsAsync).
            if (GuildManager.Instance != null && GuildManager.Instance.HasGuild)
                _ = GuildManager.Instance.ReportLifetimeRabbitsAsync(GameManager.Instance.lifetimeRabbits);
        }
        catch (Exception e)
        {
            Debug.LogWarning("LeaderboardManager: score submit failed — " + e.Message);
        }
        finally
        {
            isSubmitting = false;
        }
    }

    // Returns top entries (already sorted by the service, metadata included), or null on failure.
    public async Task<List<LeaderboardEntry>> FetchTopScoresAsync()
    {
        if (!IsReady) return null;
        try
        {
            var response = await LeaderboardsService.Instance.GetScoresAsync(
                leaderboardId,
                new GetScoresOptions { Limit = topEntryCount, IncludeMetadata = true }
            );
            return new List<LeaderboardEntry>(response.Results);
        }
        catch (Exception e)
        {
            Debug.LogWarning("LeaderboardManager: fetch failed — " + e.Message);
            return null;
        }
    }
    // Returns the local player's own entry (score, TRUE global rank, and
    // metadata) regardless of whether they're inside the top-999 list.
    // Returns null if the player hasn't submitted a score yet, or on failure.
    public async Task<LeaderboardEntry> FetchOwnScoreAsync()
    {
        if (!IsReady) return null;
        try
        {
            return await LeaderboardsService.Instance.GetPlayerScoreAsync(
                leaderboardId,
                new GetPlayerScoreOptions { IncludeMetadata = true }
            );
        }
        catch (Exception e)
        {
            Debug.LogWarning("LeaderboardManager: own-score fetch failed — " + e.Message);
            return null;
        }
    }

    // Fetches specific players' entries (score, TRUE global rank, metadata)
    // in one request, wherever they sit on the leaderboard — not just the
    // top 999. Used for guild member lists, so a member ranked #50,000
    // still shows their real rank and stats. Players who never submitted a
    // score simply aren't in the result. Returns null on failure.
    public async Task<List<LeaderboardEntry>> FetchScoresByPlayerIdsAsync(List<string> playerIds)
    {
        if (!IsReady || playerIds == null || playerIds.Count == 0) return null;
        try
        {
            var response = await LeaderboardsService.Instance.GetScoresByPlayerIdsAsync(
                leaderboardId,
                playerIds,
                new GetScoresByPlayerIdsOptions { IncludeMetadata = true }
            );
            return new List<LeaderboardEntry>(response.Results);
        }
        catch (Exception e)
        {
            Debug.LogWarning("LeaderboardManager: fetch-by-ids failed — " + e.Message);
            return null;
        }
    }

    // Same conversion as LeaderboardUI.ToRowData, but static so it works
    // without a LeaderboardUI reference (e.g. from GuildManager).
    public static LeaderboardUI.RowData ToRowData(LeaderboardEntry entry)
    {
        LeaderboardScoreMetadata meta = ParseMetadata(entry.Metadata);
        return new LeaderboardUI.RowData
        {
            playerId = entry.PlayerId,
            playerName = entry.PlayerName,
            bigBangCount = meta.bigBangCount,
            lifetimeRabbits = meta.lifetimeRabbits,
            country = meta.country,
            latitude = meta.latitude,
            longitude = meta.longitude,
            equippedNickname = meta.equippedNickname,
            nicknameColorIndex = meta.nicknameColorIndex,
            equippedBackground = meta.equippedBackground,
            guildId = meta.guildId
        };
    }

    public static LeaderboardScoreMetadata ParseMetadata(string json)
    {
        if (string.IsNullOrEmpty(json)) return new LeaderboardScoreMetadata();
        try
        {
            return JsonUtility.FromJson<LeaderboardScoreMetadata>(json) ?? new LeaderboardScoreMetadata();
        }
        catch
        {
            return new LeaderboardScoreMetadata();
        }
    }
}

// Extra per-score data that doesn't fit the base score/name fields.
// Serialized to/from JSON automatically by the Leaderboards SDK.
[Serializable]
public class LeaderboardScoreMetadata
{
    public int bigBangCount;
    public long lifetimeRabbits;
    public string country; // ISO country code (e.g. "FR")
    public float latitude;
    public float longitude;
    public long lastOfflineEarnings;

    // Currently equipped cosmetics — empty string means nothing equipped
    // for that slot. Read by anyone viewing this player's leaderboard
    // row/profile, so cosmetics stay visible even while the player is offline.
    public string equippedNickname;
    // Which color this player has cycled the Colored Nickname cosmetic to
    // (activation count at time of last submit — same 1-based/modulo
    // scheme LeaderboardRowUI already uses locally). Without this, every
    // OTHER player's row fell back to CosmeticEquipManager.Instance
    // (the LOCAL device's own cycling history) to pick a color, which is
    // why every row but your own always rendered as color index 0 (blue)
    // regardless of what that player actually had equipped.
    public int nicknameColorIndex;
    public string equippedBackground;

    // Guild affiliation — self-tagged on the PLAYER's own entry (never
    // written by anyone else), which is what makes instant, leader-offline
    // joins possible: joining a guild only ever requires writing to your
    // own score entry. guildId empty/null means "no guild". guildName,
    // guildLogoShape, and guildLogoColor are a denormalized COPY of the
    // guild's own display info at the time of joining — cheap for anyone
    // viewing this player's row to show "member of [Guild Name]" without
    // a second fetch, but can go stale if the guild is later renamed/
    // restyled until this player's metadata resubmits (e.g. next
    // submitInterval tick) or GuildManager explicitly refreshes it.
    public string guildId;
    public string guildName;
    public string guildLogoShape;
    public string guildLogoColor; // hex string, e.g. "#3388FF"

    // This player's own progress toward the CURRENT guild contest
    // objective (if any) — a delta computed client-side against a
    // baseline snapshotted when the contest started, not a lifetime
    // total. Guild-wide contest progress is the SUM of every member's
    // value here, computed server-side via GetGuildContestProgress.
    public long contestProgress;
}
