using UnityEngine;
using System.Collections;

// Lives on the "GuildStatus" GameObject (underneath the Guilds list
// scrollview). Switches between the 3 pre-placed status prefab instances
// based on the player's current state:
//   - GuildStatus_Locked        — hasn't met the BigBang requirement yet
//   - GuildStatus_NoGuild       — unlocked, but not currently in a guild
//   - GuildStatus_GuildMember   — currently in a guild
//
// While guild data isn't loaded yet (still signing in, or — for a player
// already in a guild — waiting for that guild's first live update), ONLY
// the loading text is shown and all 3 panels stay hidden, same idea as the
// leaderboard / guild rows.
//
// Refreshes whenever this becomes active (i.e. every time the Guilds tab
// opens, since GuildStatus itself is only active on that tab — see
// LeaderboardTabController) AND live, immediately, whenever the player's
// guild changes (join/leave/create) while already sitting on this tab.
public class GuildStatusController : MonoBehaviour
{
    public static GuildStatusController Instance { get; private set; }

    [Header("The 3 pre-placed prefab instances, as children of this GameObject")]
    public GameObject lockedStatus;
    public GameObject noGuildStatus;
    public GameObject guildMemberStatus;

    [Header("Loading")]
    [Tooltip("Your 'loading' text object — the ONLY thing shown here until guild data has loaded.")]
    public GameObject loadingText;
    [Tooltip("Optional — the Guilds list. If assigned, also waits for the guild rows' first load so the rows and the status panel appear together. Leave empty to ignore.")]
    public GuildsListUI guildsListUI;

    private Coroutine waitForLoadCoroutine;

    void Awake()
    {
        Instance = this;
    }

    void OnEnable()
    {
        Refresh();
        if (GuildManager.Instance != null)
            GuildManager.Instance.OnMyGuildChanged += Refresh;
    }

    void OnDisable()
    {
        if (GuildManager.Instance != null)
            GuildManager.Instance.OnMyGuildChanged -= Refresh;

        if (waitForLoadCoroutine != null) { StopCoroutine(waitForLoadCoroutine); waitForLoadCoroutine = null; }
        if (loadingText != null) loadingText.SetActive(false);
    }

    bool IsLoaded()
    {
        if (GuildManager.Instance == null || !GuildManager.Instance.IsGuildStateLoaded) return false;
        if (guildsListUI != null && !guildsListUI.HasLoadedOnce) return false;
        return true;
    }

    public void Refresh()
    {
        // Skip only while a panel that ACTUALLY hides GuildStatus is open
        // (GuildMemberInfoPanel) — NOT just because some other panel (like
        // the browsing GuildInfoPanel, which never touches GuildStatus at
        // all) happens to be open. The earlier broader check incorrectly
        // blocked GuildStatus from updating immediately after joining a
        // guild via the browsing panel, where GuildStatus was visible and
        // should update the instant the join succeeds.
        if (GuildInfoPanelUI.IsGuildStatusHiddenByOpenPanel) return;

        if (!IsLoaded())
        {
            if (lockedStatus != null) lockedStatus.SetActive(false);
            if (noGuildStatus != null) noGuildStatus.SetActive(false);
            if (guildMemberStatus != null) guildMemberStatus.SetActive(false);
            if (loadingText != null) loadingText.SetActive(true);

            // Nothing fires an event for "sign-in finished" / the snapshot
            // timeout, so poll lightly until loaded, then refresh once.
            if (waitForLoadCoroutine == null && isActiveAndEnabled)
                waitForLoadCoroutine = StartCoroutine(WaitForLoadThenRefresh());
            return;
        }

        if (loadingText != null) loadingText.SetActive(false);

        bool unlocked = GuildManager.Instance.MeetsBigBangRequirement();
        bool hasGuild = GuildManager.Instance.HasGuild;

        if (lockedStatus != null) lockedStatus.SetActive(!unlocked);
        if (noGuildStatus != null) noGuildStatus.SetActive(unlocked && !hasGuild);
        if (guildMemberStatus != null) guildMemberStatus.SetActive(unlocked && hasGuild);
    }

    IEnumerator WaitForLoadThenRefresh()
    {
        var poll = new WaitForSecondsRealtime(0.2f);
        while (!IsLoaded())
            yield return poll;

        waitForLoadCoroutine = null;
        Refresh();
    }
}
