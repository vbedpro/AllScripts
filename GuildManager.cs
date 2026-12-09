using UnityEngine;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Leaderboards;
using Unity.Services.Leaderboards.Models;
using Firebase.Functions;
using Firebase.Firestore;

// Core Guild system. Design summary (see chat history for full reasoning):
//
//   MIGRATED TO FIREBASE (Firestore + Cloud Functions) for guild lifecycle
//   (Create/Join/Leave/browse) — see CallFirebaseFunction below. This
//   replaces the old "guild = a Leaderboards entry owned by its leader"
//   design, which required awkward workarounds (TransferGuildLeadership,
//   memberPlayerIds arrays prone to clobbering) since Leaderboards has no
//   real transactions and only the entry owner can write to it. Firestore
//   has neither limitation: any authenticated member can safely read/have
//   writes routed through Cloud Functions using real transactions, and
//   members are their own subcollection documents, not a shared array.
//
//   Search/Matchmaking/Contest-progress are ALSO now migrated. Search
//   state changes (start/cancel) go through startSearch/cancelSearch;
//   matchmaking is fully server-driven via the scheduled matchmakingSweep
//   Cloud Function (no client trigger); contest resolution is likewise
//   server-driven via contestResolutionSweep. Every device gets pushed
//   updates instantly through a real-time Firestore listener on its own
//   guild document (see AttachGuildListener/OnGuildSnapshot below) instead
//   of polling — this is what actually fixes "other player's screen never
//   updated" and the two-guilds-stuck-searching bugs.
//
//   NOT YET DONE: the scalability hardening discussed separately (event-
//   driven contest resolution via Firestore triggers + denormalized
//   running totals; bucketing guilds by member count for matchmaking
//   instead of O(n^2) full comparison). Fine functionally at current
//   scale, flagged for before a big player-count ramp-up.
public class GuildManager : MonoBehaviour
{
    public static GuildManager Instance;

    [Header("UGS")]
    [Tooltip("Must match the GUILDS leaderboard ID created in the Unity Cloud Dashboard — separate from the player leaderboard.")]
    public string guildsLeaderboardId = "GuildsLeaderboard";

    [Header("Rules")]
    [Tooltip("Minimum BigBang (prestige) count required to create, join, or even view the Guilds tab.")]
    public int minBigBangsToUnlock = 10;
    [Tooltip("Maximum members per guild, leader included.")]
    public int maxMembers = 5;

    [Header("Fetch")]
    [Tooltip("Max guilds the Guilds list will load in total (it loads them a page at a time as you scroll).")]
    public int topGuildCount = 999;

    public bool IsReady { get; private set; } = false;

    // ---- Guild-action lock ----
    // While ANY guild action is waiting on the backend (create / join /
    // leave / search contest), every guild button is greyed out and
    // unclickable (see GuildActionButtonLock), so rapid taps can't stack
    // up overlapping requests — e.g. joining two guilds at once. Released
    // once the server has answered and local state has been updated.
    [Header("Guild Action Lock")]
    [Tooltip("Safety net: if the backend never answers (bad connection), the guild buttons unlock again after this many seconds so the player isn't stuck.")]
    public float guildActionTimeoutSeconds = 20f;

    public static bool IsGuildActionBusy => Instance != null && Instance._busyToken != 0;
    // Static so buttons can subscribe even if they wake up before GuildManager does.
    public static event Action OnGuildActionBusyChanged;

    private int _busyToken = 0;
    private int _lastBusyToken = 0;
    private Coroutine _busyTimeoutCoroutine;

    private int BeginGuildAction()
    {
        _lastBusyToken = _lastBusyToken == int.MaxValue ? 1 : _lastBusyToken + 1;
        _busyToken = _lastBusyToken;

        if (_busyTimeoutCoroutine != null) StopCoroutine(_busyTimeoutCoroutine);
        _busyTimeoutCoroutine = StartCoroutine(GuildActionTimeout(_busyToken));

        OnGuildActionBusyChanged?.Invoke();
        return _busyToken;
    }

    // Only releases the lock if it still belongs to this action — a call
    // that already timed out can't unlock a NEWER action that's in flight.
    private void EndGuildAction(int token)
    {
        if (_busyToken != token) return;
        _busyToken = 0;

        if (_busyTimeoutCoroutine != null) { StopCoroutine(_busyTimeoutCoroutine); _busyTimeoutCoroutine = null; }
        OnGuildActionBusyChanged?.Invoke();
    }

    private IEnumerator GuildActionTimeout(int token)
    {
        yield return new WaitForSecondsRealtime(Mathf.Max(1f, guildActionTimeoutSeconds));
        _busyTimeoutCoroutine = null;
        if (_busyToken != token) yield break;

        Debug.LogWarning("GuildManager: guild action timed out waiting for the backend — unlocking guild buttons.");
        _busyToken = 0;
        OnGuildActionBusyChanged?.Invoke();
    }

    // ---- "Guild data loaded" state (GuildStatus loading text) ----
    // False until sign-in is done AND, for a player who's already in a
    // guild on launch, the first live snapshot of that guild has arrived
    // (so GuildStatus never shows stale cached info first). Falls back to
    // true after initialSnapshotTimeoutSeconds so a failed listener can
    // never leave the panel stuck on "loading" forever.
    [Tooltip("Max seconds GuildStatus waits for the first live guild snapshot on launch before showing cached data anyway.")]
    public float initialSnapshotTimeoutSeconds = 8f;
    private bool _awaitingInitialSnapshot = false;
    private float _initialSnapshotWaitStart = 0f;

    public bool IsGuildStateLoaded =>
        IsReady && (!_awaitingInitialSnapshot || Time.realtimeSinceStartup - _initialSnapshotWaitStart >= initialSnapshotTimeoutSeconds);

    // ---- Local player's current guild affiliation (persisted, and what
    // gets copied into this player's own leaderboard metadata on submit) ----
    private const string GuildIdKey = "RabbitUniverse_GuildId";
    private const string GuildNameKey = "RabbitUniverse_GuildName";
    private const string GuildLogoShapeKey = "RabbitUniverse_GuildLogoShape";
    private const string GuildLogoColorKey = "RabbitUniverse_GuildLogoColor";
    private const string GuildLogoIconTintColorKey = "RabbitUniverse_GuildLogoIconTintColor";
    private const string GuildIsLeaderKey = "RabbitUniverse_GuildIsLeader";
    private const string GuildRankKey = "RabbitUniverse_GuildRank";
    private const string GuildContestsWonKey = "RabbitUniverse_GuildContestsWon";
    // Separate from GuildContestsWonKey above, which mirrors the CURRENT
    // guild's own win count (resets/changes whenever the player switches
    // or leaves a guild — see ClearLocalGuildStateOnly). This one is the
    // player's own PERSONAL lifetime total across every guild they've ever
    // been part of, never reset — this is what the Crowns Background
    // cosmetic achievements (AchievementsManager.ReportGuildContestsWon)
    // are meant to track, per the spec ("tied to the lifetime contest wins
    // of the player, rather than the win count of the guild he is
    // currently a member of").
    private const string MyLifetimeContestWinsKey = "RabbitUniverse_MyLifetimeContestWins";
    private const string GuildMemberCountKey = "RabbitUniverse_GuildMemberCount";
    private const string GuildLeaderIdKey = "RabbitUniverse_GuildLeaderId";
    private const string GuildSearchingForContestKey = "RabbitUniverse_GuildSearchingForContest";
    private const string GuildInContestKey = "RabbitUniverse_GuildInContest";
    private const string GuildContestOpponentIdKey = "RabbitUniverse_GuildContestOpponentId";
    private const string GuildContestOpponentNameKey = "RabbitUniverse_GuildContestOpponentName";
    private const string GuildContestOpponentLogoShapeKey = "RabbitUniverse_GuildContestOpponentLogoShape";
    private const string GuildContestOpponentLogoColorKey = "RabbitUniverse_GuildContestOpponentLogoColor";
    private const string GuildContestOpponentLogoIconTintColorKey = "RabbitUniverse_GuildContestOpponentLogoIconTintColor";
    private const string GuildContestOpponentLeaderIdKey = "RabbitUniverse_GuildContestOpponentLeaderId";
    private const string GuildContestObjectiveTypeKey = "RabbitUniverse_GuildContestObjectiveType";
    private const string GuildContestProgressBaselineKey = "RabbitUniverse_GuildContestProgressBaseline";
    private const string GuildContestRewardAmountKey = "RabbitUniverse_GuildContestRewardAmount";
    private const string GuildContestObjectiveTargetKey = "RabbitUniverse_GuildContestObjectiveTarget";
    private const string GuildContestPhaseKey = "RabbitUniverse_GuildContestPhase";
    private const string GuildContestResultKey = "RabbitUniverse_GuildContestResult";
    private const string GuildContestRewardPerMemberKey = "RabbitUniverse_GuildContestRewardPerMember";
    private const string GuildContestResultsUntilUnixKey = "RabbitUniverse_GuildContestResultsUntilUnix";
    private const string GuildContestStartUnixKey = "RabbitUniverse_GuildContestStartUnix";

    public string MyGuildId { get; private set; }
    public string MyGuildName { get; private set; }
    public string MyGuildLogoShape { get; private set; }
    public string MyGuildLogoColor { get; private set; }
    public string MyGuildLogoIconTintColor { get; private set; }
    public bool IsGuildLeader { get; private set; }
    public bool HasGuild => !string.IsNullOrEmpty(MyGuildId);

    public int MyGuildRank { get; private set; }
    public int MyGuildContestsWon { get; private set; }
    [Tooltip("The player's own PERSONAL lifetime contest win count — never reset by switching/leaving guilds (unlike MyGuildContestsWon above). Feeds the Crowns Background cosmetic achievements.")]
    public int MyLifetimeContestWins { get; private set; }
    public int MyGuildMemberCount { get; private set; }
    [Tooltip("Cached so a NON-leader member can still tell Cloud Code whose entry to update — a client can only fetch/edit its OWN leaderboard entry directly, never an arbitrary other player's, which is exactly why Search Contest needs to go through Cloud Code's admin-level access in the first place.")]
    public string MyGuildLeaderId { get; private set; }
    public bool MySearchingForContest { get; private set; }
    public bool MyInContest { get; private set; }
    public string MyContestOpponentGuildId { get; private set; }
    public string MyContestOpponentGuildName { get; private set; }
    public string MyContestOpponentLogoShape { get; private set; }
    public string MyContestOpponentLogoColor { get; private set; }
    public string MyContestOpponentLogoIconTintColor { get; private set; }
    public string MyContestOpponentLeaderId { get; private set; }

    [Tooltip("The current contest's objective type (e.g. \"BreedRabbits\"). Decided once by TryMatchmakeGuild at match time, same for both guilds.")]
    public string MyContestObjectiveType { get; private set; }
    [Tooltip("Snapshot of the relevant lifetime stat taken the MOMENT this contest started — contest progress is always CURRENT minus this baseline, never a lifetime total.")]
    public long MyContestProgressBaseline { get; private set; }
    [Tooltip("The reward pool for the CURRENT contest, decided once at match time (450 x whichever guild had fewer members when matched) and fixed for the contest's duration.")]
    public long MyContestRewardAmount { get; private set; }
    [Tooltip("This contest's progress target — decided server-side once at match time (scaled from the shared matched member count, same one the reward pool uses; BreedRabbits additionally scales THIS guild's own total lifetime rabbits) and fixed for the contest's duration regardless of later roster changes. Replaces the old flat per-objective-type constant.")]
    public long MyContestObjectiveTarget { get; private set; }

    // ---- Post-contest Results phase (24 hours, server-driven) ----
    [Tooltip("\"\" while not in a contest or actively in one; \"results\" for the 24-hour window after a contest ends, during which the final state stays frozen and winners can claim their reward.")]
    public string MyContestPhase { get; private set; } = "";
    public bool MyContestResultsPhase => MyContestPhase == "results";
    [Tooltip("\"won\" or \"lost\" once the current contest has ended — empty otherwise.")]
    public string MyContestResult { get; private set; } = "";
    public bool MyContestWon => MyContestResult == "won";
    public bool MyContestLost => MyContestResult == "lost";
    [Tooltip("Only meaningful for the winning guild — the CURRENT contest's total reward divided by however many members the winning guild had at the exact moment it won, rounded to the nearest whole carrot.")]
    public long MyContestRewardPerMember { get; private set; }
    [Tooltip("Unix ms timestamp of when the Results phase ends and this guild returns to fully passive — 0 if not currently in Results.")]
    public long MyContestResultsUntilUnix { get; private set; }
    // Server time the current contest started (unix ms) — part of what
    // identifies "this exact contest" for saved, not-yet-sent progress.
    public long MyContestStartUnix { get; private set; }

    public long MyContestProgress
    {
        get
        {
            if (!MyInContest || string.IsNullOrEmpty(MyContestObjectiveType)) return 0;
            return Math.Max(0, ComputeBaselineForObjective(MyContestObjectiveType) - MyContestProgressBaseline);
        }
    }

    public event Action OnSearchingForContestChanged;

    public void UpdateMyGuildStats(int rank, int contestsWon, int memberCount)
    {
        MyGuildRank = rank;
        MyGuildContestsWon = Math.Max(MyGuildContestsWon, contestsWon);
        MyGuildMemberCount = memberCount;
        SaveLocalGuildState();
        OnMyGuildChanged?.Invoke();
    }

    public event Action OnMyGuildChanged;

    // ---- Personal LIFETIME contest win tracking (Crowns achievements) ----
    //
    // How it works: the guild doc's contestsWon only ever goes UP. We keep
    // a "last seen contestsWon" baseline for the guild this player is in,
    // and every snapshot adds (new - baseline) to MyLifetimeContestWins.
    //
    // The baseline is PERSISTED in PlayerPrefs (keyed by guild id), so it
    // survives backgrounding, quitting and crashes. A contest won while the
    // app was closed is counted the moment the next snapshot arrives after
    // launch — the old version reset the baseline on every launch/resume,
    // which silently threw those wins away.
    //
    // The baseline only starts "unknown" (-1, first snapshot just sets it)
    // when joining/creating a guild — so wins a guild earned BEFORE this
    // player was a member never count. Leaving a guild clears it.
    private const string WinBaselineGuildIdKey = "RabbitUniverse_WinBaselineGuildId";
    private const string WinBaselineValueKey = "RabbitUniverse_WinBaselineValue";

    private int _winTrackingBaseline = -1;

    // Restores the persisted baseline IF it belongs to this exact guild
    // (same guild after a relaunch/resume), otherwise "unknown".
    private void LoadWinBaselineFor(string guildId)
    {
        string savedGuildId = PlayerPrefs.GetString(WinBaselineGuildIdKey, "");
        _winTrackingBaseline = (!string.IsNullOrEmpty(guildId) && savedGuildId == guildId)
            ? PlayerPrefs.GetInt(WinBaselineValueKey, -1)
            : -1;
    }

    private void ClearWinBaseline()
    {
        _winTrackingBaseline = -1;
        PlayerPrefs.DeleteKey(WinBaselineGuildIdKey);
        PlayerPrefs.DeleteKey(WinBaselineValueKey);
        PlayerPrefs.Save();
    }

    // Called on every guild snapshot. Counts any new wins, then commits the
    // lifetime total AND the new baseline in a single PlayerPrefs.Save() —
    // so a crash can never leave one updated without the other (which
    // would either lose a win or count it twice on the next launch).
    private void TrackContestWins(string guildId, int guildContestsWon)
    {
        int newWins = 0;
        if (_winTrackingBaseline >= 0 && guildContestsWon > _winTrackingBaseline)
            newWins = guildContestsWon - _winTrackingBaseline;

        // Never move the baseline DOWN. contestsWon never decreases on the
        // server, so a lower value can only be a stale cached snapshot —
        // lowering the baseline to it would make the real value (arriving a
        // moment later) look like a brand-new win and count it twice.
        _winTrackingBaseline = Math.Max(_winTrackingBaseline, guildContestsWon);

        if (newWins > 0)
            MyLifetimeContestWins += newWins;

        PlayerPrefs.SetInt(MyLifetimeContestWinsKey, MyLifetimeContestWins);
        PlayerPrefs.SetString(WinBaselineGuildIdKey, guildId);
        PlayerPrefs.SetInt(WinBaselineValueKey, _winTrackingBaseline);
        PlayerPrefs.Save();

        if (newWins > 0)
        {
            AchievementsManager.Instance?.ReportGuildContestsWon(MyLifetimeContestWins);
        }
    }

    // ---- Firebase Functions helper ----
    // Every Firestore-backed guild call goes through this. Returns the
    // function's response as a plain Dictionary<string, object> — the
    // Unity Functions SDK deserializes an object-shaped response this way.
    private async Task<Dictionary<string, object>> CallFirebaseFunction(string name, Dictionary<string, object> data)
    {
        var function = FirebaseFunctions.DefaultInstance.GetHttpsCallable(name);
        var result = await function.CallAsync(data);
        return result.Data as Dictionary<string, object>;
    }

    // ---- Real-time guild listener ----
    // Replaces the old poll-based RefreshMySearchStateAsync. As soon as ANY
    // device writes to guilds/{MyGuildId} (search state, a match, a contest
    // resolution, another member joining/leaving), every other device with
    // this listener attached gets pushed the update immediately — no more
    // waiting on a poll interval, and no more "other player's screen never
    // updated" bug, since there's nothing to poll anymore.
    private ListenerRegistration guildListenerRegistration;

    private void AttachGuildListener(string guildId)
    {
        DetachGuildListener();
        if (string.IsNullOrEmpty(guildId)) return;

        // Same guild as before (relaunch/resume) → pick up the persisted
        // baseline, so wins that happened while away get counted. New guild
        // → "unknown", first snapshot just sets it. See TrackContestWins.
        LoadWinBaselineFor(guildId);

        DocumentReference docRef = FirebaseFirestore.DefaultInstance.Collection("guilds").Document(guildId);
        guildListenerRegistration = docRef.Listen(snapshot => OnGuildSnapshot(guildId, snapshot));
    }

    private void DetachGuildListener()
    {
        guildListenerRegistration?.Stop();
        guildListenerRegistration = null;
    }

    // Runs on the main thread (confirmed via Firestore Unity SDK docs) —
    // safe to touch game state directly here.
    private void OnGuildSnapshot(string guildId, DocumentSnapshot snapshot)
    {
        if (guildId != MyGuildId) return; // stale callback from a guild we've since left
        _awaitingInitialSnapshot = false;

        if (!snapshot.Exists)
        {
            // Guild was deleted server-side (e.g. auto-disbanded after the
            // last member left from another device). Clear local state to
            // match, but don't re-trigger LeaveGuild's own Firebase call.
            ClearLocalGuildStateOnly();
            OnMyGuildChanged?.Invoke();
            return;
        }

        var d = snapshot.ToDictionary();
        bool wasInContest = MyInContest;

        MyGuildName = d.GetValueOrDefault("name", MyGuildName) as string ?? MyGuildName;
        MyGuildLogoShape = d.GetValueOrDefault("logoShape", "") as string ?? "";
        MyGuildLogoColor = d.GetValueOrDefault("logoColor", "") as string ?? "";
        MyGuildLogoIconTintColor = d.GetValueOrDefault("logoIconTintColor", "") as string ?? "";
        MyGuildMemberCount = Convert.ToInt32(d.GetValueOrDefault("memberCount", MyGuildMemberCount));

        int newContestsWon = Convert.ToInt32(d.GetValueOrDefault("contestsWon", MyGuildContestsWon));
        TrackContestWins(guildId, newContestsWon); // personal lifetime wins (Crowns achievements) — persisted, see TrackContestWins
        MyGuildContestsWon = newContestsWon;
        MySearchingForContest = (bool)(d.GetValueOrDefault("searching", false) ?? false);
        MyInContest = (bool)(d.GetValueOrDefault("inContest", false) ?? false);
        MyContestOpponentGuildId = d.GetValueOrDefault("contestOpponentId", "") as string ?? "";
        MyContestObjectiveType = d.GetValueOrDefault("contestObjectiveType", "") as string ?? "";
        MyContestRewardAmount = Convert.ToInt64(d.GetValueOrDefault("contestRewardAmount", 0L));
        MyContestObjectiveTarget = Convert.ToInt64(d.GetValueOrDefault("contestObjectiveTarget", 0L));

        // contestPhase/contestResult/contestRewardPerMember/resultsUntil only
        // exist on the doc while a Results screen is (or was) active —
        // GetValueOrDefault naturally gives "" / 0 once resultsExpirySweep
        // deletes them server-side, which is exactly what returns this
        // guild to fully passive from the client's perspective too.
        MyContestPhase = d.GetValueOrDefault("contestPhase", "") as string ?? "";
        MyContestResult = d.GetValueOrDefault("contestResult", "") as string ?? "";
        MyContestRewardPerMember = Convert.ToInt64(d.GetValueOrDefault("contestRewardPerMember", 0L));
        // Stored server-side as a plain epoch-ms number (not a Firestore
        // Timestamp), so Convert.ToInt64 handles it directly.
        MyContestResultsUntilUnix = Convert.ToInt64(d.GetValueOrDefault("resultsUntil", 0L));
        if (d.TryGetValue("contestStartTime", out object cst) && cst is Timestamp cstTs)
            MyContestStartUnix = cstTs.ToDateTimeOffset().ToUnixTimeMilliseconds();

        bool justEnteredContest = MyInContest && !wasInContest;
        if (justEnteredContest)
        {
            MyContestProgressBaseline = ComputeBaselineForObjective(MyContestObjectiveType);
            // Own progress counter on the server also resets to 0 at match
            // time (matchmakingSweep), so start reporting fresh too.
            StartBreedRabbitsReportingIfNeeded(freshContest: true);
        }
        else if (!MyInContest && wasInContest)
        {
            StopBreedRabbitsReporting();
        }

        // Opponent guild's display info (name/logo) isn't on our own guild
        // doc — fetch it once when we newly learn who it is.
        if (!string.IsNullOrEmpty(MyContestOpponentGuildId) && MyContestOpponentGuildId != _lastFetchedOpponentId)
        {
            _lastFetchedOpponentId = MyContestOpponentGuildId;
            _ = FetchOpponentGuildInfoAsync(MyContestOpponentGuildId);
        }
        else if (string.IsNullOrEmpty(MyContestOpponentGuildId))
        {
            _lastFetchedOpponentId = "";
            MyContestOpponentGuildName = "";
            MyContestOpponentLogoShape = "";
            MyContestOpponentLogoColor = "";
            MyContestOpponentLogoIconTintColor = "";
        }

        SaveLocalGuildState();
        OnSearchingForContestChanged?.Invoke();
        OnMyGuildChanged?.Invoke();

        // Progress saved on the phone (app closed before it was sent) goes
        // out as soon as we've confirmed which contest is running.
        if (HasUnsentContestProgress) _ = FlushContestProgressAsync();
    }

    private string _lastFetchedOpponentId = "";

    private async Task FetchOpponentGuildInfoAsync(string opponentGuildId)
    {
        try
        {
            DocumentSnapshot snap = await FirebaseFirestore.DefaultInstance.Collection("guilds").Document(opponentGuildId).GetSnapshotAsync();
            if (!snap.Exists || opponentGuildId != MyContestOpponentGuildId) return; // stale by the time it comes back

            var d = snap.ToDictionary();
            MyContestOpponentGuildName = d.GetValueOrDefault("name", "") as string ?? "";
            MyContestOpponentLogoShape = d.GetValueOrDefault("logoShape", "") as string ?? "";
            MyContestOpponentLogoColor = d.GetValueOrDefault("logoColor", "") as string ?? "";
            MyContestOpponentLogoIconTintColor = d.GetValueOrDefault("logoIconTintColor", "") as string ?? "";
            SaveLocalGuildState();
            OnMyGuildChanged?.Invoke();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: FetchOpponentGuildInfoAsync failed — {e.Message}");
        }
    }

    // Clears local state without calling the server — used when the guild
    // listener tells us the guild is already gone from another device.
    private void ClearLocalGuildStateOnly()
    {
        _awaitingInitialSnapshot = false;
        DetachGuildListener();
        ClearWinBaseline(); // no longer in this guild — its future wins aren't ours (lifetime total itself is untouched)
        MyGuildId = "";
        MyGuildName = "";
        MyGuildLogoShape = "";
        MyGuildLogoColor = "";
        MyGuildLogoIconTintColor = "";
        IsGuildLeader = false;
        MyGuildLeaderId = "";
        MyGuildRank = 0;
        MyGuildContestsWon = 0;
        MySearchingForContest = false;
        MyInContest = false;
        MyContestOpponentGuildId = "";
        MyContestOpponentGuildName = "";
        MyContestOpponentLogoShape = "";
        MyContestOpponentLogoColor = "";
        MyContestOpponentLogoIconTintColor = "";
        MyContestOpponentLeaderId = "";
        MyContestObjectiveType = "";
        MyContestRewardAmount = 0;
        MyContestObjectiveTarget = 0;
        MyContestProgressBaseline = 0;
        MyContestPhase = "";
        MyContestResult = "";
        MyContestRewardPerMember = 0;
        MyContestResultsUntilUnix = 0;
        MyContestStartUnix = 0;
        SaveLocalGuildState();
    }

    void Awake()
    {
        if (Instance == null) Instance = this;
        else { Destroy(gameObject); return; }

        LoadLocalGuildState();
        LoadUnsentContestProgress();
        OnMyGuildChanged += PrefetchMyGuildMembers;
    }

    IEnumerator Start()
    {
        // Waits for Firebase too, not just UGS — every guild call below
        // (listener, claimPendingReward, etc.) goes through Firestore/Cloud
        // Functions and fails with "permission denied" without it. Both
        // can now arrive late (player launched offline, reconnected later),
        // and this just keeps waiting until they do.
        while (LeaderboardManager.Instance == null || !LeaderboardManager.Instance.IsReady || !LeaderboardManager.Instance.IsFirebaseReady)
            yield return null;

        IsReady = true;

        // Re-sync once on launch — covers a returning player whose saved
        // lifetime total is already ahead of whatever AchievementsManager
        // currently has (e.g. this achievement just got wired up). Safe to
        // call every launch regardless: ReportGuildContestsWon only ever
        // RAISES the achievement's progress, never lowers it.
        AchievementsManager.Instance?.ReportGuildContestsWon(MyLifetimeContestWins);

        if (HasGuild)
        {
            _awaitingInitialSnapshot = true;
            _initialSnapshotWaitStart = Time.realtimeSinceStartup;
            AttachGuildListener(MyGuildId);
            if (MyInContest) StartBreedRabbitsReportingIfNeeded(freshContest: false); // resuming mid-contest (app reopened) — picks up offline breeding too
            _ = ClaimPendingRewardIfAnyAsync(); // pick up anything missed while offline during a Results window
        }
        else
        {
            // Phone thinks we're guildless — double-check with the server.
            _ = RecoverGuildMembershipAsync();
        }
    }

    // ---- Self-repair: restore a guild the phone forgot about ----
    // The server is the source of truth for membership. If local data says
    // "no guild" but the server still lists this player as a member (app
    // reinstalled / data cleared, or an older build that wiped its guild
    // locally after a leave the server refused), this restores it — so the
    // player isn't stuck unable to join anything ("Already in a guild").
    // GuildStatus shows its loading text while this runs, and the guild
    // buttons stay locked so nothing can be tapped mid-check.
    private async Task RecoverGuildMembershipAsync()
    {
        string myPlayerId = AuthenticationService.Instance.PlayerId; // same ID as the Firebase uid (see FirebaseBridge)
        if (string.IsNullOrEmpty(myPlayerId)) return;

        _awaitingInitialSnapshot = true;
        _initialSnapshotWaitStart = Time.realtimeSinceStartup;
        int busyToken = BeginGuildAction();
        bool restored = false;

        try
        {
            QuerySnapshot query = await FirebaseFirestore.DefaultInstance.Collection("guilds")
                .WhereArrayContains("memberIds", myPlayerId)
                .Limit(1)
                .GetSnapshotAsync();

            // Something else (a join/create) set a guild while we waited — leave it alone.
            if (HasGuild) return;

            DocumentSnapshot doc = query.Documents.FirstOrDefault();
            if (doc == null || !doc.Exists) return; // genuinely not in a guild — nothing to fix

            var d = doc.ToDictionary();
            MyGuildId = doc.Id;
            MyGuildName = d.GetValueOrDefault("name", "") as string ?? "";
            MyGuildLogoShape = d.GetValueOrDefault("logoShape", "") as string ?? "";
            MyGuildLogoColor = d.GetValueOrDefault("logoColor", "") as string ?? "";
            MyGuildLogoIconTintColor = d.GetValueOrDefault("logoIconTintColor", "") as string ?? "";
            MyGuildMemberCount = Convert.ToInt32(d.GetValueOrDefault("memberCount", 1L));
            MyGuildContestsWon = Convert.ToInt32(d.GetValueOrDefault("contestsWon", 0L));
            IsGuildLeader = false;
            MyGuildLeaderId = "";
            MyGuildRank = 0;
            SaveLocalGuildState();

            // The listener's first snapshot fills in everything else (search
            // / contest / results state) and ends the loading state. Wins the
            // guild earned before this point are NOT counted as personal
            // wins (the win baseline starts fresh, same as a normal join).
            AttachGuildListener(MyGuildId);
            restored = true;

            Debug.Log($"GuildManager: restored guild membership from server ({MyGuildName}).");

            LeaderboardManager.Instance?.SubmitScoreNow();
            _ = ClaimPendingRewardIfAnyAsync();
            OnMyGuildChanged?.Invoke();
        }
        catch (Exception e)
        {
            // Offline / permissions etc. — just carry on as guildless, try again next launch.
            Debug.LogWarning($"GuildManager: RecoverGuildMembershipAsync failed — {e.Message}");
        }
        finally
        {
            if (!restored) _awaitingInitialSnapshot = false;
            EndGuildAction(busyToken);
            if (!restored) OnMyGuildChanged?.Invoke(); // let GuildStatus drop its loading text right away
        }
    }

    void LoadLocalGuildState()
    {
        MyGuildId = PlayerPrefs.GetString(GuildIdKey, "");
        MyGuildName = PlayerPrefs.GetString(GuildNameKey, "");
        MyGuildLogoShape = PlayerPrefs.GetString(GuildLogoShapeKey, "");
        MyGuildLogoColor = PlayerPrefs.GetString(GuildLogoColorKey, "");
        MyGuildLogoIconTintColor = PlayerPrefs.GetString(GuildLogoIconTintColorKey, "");
        IsGuildLeader = PlayerPrefs.GetInt(GuildIsLeaderKey, 0) == 1;
        MyGuildRank = PlayerPrefs.GetInt(GuildRankKey, 0);
        MyGuildContestsWon = PlayerPrefs.GetInt(GuildContestsWonKey, 0);
        // Loaded here (not inside ClearLocalGuildStateOnly/SaveLocalGuildState's
        // guild-switch reset cycle) because it must survive leaving or
        // switching guilds — see the key's declaration above for why.
        MyLifetimeContestWins = PlayerPrefs.GetInt(MyLifetimeContestWinsKey, 0);
        MyGuildMemberCount = PlayerPrefs.GetInt(GuildMemberCountKey, 1);
        MyGuildLeaderId = PlayerPrefs.GetString(GuildLeaderIdKey, "");
        MySearchingForContest = PlayerPrefs.GetInt(GuildSearchingForContestKey, 0) == 1;
        MyInContest = PlayerPrefs.GetInt(GuildInContestKey, 0) == 1;
        MyContestOpponentGuildId = PlayerPrefs.GetString(GuildContestOpponentIdKey, "");
        MyContestOpponentGuildName = PlayerPrefs.GetString(GuildContestOpponentNameKey, "");
        MyContestOpponentLogoShape = PlayerPrefs.GetString(GuildContestOpponentLogoShapeKey, "");
        MyContestOpponentLogoColor = PlayerPrefs.GetString(GuildContestOpponentLogoColorKey, "");
        MyContestOpponentLogoIconTintColor = PlayerPrefs.GetString(GuildContestOpponentLogoIconTintColorKey, "");
        MyContestOpponentLeaderId = PlayerPrefs.GetString(GuildContestOpponentLeaderIdKey, "");
        MyContestObjectiveType = PlayerPrefs.GetString(GuildContestObjectiveTypeKey, "");
        MyContestProgressBaseline = long.Parse(PlayerPrefs.GetString(GuildContestProgressBaselineKey, "0"));
        MyContestRewardAmount = long.Parse(PlayerPrefs.GetString(GuildContestRewardAmountKey, "0"));
        MyContestObjectiveTarget = long.Parse(PlayerPrefs.GetString(GuildContestObjectiveTargetKey, "0"));
        MyContestPhase = PlayerPrefs.GetString(GuildContestPhaseKey, "");
        MyContestResult = PlayerPrefs.GetString(GuildContestResultKey, "");
        MyContestRewardPerMember = long.Parse(PlayerPrefs.GetString(GuildContestRewardPerMemberKey, "0"));
        MyContestResultsUntilUnix = long.Parse(PlayerPrefs.GetString(GuildContestResultsUntilUnixKey, "0"));
        MyContestStartUnix = long.Parse(PlayerPrefs.GetString(GuildContestStartUnixKey, "0"));
    }

    void SaveLocalGuildState()
    {
        PlayerPrefs.SetString(GuildIdKey, MyGuildId ?? "");
        PlayerPrefs.SetString(GuildNameKey, MyGuildName ?? "");
        PlayerPrefs.SetString(GuildLogoShapeKey, MyGuildLogoShape ?? "");
        PlayerPrefs.SetString(GuildLogoColorKey, MyGuildLogoColor ?? "");
        PlayerPrefs.SetString(GuildLogoIconTintColorKey, MyGuildLogoIconTintColor ?? "");
        PlayerPrefs.SetInt(GuildIsLeaderKey, IsGuildLeader ? 1 : 0);
        PlayerPrefs.SetInt(GuildRankKey, MyGuildRank);
        PlayerPrefs.SetInt(GuildContestsWonKey, MyGuildContestsWon);
        PlayerPrefs.SetInt(GuildMemberCountKey, MyGuildMemberCount);
        PlayerPrefs.SetString(GuildLeaderIdKey, MyGuildLeaderId ?? "");
        PlayerPrefs.SetInt(GuildSearchingForContestKey, MySearchingForContest ? 1 : 0);
        PlayerPrefs.SetInt(GuildInContestKey, MyInContest ? 1 : 0);
        PlayerPrefs.SetString(GuildContestOpponentIdKey, MyContestOpponentGuildId ?? "");
        PlayerPrefs.SetString(GuildContestOpponentNameKey, MyContestOpponentGuildName ?? "");
        PlayerPrefs.SetString(GuildContestOpponentLogoShapeKey, MyContestOpponentLogoShape ?? "");
        PlayerPrefs.SetString(GuildContestOpponentLogoColorKey, MyContestOpponentLogoColor ?? "");
        PlayerPrefs.SetString(GuildContestOpponentLogoIconTintColorKey, MyContestOpponentLogoIconTintColor ?? "");
        PlayerPrefs.SetString(GuildContestOpponentLeaderIdKey, MyContestOpponentLeaderId ?? "");
        PlayerPrefs.SetString(GuildContestObjectiveTypeKey, MyContestObjectiveType ?? "");
        PlayerPrefs.SetString(GuildContestProgressBaselineKey, MyContestProgressBaseline.ToString());
        PlayerPrefs.SetString(GuildContestRewardAmountKey, MyContestRewardAmount.ToString());
        PlayerPrefs.SetString(GuildContestObjectiveTargetKey, MyContestObjectiveTarget.ToString());
        PlayerPrefs.SetString(GuildContestPhaseKey, MyContestPhase ?? "");
        PlayerPrefs.SetString(GuildContestResultKey, MyContestResult ?? "");
        PlayerPrefs.SetString(GuildContestRewardPerMemberKey, MyContestRewardPerMember.ToString());
        PlayerPrefs.SetString(GuildContestResultsUntilUnixKey, MyContestResultsUntilUnix.ToString());
        PlayerPrefs.SetString(GuildContestStartUnixKey, MyContestStartUnix.ToString());
        PlayerPrefs.Save();
    }

    public bool MeetsBigBangRequirement()
    {
        int count = PrestigeManager.Instance != null ? PrestigeManager.Instance.prestigeCount : 0;
        return count >= minBigBangsToUnlock;
    }

    [Serializable]
    public class GuildInfo
    {
        public string guildId;
        public string guildName;
        public string logoShape;
        public string logoColor;
        public string leaderId;
        public string leaderName;
        public int memberCount;
        public int contestsWon;
        public long lifetimeRabbits;
        public bool searchingForContest;
        public long searchQueueStartTimeUnix;
        public int searchMemberCountSnapshot;
        public bool inContest;
        public string contestOpponentGuildId;
        public string contestOpponentGuildName;
        public string contestOpponentLogoShape;
        public string contestOpponentLogoColor;
        public string contestOpponentLogoIconTintColor;
        public string contestOpponentLeaderId;
        public string contestObjectiveType;
        public long contestRewardAmount;
        [Tooltip("Hex color (e.g. \"#4271FF\"), or empty/white for no tint. Applied ONLY to the icon, separate from logoColor (which selects a background sprite).")]
        public string logoIconTintColor;
        [Tooltip("Directly maintained member ID list — the scalable alternative to discovering membership by scanning the whole player leaderboard. Updated on join/leave/create.")]
        public List<string> memberPlayerIds = new List<string>();
    }

    public enum GuildLogoShape
    {
        Circle,
        Square,
        Triangle,
        Star,
        Diamond,
        Shape6
    }

    public enum GuildLogoBackground
    {
        Background1,
        Background2,
        Background3,
        Background4,
        Background5,
        Background6
    }

    // Guards against a rapid double/triple tap on "Create Guild" firing
    // multiple overlapping calls. HasGuild below is NOT enough on its own —
    // it only becomes true once MyGuildId is assigned near the bottom of
    // this method, i.e. AFTER the Cloud Function round-trip (the exact
    // ~1 second window the player can tap again in) — so a second call
    // made while the first is still in flight would see HasGuild == false
    // too and sail right past that check, creating its own separate guild
    // doc server-side (with the player as its only member, forever —
    // nothing ever calls leaveGuild on it since the client only tracks one
    // MyGuildId). This flag is set as literally the FIRST thing in the
    // method, before any other check, so no in-flight call can ever slip
    // through regardless of UI button timing.
    private bool _createGuildInFlight = false;

    // ---- Create ----  [MIGRATED to Firebase]
    public async Task<GuildInfo> CreateGuild(string guildName, string logoShape, string logoColor, string logoIconTintColor = "")
    {
        if (_createGuildInFlight)
        {
            Debug.LogWarning("GuildManager: CreateGuild already in flight — ignoring duplicate call.");
            return null;
        }
        if (IsGuildActionBusy)
        {
            Debug.LogWarning("GuildManager: another guild action is still in flight — ignoring CreateGuild.");
            return null;
        }
        _createGuildInFlight = true;
        int busyToken = BeginGuildAction();

        try
        {
            if (!MeetsBigBangRequirement())
            {
                Debug.LogWarning($"GuildManager: needs {minBigBangsToUnlock} BigBangs to create a guild.");
                return null;
            }
            if (HasGuild)
            {
                Debug.LogWarning("GuildManager: already in a guild — leave it first.");
                return null;
            }
            if (string.IsNullOrWhiteSpace(guildName))
            {
                Debug.LogWarning("GuildManager: guild name can't be empty.");
                return null;
            }

            string myPlayerId = AuthenticationService.Instance.PlayerId;
            string myPlayerName = AuthenticationService.Instance.PlayerName;

            Dictionary<string, object> response;
            try
            {
                var args = new Dictionary<string, object>
                {
                    { "guildName", guildName },
                    { "logoShape", logoShape },
                    { "logoColor", logoColor },
                    { "logoIconTintColor", logoIconTintColor },
                    { "playerName", myPlayerName },
                    // Seeds the guild's totalLifetimeRabbits server-side, so
                    // it ranks correctly in the browse list immediately.
                    { "lifetimeRabbits", (double)MyLifetimeRabbitsForServer() }
                };
                response = await CallFirebaseFunction("createGuild", args);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GuildManager: CreateGuild (Firebase) failed — {e.Message}");
                return null;
            }

            if (response == null || !(bool)response["success"])
            {
                Debug.LogWarning("GuildManager: CreateGuild — server rejected the request.");
                return null;
            }

            string guildId = (string)response["guildId"];

            MyGuildId = guildId;
            MyGuildName = guildName;
            MyGuildLogoShape = logoShape;
            MyGuildLogoColor = logoColor;
            MyGuildLogoIconTintColor = logoIconTintColor;
            IsGuildLeader = true; // vestigial concept post-migration (Firestore has no single-owner limitation), kept for UI compatibility — creator just happens to be first member
            MyGuildLeaderId = myPlayerId;
            MyGuildRank = 0;
            MyGuildContestsWon = 0;
            MyGuildMemberCount = 1;
            MySearchingForContest = false;
            SaveLocalGuildState();
            AttachGuildListener(guildId);

            LeaderboardManager.Instance?.SubmitScoreNow();

            OnMyGuildChanged?.Invoke();

            return new GuildInfo
            {
                guildId = guildId,
                guildName = guildName,
                logoShape = logoShape,
                logoColor = logoColor,
                leaderId = myPlayerId,
                leaderName = myPlayerName,
                memberCount = 1,
                lifetimeRabbits = MyLifetimeRabbitsForServer(),
                logoIconTintColor = logoIconTintColor,
                memberPlayerIds = new List<string> { myPlayerId }
            };
        }
        finally
        {
            _createGuildInFlight = false;
            EndGuildAction(busyToken);
        }
    }

    // ---- Browse ----  [MIGRATED to Firebase]
    // Cursor for listGuilds' paging. The values are passed back to the
    // server exactly as it sent them — the client never builds one itself.
    public class GuildsPageCursor
    {
        public object contestsWon;
        public object totalLifetimeRabbits;
        public string guildId;
    }

    // Fetches ONE page of the guild browse list, already sorted server-side
    // (contests won desc, then total lifetime rabbits desc). Pass the
    // previous call's nextCursor to get the page after it, or null for the
    // first page. nextCursor comes back null when there's nothing more.
    // ok is false on a network/server error (so the caller can keep what it
    // already shows instead of wiping the list).
    public async Task<(List<GuildInfo> guilds, GuildsPageCursor nextCursor, bool ok)> FetchGuildsPageAsync(GuildsPageCursor after, int pageSize = 100)
    {
        List<GuildInfo> result = new List<GuildInfo>();
        if (!IsReady) return (result, null, false);

        try
        {
            var args = new Dictionary<string, object> { { "limit", Mathf.Clamp(pageSize, 1, 100) } };
            if (after != null && after.contestsWon != null && after.totalLifetimeRabbits != null && !string.IsNullOrEmpty(after.guildId))
            {
                args["startAfterContestsWon"] = after.contestsWon;
                args["startAfterTotalLifetimeRabbits"] = after.totalLifetimeRabbits;
                args["startAfterGuildId"] = after.guildId;
            }

            Dictionary<string, object> response = await CallFirebaseFunction("listGuilds", args);
            if (response == null || !response.ContainsKey("guilds"))
            {
                Debug.LogWarning("GuildManager: FetchGuildsPageAsync — response missing 'guilds'.");
                return (result, null, false);
            }

            // IEnumerable (not `as List<object>`) — the Firebase SDK doesn't
            // always hand back exactly List<object>, and `as` fails silently.
            if (!(response["guilds"] is System.Collections.IEnumerable guildsRaw) || response["guilds"] is string)
            {
                Debug.LogWarning($"GuildManager: FetchGuildsPageAsync — 'guilds' was type {response["guilds"]?.GetType().FullName ?? "null"}, not a list.");
                return (result, null, false);
            }

            foreach (var g in guildsRaw)
            {
                var d = g as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("guildId")) continue;

                result.Add(new GuildInfo
                {
                    guildId = (string)d["guildId"],
                    guildName = d.GetValueOrDefault("name", "") as string ?? "",
                    logoShape = d.GetValueOrDefault("logoShape", "") as string ?? "",
                    logoColor = d.GetValueOrDefault("logoColor", "") as string ?? "",
                    logoIconTintColor = d.GetValueOrDefault("logoIconTintColor", "") as string ?? "",
                    memberCount = Convert.ToInt32(d.GetValueOrDefault("memberCount", 0)),
                    contestsWon = Convert.ToInt32(d.GetValueOrDefault("contestsWon", 0)),
                    lifetimeRabbits = Convert.ToInt64(d.GetValueOrDefault("totalLifetimeRabbits", 0L)),
                    searchingForContest = d.TryGetValue("searching", out object se) && se is bool sb && sb,
                    inContest = d.TryGetValue("inContest", out object ic) && ic is bool icb && icb,
                    memberPlayerIds = ParseIdList(d.GetValueOrDefault("memberIds")),
                });
            }

            GuildsPageCursor next = null;
            if (response.TryGetValue("nextCursor", out object nextObj) && nextObj is Dictionary<string, object> nc)
            {
                next = new GuildsPageCursor
                {
                    contestsWon = nc.GetValueOrDefault("startAfterContestsWon"),
                    totalLifetimeRabbits = nc.GetValueOrDefault("startAfterTotalLifetimeRabbits"),
                    guildId = nc.GetValueOrDefault("startAfterGuildId") as string
                };
            }

            return (result, next, true);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: FetchGuildsPageAsync (Firebase) failed — {e.Message}");
            return (result, null, false);
        }
    }

    // Reads ONE guild's current browse-list info straight from its
    // Firestore doc (allowed by the rules for any signed-in player). Used
    // to refresh a single row right after a join/leave/win without
    // re-pulling whole pages. Returns (null, true) if the guild no longer
    // exists, (null, false) on a network error.
    public async Task<(GuildInfo guild, bool ok)> FetchSingleGuildAsync(string guildId)
    {
        if (!IsReady || string.IsNullOrEmpty(guildId)) return (null, false);
        try
        {
            DocumentSnapshot snap = await FirebaseFirestore.DefaultInstance
                .Collection("guilds").Document(guildId).GetSnapshotAsync();
            if (!snap.Exists) return (null, true);

            var d = snap.ToDictionary();
            return (new GuildInfo
            {
                guildId = guildId,
                guildName = d.GetValueOrDefault("name", "") as string ?? "",
                logoShape = d.GetValueOrDefault("logoShape", "") as string ?? "",
                logoColor = d.GetValueOrDefault("logoColor", "") as string ?? "",
                logoIconTintColor = d.GetValueOrDefault("logoIconTintColor", "") as string ?? "",
                memberCount = Convert.ToInt32(d.GetValueOrDefault("memberCount", 0L)),
                contestsWon = Convert.ToInt32(d.GetValueOrDefault("contestsWon", 0L)),
                lifetimeRabbits = Convert.ToInt64(d.GetValueOrDefault("totalLifetimeRabbits", 0L)),
                searchingForContest = d.TryGetValue("searching", out object se) && se is bool sb && sb,
                inContest = d.TryGetValue("inContest", out object ic) && ic is bool icb && icb,
                memberPlayerIds = ParseIdList(d.GetValueOrDefault("memberIds")),
            }, true);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: FetchSingleGuildAsync failed — {e.Message}");
            return (null, false);
        }
    }

    // The local player's lifetime rabbits, as sent to createGuild/joinGuild.
    long MyLifetimeRabbitsForServer()
    {
        return GameManager.Instance != null ? Math.Max(0L, GameManager.Instance.lifetimeRabbits) : 0L;
    }

    // ---- MIGRATED to Firebase ----
    // Any guild member can start/cancel a search — there's no leader-only
    // gate here or server-side; "leader" is just cosmetic post-migration.
    public async Task<bool> SetSearchingForContestAsync(bool searching)
    {
        if (!IsReady || !HasGuild) return false;
        if (IsGuildActionBusy)
        {
            Debug.LogWarning("GuildManager: another guild action is still in flight — ignoring search change.");
            return false;
        }

        int busyToken = BeginGuildAction();
        string guildId = MyGuildId;
        try
        {
            var args = new Dictionary<string, object> { { "guildId", guildId } };
            await CallFirebaseFunction(searching ? "startSearch" : "cancelSearch", args);

            // Applied locally right away so the UI is already correct when
            // the guild buttons unlock (otherwise the Search button could
            // flash back for a split second before the listener catches up).
            // The real-time listener still confirms/overrides this an
            // instant later, on every device.
            if (guildId == MyGuildId && !MyInContest)
            {
                MySearchingForContest = searching;
                SaveLocalGuildState();
                OnSearchingForContestChanged?.Invoke();
            }
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: SetSearchingForContestAsync (Firebase) failed — {e.Message}");
            return false;
        }
        finally
        {
            EndGuildAction(busyToken);
        }
    }

    // ---- BreedRabbits periodic reporting ----
    // BreedRabbits is a continuous passive stat (rabbits breeding on their
    // own over time), not a discrete event like a hatch or a truck send —
    // there's no single call site to hook. Instead, while it's the active
    // contest objective, periodically report the delta since the last
    // report. Every other objective type is discrete and reported directly
    // from its own game event (see BarnSpawner, PrestigeManager,
    // QuestManager, TruckController, LeaderBoardUI).
    //
    // Counts EVERY rabbit bred on EVERY planet — live huts, background-
    // simulated inactive planets, and offline earnings (all of them feed
    // GameManager.lifetimeRabbitsBred).
    //
    // Persistence: "_confirmedBreedTotal" = the lifetimeRabbitsBred value
    // the SERVER has actually received so far for this contest. It's saved
    // in PlayerPrefs after every successful flush, so after a quit/crash
    // the next launch reports (current - confirmed) — which includes any
    // offline breeding — instead of resetting the starting point to "now"
    // and silently dropping it (the old behavior on every cold start).
    private Coroutine breedRabbitsReportCoroutine;
    private long _lastReportedBreedTotal;   // already handed to the send buffer (may not be confirmed yet)
    private long _confirmedBreedTotal;      // confirmed received by the server

    private const string BreedConfirmedTotalKey = "RabbitUniverse_BreedConfirmedTotal";
    private const string BreedContestIdentityKey = "RabbitUniverse_BreedContestIdentity";

    // Guild + opponent identifies "this specific contest" well enough —
    // a new contest (even against the same guild later) always goes
    // through justEnteredContest first, which starts fresh anyway.
    private string CurrentBreedContestIdentity => (MyGuildId ?? "") + "|" + (MyContestOpponentGuildId ?? "");

    // freshContest = true the moment a contest starts (counting starts
    // from "now"); false when resuming one after a relaunch (counting
    // picks up from the last confirmed value, so offline breeding counts).
    private void StartBreedRabbitsReportingIfNeeded(bool freshContest)
    {
        if (MyContestObjectiveType != "BreedRabbits") return;
        StopBreedRabbitsReporting();

        long current = ComputeBaselineForObjective("BreedRabbits");
        bool sameContest = PlayerPrefs.GetString(BreedContestIdentityKey, "") == CurrentBreedContestIdentity;

        if (!freshContest && sameContest && long.TryParse(PlayerPrefs.GetString(BreedConfirmedTotalKey, ""), out long saved))
        {
            // If the save rolled back below the confirmed value (crash
            // before an autosave), count from the current value instead —
            // anything bred from here on is genuinely new breeding.
            _confirmedBreedTotal = Math.Min(saved, current);
        }
        else
        {
            _confirmedBreedTotal = current;
        }

        _lastReportedBreedTotal = _confirmedBreedTotal;
        SaveBreedConfirmedTotal();

        breedRabbitsReportCoroutine = StartCoroutine(BreedRabbitsReportLoop());
    }

    private void SaveBreedConfirmedTotal()
    {
        PlayerPrefs.SetString(BreedContestIdentityKey, CurrentBreedContestIdentity);
        PlayerPrefs.SetString(BreedConfirmedTotalKey, _confirmedBreedTotal.ToString());
        PlayerPrefs.Save();
    }

    // Moves any not-yet-buffered breeding into the send buffer right now.
    // Called by the 15s loop, and right before flushing on pause/quit so
    // the last few seconds of breeding aren't left behind.
    private void BufferBreedRabbitsDelta()
    {
        if (!MyInContest || MyContestObjectiveType != "BreedRabbits") return;
        if (breedRabbitsReportCoroutine == null) return; // not tracking (e.g. not ready yet)

        long currentTotal = ComputeBaselineForObjective("BreedRabbits");
        long delta = currentTotal - _lastReportedBreedTotal;
        if (delta > 0)
        {
            _lastReportedBreedTotal = currentTotal;
            _ = ReportContestProgressAsync("BreedRabbits", delta);
        }
    }

    private void StopBreedRabbitsReporting()
    {
        if (breedRabbitsReportCoroutine != null)
        {
            StopCoroutine(breedRabbitsReportCoroutine);
            breedRabbitsReportCoroutine = null;
        }
    }

    private IEnumerator BreedRabbitsReportLoop()
    {
        while (MyInContest && MyContestObjectiveType == "BreedRabbits")
        {
            yield return new WaitForSeconds(15f);

            if (!MyInContest || MyContestObjectiveType != "BreedRabbits") yield break;

            BufferBreedRabbitsDelta();
        }
    }

    long ComputeBaselineForObjective(string objectiveType)
    {
        switch (objectiveType)
        {
            case "BreedRabbits":
                return GameManager.Instance != null ? GameManager.Instance.lifetimeRabbitsBred : 0;
            default:
                return 0;
        }
    }

    // TryMatchmakeAsync removed — matchmaking is now fully server-driven via
    // the scheduled matchmakingSweep Cloud Function. No client trigger needed.

    // ---- MIGRATED to Firebase ---- kept for compatibility with existing
    // call sites; leaderId param is now unused (any member can cancel).
    public async Task CancelMySearchAsync(string guildId, string leaderId = null)
    {
        if (!IsReady || string.IsNullOrEmpty(guildId)) return;

        try
        {
            var args = new Dictionary<string, object> { { "guildId", guildId } };
            await CallFirebaseFunction("cancelSearch", args);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: CancelMySearchAsync (Firebase) failed — {e.Message}");
        }
    }

    // ---- Join ----  [MIGRATED to Firebase]
    public async Task<bool> JoinGuild(GuildInfo guild, LeaderboardUI leaderboardUI, int guildRank = 0)
    {
        if (IsGuildActionBusy)
        {
            Debug.LogWarning("GuildManager: another guild action is still in flight — ignoring JoinGuild.");
            return false;
        }

        int busyToken = BeginGuildAction();
        try
        {
            return await JoinGuildInternal(guild, leaderboardUI, guildRank);
        }
        finally
        {
            EndGuildAction(busyToken);
        }
    }

    private async Task<bool> JoinGuildInternal(GuildInfo guild, LeaderboardUI leaderboardUI, int guildRank)
    {
        if (!MeetsBigBangRequirement())
        {
            Debug.LogWarning($"GuildManager: needs {minBigBangsToUnlock} BigBangs to join a guild.");
            return false;
        }
        if (HasGuild)
        {
            Debug.LogWarning("GuildManager: already in a guild — leave it first.");
            return false;
        }
        if (guild == null || string.IsNullOrEmpty(guild.guildId))
        {
            Debug.LogWarning("GuildManager: invalid guild.");
            return false;
        }
        if (guild.memberCount >= maxMembers)
        {
            Debug.LogWarning("GuildManager: this guild is full.");
            return false;
        }

        string myPlayerId = AuthenticationService.Instance.PlayerId;
        string myPlayerName = AuthenticationService.Instance.PlayerName;

        Dictionary<string, object> response;
        try
        {
            var args = new Dictionary<string, object>
            {
                { "guildId", guild.guildId },
                { "playerName", myPlayerName },
                // Added to the guild's totalLifetimeRabbits server-side
                // (and subtracted again by leaveGuild).
                { "lifetimeRabbits", (double)MyLifetimeRabbitsForServer() }
            };
            response = await CallFirebaseFunction("joinGuild", args);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: JoinGuild (Firebase) failed — {e.Message}");
            return false;
        }

        if (response == null || !(bool)response["success"])
        {
            Debug.LogWarning("GuildManager: JoinGuild — server rejected the request.");
            return false;
        }

        InvalidateMembersCache(guild.guildId); // member list just changed (we're in it now)
        MyGuildId = guild.guildId;
        MyGuildName = guild.guildName;
        MyGuildLogoShape = guild.logoShape;
        MyGuildLogoColor = guild.logoColor;
        MyGuildLogoIconTintColor = guild.logoIconTintColor;
        IsGuildLeader = false;
        MyGuildLeaderId = guild.leaderId; // vestigial post-migration, kept for compatibility with not-yet-migrated search/contest code
        MyGuildRank = guildRank;
        MyGuildContestsWon = guild.contestsWon;
        MyGuildMemberCount = guild.memberCount + 1;
        MySearchingForContest = guild.searchingForContest;
        SaveLocalGuildState();
        AttachGuildListener(guild.guildId);

        LeaderboardManager.Instance?.SubmitScoreNow();

        OnMyGuildChanged?.Invoke();

        return true;
    }

    // ---- Leave ----  [MIGRATED to Firebase]
    // Fire-and-forget version kept for existing callers (buttons etc.).
    public void LeaveGuild() => _ = LeaveGuildAsync();

    // Awaitable version — use this when you need the server to have
    // actually processed the leave before doing something else (e.g.
    // refreshing that guild's row in the browse list).
    //
    // Returns true only if the server confirmed the leave. Local state is
    // ONLY cleared on success now: the server rejects leaving while the
    // guild is in an active contest, and the server also refuses joins for
    // a player it still sees in a guild — so pretending we left after a
    // failed call would leave the player stuck "guildless" on their screen
    // but still a member on the server.
    public async Task<bool> LeaveGuildAsync()
    {
        if (!HasGuild) return false;
        if (IsGuildActionBusy)
        {
            Debug.LogWarning("GuildManager: another guild action is still in flight — ignoring LeaveGuild.");
            return false;
        }

        int busyToken = BeginGuildAction();
        try
        {
            string leftGuildId = MyGuildId;

            try
            {
                var args = new Dictionary<string, object> { { "guildId", leftGuildId } };
                await CallFirebaseFunction("leaveGuild", args);
            }
            catch (Exception e)
            {
                // e.g. "Can't leave a guild during a contest." or no internet —
                // nothing changed server-side, so nothing changes here either.
                Debug.LogWarning($"GuildManager: LeaveGuild (Firebase) failed — {e.Message}");
                return false;
            }

            InvalidateMembersCache(leftGuildId);
            StopBreedRabbitsReporting();

            // Detaches the listener, clears the win baseline (lifetime total
            // itself is untouched) and wipes every My* field. Safe even if the
            // listener already did this (guild deleted because we were its
            // last member).
            ClearLocalGuildStateOnly();

            LeaderboardManager.Instance?.SubmitScoreNow();

            OnMyGuildChanged?.Invoke();
            return true;
        }
        finally
        {
            EndGuildAction(busyToken);
        }
    }

    // Reads the guild's real members subcollection from Firestore (the
    // server's source of truth for who's in the guild and their
    // contestProgress), then fetches ALL of those members' leaderboard
    // entries in a single request — so every member gets their real stats
    // and TRUE global rank, even if they're far outside the top 999.
    //
    // sortByContestProgress: true = highest contest contributor first
    // (contest panels), false = best global rank first (guild info panel).
    // The int in each tuple is always the member's true global rank
    // (1-based), or 0 if they haven't submitted a score yet.
    public async Task<List<(int rank, LeaderboardUI.RowData row)>> GetGuildMembersWithTrueRanksAsync(string guildId, LeaderboardUI leaderboardUI = null, bool sortByContestProgress = true)
    {
        var result = new List<(int rank, LeaderboardUI.RowData row)>();
        if (string.IsNullOrEmpty(guildId)) return result;

        try
        {
            var membersSnap = await FirebaseFirestore.DefaultInstance
                .Collection("guilds").Document(guildId).Collection("members").GetSnapshotAsync();

            var ids = new List<string>();
            foreach (var doc in membersSnap.Documents) ids.Add(doc.Id);

            // One request for every member's full leaderboard entry.
            var entriesById = new Dictionary<string, LeaderboardEntry>();
            if (ids.Count > 0 && LeaderboardManager.Instance != null)
            {
                List<LeaderboardEntry> entries = await LeaderboardManager.Instance.FetchScoresByPlayerIdsAsync(ids);
                if (entries != null)
                    foreach (var e in entries)
                        if (e != null && !string.IsNullOrEmpty(e.PlayerId))
                            entriesById[e.PlayerId] = e;
            }

            // Fallback only (e.g. that request failed): whatever the
            // Global tab already has cached.
            Dictionary<string, LeaderboardUI.RowData> cachedById = null;
            if (leaderboardUI != null)
            {
                cachedById = new Dictionary<string, LeaderboardUI.RowData>();
                List<LeaderboardUI.RowData> cached = leaderboardUI.GetCurrentEntries();
                for (int i = 0; i < cached.Count; i++)
                    cachedById[cached[i].playerId] = cached[i];
            }

            foreach (var doc in membersSnap.Documents)
            {
                var d = doc.ToDictionary();
                string playerId = doc.Id;
                string firestoreName = d.GetValueOrDefault("playerName", "") as string;
                long contestProgress = Convert.ToInt64(d.GetValueOrDefault("contestProgress", 0L));

                LeaderboardUI.RowData row;
                int rank = 0;

                if (entriesById.TryGetValue(playerId, out LeaderboardEntry entry))
                {
                    row = LeaderboardManager.ToRowData(entry);
                    rank = entry.Rank + 1; // service ranks are 0-based
                }
                else if (cachedById != null && cachedById.TryGetValue(playerId, out LeaderboardUI.RowData cachedRow))
                {
                    row = cachedRow;
                    int index = leaderboardUI.GetCurrentEntries().FindIndex(r => r.playerId == playerId);
                    rank = index >= 0 ? index + 1 : 0;
                }
                else
                {
                    row = new LeaderboardUI.RowData { playerId = playerId };
                }

                if (string.IsNullOrEmpty(row.playerName))
                    row.playerName = string.IsNullOrEmpty(firestoreName) ? "Player" : firestoreName;
                row.guildId = guildId;
                row.contestProgress = contestProgress; // server value always wins
                result.Add((rank, row));
            }

            if (sortByContestProgress)
                result.Sort((a, b) => b.row.contestProgress.CompareTo(a.row.contestProgress));
            else
                result.Sort((a, b) => RankSortKey(a.rank).CompareTo(RankSortKey(b.rank)));
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: GetGuildMembersWithTrueRanksAsync failed — {e.Message}");
        }

        return result;
    }

    // ---- Member list cache (for the guild info panels) ----
    // Opening GuildInfoPanel / GuildMemberInfoPanel used to ALWAYS fetch the
    // member list first, so the rows sat empty for a moment. Now:
    //   - Fresh cache (< MembersCacheFreshSeconds old): shown instantly, ZERO
    //     backend calls.
    //   - Stale cache: shown instantly, refreshed once in the background.
    //   - No cache: one fetch (rows stay hidden until it lands, no flash).
    // Two taps on the same guild at once share ONE fetch. The player's own
    // guild is prefetched once when it becomes known, so "My Guild" opens
    // instantly the first time too. Only the best-global-rank-first list
    // (the info panels) is cached; contest panels are unchanged.
    public const float MembersCacheFreshSeconds = 60f;
    private const int MembersCacheMaxGuilds = 200; // ~5 small rows each, cheap in memory

    private class MembersCacheEntry
    {
        public List<(int rank, LeaderboardUI.RowData row)> members;
        public float fetchedAt;
    }
    private readonly Dictionary<string, MembersCacheEntry> membersCache = new Dictionary<string, MembersCacheEntry>();
    private readonly Dictionary<string, Task<List<(int rank, LeaderboardUI.RowData row)>>> membersInFlight =
        new Dictionary<string, Task<List<(int rank, LeaderboardUI.RowData row)>>>();

    // Stores a member list; when full, drops the OLDEST entry (not everything).
    private void StoreMembers(string guildId, List<(int rank, LeaderboardUI.RowData row)> members)
    {
        if (membersCache.Count >= MembersCacheMaxGuilds && !membersCache.ContainsKey(guildId))
        {
            string oldestId = null;
            float oldest = float.MaxValue;
            foreach (var kv in membersCache)
                if (kv.Value.fetchedAt < oldest) { oldest = kv.Value.fetchedAt; oldestId = kv.Key; }
            if (oldestId != null) membersCache.Remove(oldestId);
        }
        membersCache[guildId] = new MembersCacheEntry { members = members, fetchedAt = Time.realtimeSinceStartup };
    }

    // True if we have ANY cached list for this guild (members is then
    // usable right away); isFresh says whether a refetch can be skipped.
    public bool TryGetCachedMembers(string guildId, out List<(int rank, LeaderboardUI.RowData row)> members, out bool isFresh)
    {
        members = null;
        isFresh = false;
        if (string.IsNullOrEmpty(guildId)) return false;
        if (!membersCache.TryGetValue(guildId, out MembersCacheEntry entry)) return false;
        members = entry.members;
        isFresh = Time.realtimeSinceStartup - entry.fetchedAt < MembersCacheFreshSeconds;
        return true;
    }

    // Same list as GetGuildMembersWithTrueRanksAsync(sortByContestProgress:
    // false), but fresh results come straight from the cache and concurrent
    // calls share one fetch. forceRefresh skips the cache (still shares an
    // in-flight fetch).
    public async Task<List<(int rank, LeaderboardUI.RowData row)>> GetGuildMembersCachedAsync(string guildId, LeaderboardUI leaderboardUI = null, bool forceRefresh = false)
    {
        if (string.IsNullOrEmpty(guildId)) return new List<(int rank, LeaderboardUI.RowData row)>();

        if (!forceRefresh && TryGetCachedMembers(guildId, out var cached, out bool fresh) && fresh)
            return cached;

        if (membersInFlight.TryGetValue(guildId, out var running))
            return await running;

        var task = GetGuildMembersWithTrueRanksAsync(guildId, leaderboardUI, sortByContestProgress: false);
        membersInFlight[guildId] = task;
        try
        {
            var result = await task;

            // Never cache an empty list (a failed fetch returns one) or a
            // list built before the leaderboard service was ready (it would
            // have no real ranks/stats).
            bool leaderboardReady = LeaderboardManager.Instance != null && LeaderboardManager.Instance.IsReady;
            if (result != null && result.Count > 0 && leaderboardReady)
            {
                StoreMembers(guildId, result);
            }
            return result;
        }
        finally
        {
            membersInFlight.Remove(guildId);
        }
    }

    // Call when a guild's member list is known to have changed (we joined
    // or left it) so the next open fetches the real thing.
    public void InvalidateMembersCache(string guildId)
    {
        if (!string.IsNullOrEmpty(guildId)) membersCache.Remove(guildId);
    }

    // Runs whenever our own guild state changes. Fetches our guild's member
    // list ONCE (only if we don't already have it, and the leaderboard is up).
    private void PrefetchMyGuildMembers()
    {
        if (!HasGuild || string.IsNullOrEmpty(MyGuildId)) return;
        if (LeaderboardManager.Instance == null || !LeaderboardManager.Instance.IsReady) return;
        if (membersCache.ContainsKey(MyGuildId) || membersInFlight.ContainsKey(MyGuildId)) return;
        _ = GetGuildMembersCachedAsync(MyGuildId);
    }

    // ---- Browse-list prefetch ----
    // The guild list now carries each guild's member IDs, so the members of
    // the first few guilds can be loaded in ONE leaderboard request and put
    // in the member cache — tapping any of them then opens instantly.
    // Guilds are prefetched AHEAD OF THE SCROLL (the guilds on screen + a few
    // rows around them), so by the time a player taps a row its members are
    // already cached. One request covers up to 20 guilds; a guild that was
    // already fetched recently is never fetched again (see below).
    public const int PrefetchGuildCount = 20;       // guilds per request (5 members each)
    private const int PrefetchMaxPlayerIds = 100;   // one leaderboard request
    private const float PrefetchRetrySeconds = 60f; // don't re-attempt the same guild sooner
    private readonly Dictionary<string, float> prefetchAttemptedAt = new Dictionary<string, float>();
    private bool prefetchInFlight;

    private static List<string> ParseIdList(object raw)
    {
        var list = new List<string>();
        if (raw is System.Collections.IEnumerable items && !(raw is string))
            foreach (var item in items)
                if (item is string id && !string.IsNullOrEmpty(id)) list.Add(id);
        return list;
    }

    public async void PrefetchGuildMembersAsync(IList<GuildInfo> guilds)
    {
        if (guilds == null || guilds.Count == 0 || prefetchInFlight) return;
        if (LeaderboardManager.Instance == null || !LeaderboardManager.Instance.IsReady) return;

        // Guilds that need it: member IDs known, nothing fresh cached yet.
        var wanted = new List<GuildInfo>();
        var ids = new HashSet<string>();
        for (int i = 0; i < guilds.Count && i < PrefetchGuildCount; i++)
        {
            GuildInfo g = guilds[i];
            if (g == null || g.memberPlayerIds == null || g.memberPlayerIds.Count == 0) continue;
            if (TryGetCachedMembers(g.guildId, out _, out bool fresh) && fresh) continue;
            if (prefetchAttemptedAt.TryGetValue(g.guildId, out float tried) && Time.realtimeSinceStartup - tried < PrefetchRetrySeconds) continue;
            if (wanted.Count >= PrefetchGuildCount) break;
            if (ids.Count + g.memberPlayerIds.Count > PrefetchMaxPlayerIds) break;
            wanted.Add(g);
            foreach (string id in g.memberPlayerIds) ids.Add(id);
        }
        if (wanted.Count == 0) return;

        prefetchInFlight = true;
        foreach (GuildInfo g in wanted) prefetchAttemptedAt[g.guildId] = Time.realtimeSinceStartup;
        try
        {
            List<LeaderboardEntry> entries = await LeaderboardManager.Instance.FetchScoresByPlayerIdsAsync(new List<string>(ids));
            if (entries == null) return;

            var byId = new Dictionary<string, LeaderboardEntry>();
            foreach (var e in entries)
                if (e != null && !string.IsNullOrEmpty(e.PlayerId)) byId[e.PlayerId] = e;

            foreach (GuildInfo g in wanted)
            {
                // Only cache a guild if EVERY member came back — a member
                // who has never submitted a score is left to the normal
                // on-tap fetch (it fills in the name from Firestore).
                var members = new List<(int rank, LeaderboardUI.RowData row)>();
                bool complete = true;
                foreach (string id in g.memberPlayerIds)
                {
                    if (!byId.TryGetValue(id, out LeaderboardEntry entry)) { complete = false; break; }
                    LeaderboardUI.RowData row = LeaderboardManager.ToRowData(entry);
                    row.guildId = g.guildId;
                    members.Add((entry.Rank + 1, row));
                }
                if (!complete) continue;

                members.Sort((a, b) => RankSortKey(a.rank).CompareTo(RankSortKey(b.rank)));
                StoreMembers(g.guildId, members);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: PrefetchGuildMembersAsync failed — {e.Message}");
        }
        finally
        {
            prefetchInFlight = false;
        }
    }

    // Unranked (0) sorts after every real rank.
    public static int RankSortKey(int rank) => rank > 0 ? rank : int.MaxValue;

    // Reports progress toward the current contest objective — call this
    // wherever the client tracks a stat that counts toward the contest.
    // objectiveType must match MyContestObjectiveType EXACTLY, or the call
    // is silently ignored — this is what prevents e.g. a rabbit hatch from
    // accidentally counting toward a "SendTrucks" contest just because
    // some caller forgot to check which objective is currently active.
    //
    // SCALABILITY: progress is no longer sent one Cloud Function call per
    // game event (e.g. one call per hatched rabbit — at scale that's
    // millions of invocations). It's buffered and flushed as ONE call every
    // ContestProgressFlushSeconds. Rare events (Big Bangs, quests) are sent
    // right away instead.
    //
    // NOTHING IS LOST ON A FAST CLOSE: unsent progress is saved to
    // PlayerPrefs the moment it's reported (swiping the app away kills it
    // before a network call can finish), and re-sent on the next launch if
    // that same contest is still running. Each send carries a batch ID that
    // the server remembers, so a batch that DID reach the server just
    // before the app died is never counted twice when it's re-sent.
    //
    // BreedRabbits keeps its own persistence (confirmed breed total, see
    // StartBreedRabbitsReportingIfNeeded), so it's not saved here too —
    // that would count offline breeding twice.
    private const float ContestProgressFlushSeconds = 10f;
    private static readonly HashSet<string> SendImmediatelyObjectives = new HashSet<string> { "InitiateBigBangs", "CompleteQuests" };

    private const string PendingAmountKey = "RabbitUniverse_ContestPendingAmount";
    private const string PendingIdentityKey = "RabbitUniverse_ContestPendingIdentity";
    private const string InflightIdKey = "RabbitUniverse_ContestInflightId";
    private const string InflightAmountKey = "RabbitUniverse_ContestInflightAmount";
    private const string InflightIdentityKey = "RabbitUniverse_ContestInflightIdentity";

    private long _pendingContestProgress;      // reported, not yet put in a batch
    private string _pendingIdentity = "";
    private string _inflightBatchId = "";      // batch sent (or about to be) but not confirmed yet
    private long _inflightAmount;
    private string _inflightIdentity = "";
    private Coroutine _contestProgressFlushCoroutine;
    private bool _contestProgressFlushInFlight;

    // Identifies one exact contest: same guild, opponent, start time and objective.
    private string CurrentContestIdentity =>
        $"{MyGuildId}|{MyContestOpponentGuildId}|{MyContestStartUnix}|{MyContestObjectiveType}";

    private bool HasUnsentContestProgress => _pendingContestProgress > 0 || !string.IsNullOrEmpty(_inflightBatchId);

    private static string ObjectiveOf(string identity)
    {
        if (string.IsNullOrEmpty(identity)) return "";
        int i = identity.LastIndexOf('|');
        return i >= 0 ? identity.Substring(i + 1) : "";
    }

    private void LoadUnsentContestProgress()
    {
        long.TryParse(PlayerPrefs.GetString(PendingAmountKey, "0"), out _pendingContestProgress);
        _pendingIdentity = PlayerPrefs.GetString(PendingIdentityKey, "");
        _inflightBatchId = PlayerPrefs.GetString(InflightIdKey, "");
        long.TryParse(PlayerPrefs.GetString(InflightAmountKey, "0"), out _inflightAmount);
        _inflightIdentity = PlayerPrefs.GetString(InflightIdentityKey, "");
        if (_inflightAmount <= 0) _inflightBatchId = "";
    }

    private void SaveUnsentContestProgress()
    {
        // Breed progress is persisted separately — never save it here.
        bool pendingSavable = ObjectiveOf(_pendingIdentity) != "BreedRabbits";
        bool inflightSavable = ObjectiveOf(_inflightIdentity) != "BreedRabbits";

        PlayerPrefs.SetString(PendingAmountKey, pendingSavable ? _pendingContestProgress.ToString() : "0");
        PlayerPrefs.SetString(PendingIdentityKey, pendingSavable ? _pendingIdentity : "");
        PlayerPrefs.SetString(InflightIdKey, inflightSavable ? _inflightBatchId : "");
        PlayerPrefs.SetString(InflightAmountKey, inflightSavable ? _inflightAmount.ToString() : "0");
        PlayerPrefs.SetString(InflightIdentityKey, inflightSavable ? _inflightIdentity : "");
        PlayerPrefs.Save();
    }

    public Task ReportContestProgressAsync(string objectiveType, long amount)
    {
        if (!IsReady || !HasGuild || !MyInContest || amount <= 0) return Task.CompletedTask;
        if (objectiveType != MyContestObjectiveType) return Task.CompletedTask;

        // Contest changed since the last buffered amount — drop the stale
        // buffer rather than crediting it to the wrong contest.
        string identity = CurrentContestIdentity;
        if (_pendingIdentity != identity)
        {
            _pendingContestProgress = 0;
            _pendingIdentity = identity;
        }

        _pendingContestProgress += amount;
        SaveUnsentContestProgress(); // survives the app being closed right now

        if (SendImmediatelyObjectives.Contains(objectiveType))
            _ = FlushContestProgressAsync();
        else if (_contestProgressFlushCoroutine == null)
            _contestProgressFlushCoroutine = StartCoroutine(ContestProgressFlushLoop());

        return Task.CompletedTask;
    }

    private IEnumerator ContestProgressFlushLoop()
    {
        yield return new WaitForSeconds(ContestProgressFlushSeconds);
        _contestProgressFlushCoroutine = null;
        _ = FlushContestProgressAsync();
    }

    private void ScheduleContestProgressRetry()
    {
        if (_contestProgressFlushCoroutine == null && isActiveAndEnabled)
            _contestProgressFlushCoroutine = StartCoroutine(ContestProgressFlushLoop());
    }

    private async Task FlushContestProgressAsync()
    {
        if (_contestProgressFlushInFlight || !HasUnsentContestProgress) return;

        // Not signed in yet, or still waiting to learn which contest is
        // running after a launch — keep everything and try again later.
        if (!IsReady || _awaitingInitialSnapshot)
        {
            ScheduleContestProgressRetry();
            return;
        }

        string current = CurrentContestIdentity;
        bool live = HasGuild && MyInContest;

        // An unconfirmed batch from a contest that's no longer running can't
        // count anymore (the server would ignore it anyway) — drop it.
        if (!string.IsNullOrEmpty(_inflightBatchId) && (!live || _inflightIdentity != current))
        {
            _inflightBatchId = ""; _inflightAmount = 0; _inflightIdentity = "";
            SaveUnsentContestProgress();
        }
        if (_pendingContestProgress > 0 && (!live || _pendingIdentity != current))
        {
            _pendingContestProgress = 0; _pendingIdentity = "";
            SaveUnsentContestProgress();
        }
        if (!HasUnsentContestProgress) return;

        // Package the buffer into a new batch (only when no older batch is
        // still waiting for confirmation — that one is re-sent first).
        if (string.IsNullOrEmpty(_inflightBatchId))
        {
            _inflightBatchId = Guid.NewGuid().ToString("N");
            _inflightAmount = _pendingContestProgress;
            _inflightIdentity = _pendingIdentity;
            _pendingContestProgress = 0;
            SaveUnsentContestProgress();
        }

        string batchId = _inflightBatchId;
        long amount = _inflightAmount;
        string flushedObjective = ObjectiveOf(_inflightIdentity);
        _contestProgressFlushInFlight = true;

        try
        {
            var args = new Dictionary<string, object>
            {
                { "guildId", MyGuildId },
                { "amount", (double)amount },
                { "batchId", batchId }
            };
            await CallFirebaseFunction("reportContestProgress", args);

            // Server has it — this batch is done.
            if (_inflightBatchId == batchId)
            {
                _inflightBatchId = ""; _inflightAmount = 0; _inflightIdentity = "";
                SaveUnsentContestProgress();
            }

            // Server has it now — advance + persist the confirmed breed
            // total, so a quit/crash after this point never re-sends it,
            // and anything NOT yet confirmed gets re-sent next launch.
            if (flushedObjective == "BreedRabbits")
            {
                _confirmedBreedTotal += amount;
                SaveBreedConfirmedTotal();
            }
        }
        catch (Exception e)
        {
            // Batch stays saved with the same ID — retried later, and the
            // server ignores it if it actually got through.
            Debug.LogWarning($"GuildManager: contest progress flush failed — {e.Message}");
            _contestProgressFlushInFlight = false;
            ScheduleContestProgressRetry();
            return;
        }
        finally
        {
            _contestProgressFlushInFlight = false;
        }

        // More progress came in while that was sending.
        if (_pendingContestProgress > 0)
        {
            if (SendImmediatelyObjectives.Contains(ObjectiveOf(_pendingIdentity)))
                _ = FlushContestProgressAsync();
            else
                ScheduleContestProgressRetry();
        }
    }

    void OnApplicationQuit()
    {
        BufferBreedRabbitsDelta();
        _ = FlushContestProgressAsync();
    }

    // Keeps this guild's denormalized totalLifetimeRabbits (server-side,
    // guilds/{id}.totalLifetimeRabbits) roughly in sync with this player's
    // own lifetime rabbit count — server computes the delta against this
    // player's own last-reported value, so it's safe to call repeatedly
    // with the current running total rather than an increment. Needed so
    // matchmakingSweep can scale a guild's BreedRabbits contest target off
    // its OWN total lifetime rabbits at match time (see index.js). Call
    // this periodically while in a guild — LeaderboardManager's existing
    // score-submission loop is the natural place, same cadence as the
    // leaderboard itself.
    //
    // Throttled to at most once per LifetimeRabbitsReportSeconds, and only
    // when the value actually changed. 3 minutes keeps the Guilds list's
    // totals reasonably fresh while cutting calls ~6x vs every leaderboard
    // submit (every 30s).
    private const float LifetimeRabbitsReportSeconds = 180f;
    private float _lastLifetimeRabbitsReportTime = -999999f;
    private long _lastReportedLifetimeRabbits = -1;
    private string _lastReportedLifetimeRabbitsGuildId;

    public async Task ReportLifetimeRabbitsAsync(long lifetimeRabbits)
    {
        if (!IsReady || !HasGuild || lifetimeRabbits < 0) return;

        bool guildChanged = _lastReportedLifetimeRabbitsGuildId != MyGuildId;
        if (!guildChanged)
        {
            if (lifetimeRabbits == _lastReportedLifetimeRabbits) return;
            if (Time.realtimeSinceStartup - _lastLifetimeRabbitsReportTime < LifetimeRabbitsReportSeconds) return;
        }

        _lastLifetimeRabbitsReportTime = Time.realtimeSinceStartup;
        _lastReportedLifetimeRabbits = lifetimeRabbits;
        _lastReportedLifetimeRabbitsGuildId = MyGuildId;

        try
        {
            var args = new Dictionary<string, object> { { "guildId", MyGuildId }, { "lifetimeRabbits", (double)lifetimeRabbits } };
            await CallFirebaseFunction("reportLifetimeRabbits", args);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: ReportLifetimeRabbitsAsync (Firebase) failed — {e.Message}");
        }
    }

    // Sums every member's contestProgress field directly from Firestore —
    // used for an on-demand accurate read (e.g. opening the contest panel).
    // For live UI ticking, MyContestProgress (local baseline diff) is cheaper.
    public async Task<long> GetGuildContestProgressAsync(string guildId, string leaderId = null)
    {
        if (string.IsNullOrEmpty(guildId)) return 0;
        try
        {
            var membersSnap = await FirebaseFirestore.DefaultInstance
                .Collection("guilds").Document(guildId).Collection("members").GetSnapshotAsync();

            long total = 0;
            foreach (var m in membersSnap.Documents)
            {
                var d = m.ToDictionary();
                total += Convert.ToInt64(d.GetValueOrDefault("contestProgress", 0L));
            }
            return total;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: GetGuildContestProgressAsync failed — {e.Message}");
            return 0;
        }
    }

    // ---- Contest reward claiming (Results phase) ----
    // Called when the winning-guild player taps their (now green/clickable)
    // ContestReward image. The server is the sole authority on whether this
    // is allowed and for how much — this just relays that decision. The
    // caller (UI) is responsible for actually crediting the returned amount
    // via GameManager.Instance.AddCarrots(amount) on success.
    public async Task<(bool success, bool alreadyClaimed, long amount)> ClaimContestRewardAsync()
    {
        if (!IsReady || !HasGuild) return (false, false, 0);

        try
        {
            var args = new Dictionary<string, object> { { "guildId", MyGuildId } };
            Dictionary<string, object> response = await CallFirebaseFunction("claimContestReward", args);

            if (response == null || !(bool)response["success"]) return (false, false, 0);

            bool alreadyClaimed = response.TryGetValue("alreadyClaimed", out object ac) && ac is bool acb && acb;
            long amount = Convert.ToInt64(response.GetValueOrDefault("amount", 0L));
            return (true, alreadyClaimed, amount);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: ClaimContestRewardAsync (Firebase) failed — {e.Message}");
            return (false, false, 0);
        }
    }

    // Reads the LOCAL PLAYER's own claimedReward flag directly from
    // Firestore — used to correctly show an already-claimed state (the
    // checkmark, not the clickable reward) if they claimed from a
    // different device, or are just reopening this panel after claiming.
    public async Task<bool> GetMyContestRewardClaimedAsync(string guildId)
    {
        if (string.IsNullOrEmpty(guildId)) return false;

        try
        {
            string myPlayerId = AuthenticationService.Instance.PlayerId;
            DocumentSnapshot snap = await FirebaseFirestore.DefaultInstance
                .Collection("guilds").Document(guildId).Collection("members").Document(myPlayerId).GetSnapshotAsync();
            if (!snap.Exists) return false;

            var d = snap.ToDictionary();
            return d.TryGetValue("claimedReward", out object v) && v is bool claimed && claimed;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: GetMyContestRewardClaimedAsync failed — {e.Message}");
            return false;
        }
    }

    // ---- Auto-claim: contest reward missed during the Results window ----
    // If the player didn't open the app while their guild's 24-hour
    // Results phase was still up, resultsExpirySweep (server-side) already
    // stashed their unclaimed share as pendingRewardAmount on their own
    // member doc, right before clearing that guild's Results fields. This
    // reads it back (and clears it) the moment this session starts. Both
    // anti-abuse requirements — still a member of the guild that won, and
    // hasn't already claimed (manually or via a previous auto-claim) — are
    // enforced server-side by claimPendingReward itself; see index.js.
    public async Task ClaimPendingRewardIfAnyAsync()
    {
        if (!IsReady || !HasGuild) return;

        try
        {
            var args = new Dictionary<string, object> { { "guildId", MyGuildId } };
            Dictionary<string, object> response = await CallFirebaseFunction("claimPendingReward", args);
            if (response == null || !(bool)response["success"]) return;

            long amount = Convert.ToInt64(response.GetValueOrDefault("amount", 0L));
            if (amount > 0)
                GameManager.Instance?.AddCarrots(amount);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"GuildManager: ClaimPendingRewardIfAnyAsync failed — {e.Message}");
        }
    }

    void OnApplicationPause(bool paused)
    {
        // The real-time Firestore listener keeps receiving updates even
        // while backgrounded on most platforms, but re-attaching on resume
        // is a cheap safety net in case the connection was dropped.
        if (paused)
        {
            // Don't lose buffered contest progress when backgrounded —
            // including the last few seconds of breeding since the 15s tick.
            // (If this flush doesn't make it out before the OS suspends us,
            // nothing is lost: it's not "confirmed" yet, so the next resume/
            // launch re-sends it.)
            BufferBreedRabbitsDelta();
            _ = FlushContestProgressAsync();
            return;
        }

        if (IsReady && HasGuild)
            AttachGuildListener(MyGuildId);
    }

    void OnDestroy()
    {
        OnMyGuildChanged -= PrefetchMyGuildMembers;
        DetachGuildListener();
    }
}
