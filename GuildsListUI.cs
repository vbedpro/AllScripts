using UnityEngine;
using UnityEngine.UI;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

// Guilds tab's scrollable list of every guild. Virtualized the exact same
// way as LeaderBoardUI's top-999 list: Content is positioned/sized by hand
// (NOT Vertical Layout Group / Content Size Fitter), and only enough rows
// to cover the visible viewport (+ buffer) are ever instantiated, reused
// as you scroll.
//
// Data comes 100% from Firebase now:
//   - The listGuilds Cloud Function returns guilds ALREADY SORTED (contests
//     won desc, then total lifetime rabbits desc), with the real member
//     count and lifetime-rabbits total stored on each guild doc by the
//     server. Nothing is computed client-side from the player leaderboard
//     anymore, so totals are correct for every guild — not just guilds
//     whose members happen to be in the top 999 players.
//   - Pages of `pageSize` guilds are loaded on demand: the first page right
//     away, the next one whenever you scroll near the bottom, up to
//     GuildManager.topGuildCount in total.
//   - Empty guilds are cleaned up server-side (leaveGuild deletes a guild
//     when its last member leaves) — the client never deletes anything.
//   - While the Guilds tab is open, the loaded pages are re-fetched every
//     `refreshInterval` seconds so new guilds / rank changes show up.
public class GuildsListUI : MonoBehaviour
{
    [Header("Prefab")]
    public GuildRowUI rowPrefab;

    [Header("Virtualized Scroll")]
    public ScrollRect scrollRect;
    public RectTransform viewport;
    public RectTransform content;
    [Tooltip("Must match Row Prefab's actual height in pixels.")]
    public float rowHeight = 90f;
    public float rowSpacing = 10f;
    [Tooltip("Extra rows instantiated above/below the visible area so scrolling doesn't flash blank rows for a frame.")]
    public int bufferRows = 2;
    [Tooltip("Extra empty space below the last row, so it can scroll fully into view instead of being clipped/unreachable at the bottom of the list.")]
    public float bottomPadding = 0f;

    [Header("Loading")]
    [Tooltip("Guilds per request (max 100 — the server caps it).")]
    public int pageSize = 100;
    [Tooltip("Start loading the next page when the player scrolls within this many rows of the bottom.")]
    public int loadMoreThreshold = 15;
    [Tooltip("Seconds between automatic refreshes while the Guilds tab is open.")]
    public float refreshInterval = 60f;
    [Tooltip("Seconds before retrying after a failed load (e.g. no internet).")]
    public float retryDelay = 5f;

    [Header("Guild Info Panel")]
    public GuildInfoPanelUI infoPanel;
    [Tooltip("Same LeaderboardUI that manages the Global tab — only used as a fallback source of player stats for member lists.")]
    public LeaderboardUI leaderboardUI;

    float RowStride => rowHeight + rowSpacing;

    private readonly List<GuildManager.GuildInfo> currentGuilds = new List<GuildManager.GuildInfo>();

    // Exposed so other scripts (e.g. the "Join Random Guild" button) can
    // pick from whatever's already loaded, without a separate fetch.
    // Already sorted (Contests Won desc, tiebreak Lifetime Rabbits desc) —
    // index+1 is each guild's current display rank.
    public List<GuildManager.GuildInfo> CurrentGuilds => currentGuilds;
    private readonly List<GuildRowUI> pool = new List<GuildRowUI>();

    // True once the first page has loaded successfully — read by
    // LeaderboardTabController for its "loading..." text.
    public bool HasLoadedOnce { get; private set; } = false;

    // Paging state
    private GuildManager.GuildsPageCursor nextCursor; // where the next page starts
    private bool reachedEnd = false;                  // server said there's nothing after the last loaded guild
    private bool isLoading = false;                   // one request chain at a time (reload OR load-more)
    private float nextReloadTime = 0f;                // unscaled time the next automatic reload is due

    private bool isDestroyed = false;
    private Coroutine refreshLoopCoroutine;

    int MaxGuilds => GuildManager.Instance != null ? Mathf.Max(1, GuildManager.Instance.topGuildCount) : 999;

    void Awake()
    {
        if (scrollRect != null)
            scrollRect.onValueChanged.AddListener(_ => RefreshVisibleRows());
    }

    void OnEnable()
    {
        // Repaint immediately with whatever's already cached, so reopening
        // the tab never looks blank while a refresh runs.
        UpdateContentSize();
        RefreshVisibleRows();

        if (refreshLoopCoroutine == null)
            refreshLoopCoroutine = StartCoroutine(RefreshLoop());
    }

    void OnDisable()
    {
        // Unity stops coroutines on disable anyway — just forget the handle
        // so OnEnable starts a fresh one.
        refreshLoopCoroutine = null;
    }

    void OnDestroy() { isDestroyed = true; }

    // The Guilds tab is actually on screen.
    bool IsVisible() => LeaderboardUI.leaderboardOpen && LeaderboardTabController.guildsActive;

    // Loads the first page as soon as guilds are ready (so the tab opens
    // instantly), then only keeps refreshing while the tab is visible —
    // no requests at all while the player is just playing the game.
    // Opening the tab after it's gone stale triggers an immediate refresh.
    IEnumerator RefreshLoop()
    {
        var poll = new WaitForSecondsRealtime(0.5f);

        while (GuildManager.Instance == null || !GuildManager.Instance.IsReady)
            yield return poll;

        while (!isDestroyed)
        {
            bool due = Time.unscaledTime >= nextReloadTime && (IsVisible() || !HasLoadedOnce);
            if (due && !isLoading && NetworkStatusManager.HasInternet)
            {
                Task reload = ReloadAsync();
                while (!reload.IsCompleted) yield return null;
            }

            // Tab on screen + list loaded: keep warming the member cache for
            // the guilds on screen (covers the moment the tab first opens).
            PrefetchVisibleRange();

            yield return poll;
        }
    }

    // Re-fetches everything currently loaded (at least one page), from the
    // top. On any failure the list on screen is left untouched.
    public async Task ReloadAsync()
    {
        if (isLoading || GuildManager.Instance == null) return;
        isLoading = true;

        try
        {
            int targetCount = Mathf.Clamp(currentGuilds.Count, 1, MaxGuilds);
            var fresh = new List<GuildManager.GuildInfo>();
            GuildManager.GuildsPageCursor cursor = null;
            bool end = false;

            while (fresh.Count < targetCount)
            {
                var (page, next, ok) = await GuildManager.Instance.FetchGuildsPageAsync(cursor, PageSizeFor(fresh.Count));
                if (isDestroyed) return;
                if (!ok)
                {
                    nextReloadTime = Time.unscaledTime + retryDelay;
                    return;
                }

                AppendUnique(fresh, page);
                cursor = next;
                if (next == null || page.Count == 0) { end = true; break; }
            }

            currentGuilds.Clear();
            currentGuilds.AddRange(fresh);
            nextCursor = cursor;
            reachedEnd = end || currentGuilds.Count >= MaxGuilds;
            HasLoadedOnce = true;
            nextReloadTime = Time.unscaledTime + refreshInterval;

            UpdateContentSize();
            RefreshVisibleRows();
            SyncOwnGuildRankIfPresent();
        }
        finally
        {
            isLoading = false;
        }
    }

    // Appends the next page below what's already loaded (infinite scroll).
    async Task LoadNextPageAsync()
    {
        if (isLoading || reachedEnd || !HasLoadedOnce || GuildManager.Instance == null) return;
        if (currentGuilds.Count >= MaxGuilds) { reachedEnd = true; return; }
        isLoading = true;

        try
        {
            var (page, next, ok) = await GuildManager.Instance.FetchGuildsPageAsync(nextCursor, PageSizeFor(currentGuilds.Count));
            if (isDestroyed || !ok) return; // will try again on the next scroll

            AppendUnique(currentGuilds, page);
            if (currentGuilds.Count > MaxGuilds)
                currentGuilds.RemoveRange(MaxGuilds, currentGuilds.Count - MaxGuilds);

            nextCursor = next;
            reachedEnd = next == null || page.Count == 0 || currentGuilds.Count >= MaxGuilds;

            UpdateContentSize();
            RefreshVisibleRows();
            SyncOwnGuildRankIfPresent();
        }
        finally
        {
            isLoading = false;
        }
    }

    int PageSizeFor(int alreadyLoaded)
    {
        return Mathf.Clamp(Mathf.Min(pageSize, MaxGuilds - alreadyLoaded), 1, 100);
    }

    // Rankings can shift between two page requests, so the same guild can
    // occasionally show up on both pages — keep only its first appearance.
    static void AppendUnique(List<GuildManager.GuildInfo> target, List<GuildManager.GuildInfo> page)
    {
        var seen = new HashSet<string>(target.Select(g => g.guildId));
        foreach (var g in page)
            if (g != null && seen.Add(g.guildId))
                target.Add(g);
    }

    void MaybeLoadMore(int lastVisibleIndex)
    {
        if (isLoading || reachedEnd || !HasLoadedOnce) return;
        if (lastVisibleIndex < currentGuilds.Count - 1 - loadMoreThreshold) return;
        _ = LoadNextPageAsync();
    }

    // Keeps GuildManager's cached MyGuildRank/ContestsWon/MemberCount
    // (used by GuildStatus_GuildMember's display) in sync with the guild's
    // ACTUAL current position in this sorted list. Only possible if the
    // player's guild is within the pages loaded so far.
    void SyncOwnGuildRankIfPresent()
    {
        if (GuildManager.Instance == null || !GuildManager.Instance.HasGuild) return;

        int index = currentGuilds.FindIndex(g => g.guildId == GuildManager.Instance.MyGuildId);
        if (index == -1) return;

        GuildManager.Instance.UpdateMyGuildStats(index + 1, currentGuilds[index].contestsWon, currentGuilds[index].memberCount);
    }

    // Same order as the server's listGuilds query: contests won desc,
    // lifetime rabbits desc, then guildId desc as a stable tiebreak.
    static int CompareGuilds(GuildManager.GuildInfo a, GuildManager.GuildInfo b)
    {
        int c = b.contestsWon.CompareTo(a.contestsWon);
        if (c != 0) return c;
        c = b.lifetimeRabbits.CompareTo(a.lifetimeRabbits);
        if (c != 0) return c;
        return string.CompareOrdinal(b.guildId, a.guildId);
    }

    void SortGuilds()
    {
        currentGuilds.Sort(CompareGuilds);
    }

    // A guild that isn't loaded yet only belongs in the list if it sorts
    // inside the range we've loaded — otherwise it'd sit at the bottom out
    // of order (it'll show up naturally when its page loads).
    bool BelongsInLoadedRange(GuildManager.GuildInfo guild)
    {
        if (reachedEnd || currentGuilds.Count == 0) return true;
        return CompareGuilds(guild, currentGuilds[currentGuilds.Count - 1]) < 0;
    }

    void UpdateContentSize()
    {
        if (content == null) return;
        // rowHeight per item + rowSpacing BETWEEN items only (not after the
        // last one), so the list can't scroll past the last guild.
        float totalHeight = currentGuilds.Count > 0
            ? currentGuilds.Count * rowHeight + (currentGuilds.Count - 1) * rowSpacing + bottomPadding
            : 0f;
        content.sizeDelta = new Vector2(content.sizeDelta.x, totalHeight);
    }

    // ── Virtualization core ──────────────────────────────────────────
    void RefreshVisibleRows()
    {
        if (content == null || viewport == null || currentGuilds.Count == 0)
        {
            foreach (GuildRowUI r in pool) r.gameObject.SetActive(false);
            return;
        }

        float scrollOffset = Mathf.Max(0f, content.anchoredPosition.y);
        float viewportHeight = viewport.rect.height;

        int firstVisible = Mathf.Max(0, Mathf.FloorToInt(scrollOffset / RowStride) - bufferRows);
        int visibleCount = Mathf.CeilToInt(viewportHeight / RowStride) + bufferRows * 2 + 1;
        int lastVisible = Mathf.Min(currentGuilds.Count - 1, firstVisible + visibleCount);

        int neededPoolSize = Mathf.Max(0, lastVisible - firstVisible + 1);
        while (pool.Count < neededPoolSize)
        {
            GuildRowUI r = Instantiate(rowPrefab, content);
            SetupRowRectTransform(r.GetComponent<RectTransform>());
            r.onRowClicked = (rank, guild) => OpenGuildInfo(rank, guild);
            pool.Add(r);
        }

        int poolIndex = 0;
        for (int dataIndex = firstVisible; dataIndex <= lastVisible; dataIndex++)
        {
            GuildRowUI row = pool[poolIndex];
            poolIndex++;

            PositionRow(row.GetComponent<RectTransform>(), dataIndex);
            row.gameObject.SetActive(true);
            row.Set(dataIndex + 1, currentGuilds[dataIndex]);
        }

        for (int i = poolIndex; i < pool.Count; i++)
            pool[i].gameObject.SetActive(false);

        MaybeLoadMore(lastVisible);

        visibleFirst = firstVisible;
        visibleLast = lastVisible;
        PrefetchVisibleRange();
    }

    // The range of guilds currently on screen (+ buffer rows).
    int visibleFirst = 0;
    int visibleLast = -1;

    // Warms the member cache for the guilds on screen, so tapping any of
    // them opens instantly. GuildManager skips guilds that are already
    // cached or were just attempted, and runs at most one request at a time.
    void PrefetchVisibleRange()
    {
        if (GuildManager.Instance == null || !HasLoadedOnce || !IsVisible() || !NetworkStatusManager.HasInternet) return;
        if (visibleLast < visibleFirst || visibleFirst >= currentGuilds.Count) return;

        int last = Mathf.Min(visibleLast, currentGuilds.Count - 1);
        GuildManager.Instance.PrefetchGuildMembersAsync(currentGuilds.GetRange(visibleFirst, last - visibleFirst + 1));
    }

    void SetupRowRectTransform(RectTransform rt)
    {
        if (rt == null) return;
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(1f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.sizeDelta = new Vector2(0f, rowHeight);
    }

    void PositionRow(RectTransform rt, int dataIndex)
    {
        if (rt == null) return;
        rt.anchoredPosition = new Vector2(0f, -dataIndex * RowStride);
    }

    // Re-reads ONE guild's doc straight from Firestore and updates (or
    // removes) its row — used right after a join/leave/contest win so the
    // list reflects it immediately instead of at the next refresh.
    public async void RefreshSingleGuildTotals(string guildId)
    {
        if (string.IsNullOrEmpty(guildId) || GuildManager.Instance == null) return;

        var (fresh, ok) = await GuildManager.Instance.FetchSingleGuildAsync(guildId);
        if (isDestroyed || !ok) return;

        int index = currentGuilds.FindIndex(g => g.guildId == guildId);

        if (fresh == null)
        {
            // Guild no longer exists (last member left → server deleted it).
            if (index >= 0) currentGuilds.RemoveAt(index);
        }
        else if (index >= 0)
        {
            currentGuilds[index] = fresh;
        }
        else if (BelongsInLoadedRange(fresh))
        {
            currentGuilds.Add(fresh);
        }

        SortGuilds();
        UpdateContentSize();
        RefreshVisibleRows();
        SyncOwnGuildRankIfPresent();
    }

    // Injects a newly-created (or updated) guild into the browse list
    // immediately, instead of waiting for the next refresh.
    public void AddOrUpdateGuild(GuildManager.GuildInfo guild)
    {
        if (guild == null || string.IsNullOrEmpty(guild.guildId)) return;

        int index = currentGuilds.FindIndex(g => g.guildId == guild.guildId);
        if (index >= 0) currentGuilds[index] = guild;
        else if (BelongsInLoadedRange(guild)) currentGuilds.Add(guild);

        SortGuilds();
        UpdateContentSize();
        RefreshVisibleRows();
        SyncOwnGuildRankIfPresent();
    }

    // Opens the panel instantly with the row's data, then fills in the
    // member list once it arrives (same pattern as JoinRandomGuildButton).
    async void OpenGuildInfo(int rank, GuildManager.GuildInfo guild)
    {
        AudioManager.Instance?.PlayUiElementClick();
        if (infoPanel == null) return;

        // Cached members (even slightly old) show INSTANTLY, so the rows are
        // never blank. null = nothing cached yet: the panel keeps the member
        // rows hidden (no empty-slot flash) until the fetch lands.
        List<(int rank, LeaderboardUI.RowData row)> cachedMembers = null;
        bool isFresh = false;
        if (GuildManager.Instance != null)
            GuildManager.Instance.TryGetCachedMembers(guild.guildId, out cachedMembers, out isFresh);

        infoPanel.Show(rank, guild, cachedMembers);
        if (cachedMembers != null && isFresh) return; // nothing to fetch

        List<(int rank, LeaderboardUI.RowData row)> members = await GetMembersIncludingSelf(guild, leaderboardUI);
        if (isDestroyed) return;
        infoPanel.PopulateMembersIfShowing(guild.guildId, members);
    }

    // The guild's real members (from Firestore, with each member's TRUE
    // global rank and stats from the leaderboard), best global rank
    // first. The local player is
    // a real Firestore member of their own guild, so no special "add self"
    // case is needed anymore.
    public static async Task<List<(int rank, LeaderboardUI.RowData row)>> GetMembersIncludingSelf(GuildManager.GuildInfo guild, LeaderboardUI leaderboardUI)
    {
        if (guild == null || string.IsNullOrEmpty(guild.guildId) || GuildManager.Instance == null)
            return new List<(int rank, LeaderboardUI.RowData row)>();

        // Already sorted by global rank (unranked last). Fresh results come
        // from GuildManager's short-lived cache (no backend call).
        return await GuildManager.Instance.GetGuildMembersCachedAsync(guild.guildId, leaderboardUI);
    }
}
