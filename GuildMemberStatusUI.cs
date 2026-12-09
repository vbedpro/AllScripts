using UnityEngine;
using TMPro;
using System.Collections.Generic;

// Lives on GuildStatus_GuildMember. Populates the player's own guild's
// name/rank/contests-won, and opens the (currently reused GuildInfoPanelUI,
// standing in for the not-yet-built GuildMemberInfoPanel) "My Guild"
// button.
public class GuildMemberStatusUI : MonoBehaviour
{
    [Header("Text")]
    public TextMeshProUGUI guildNameText;
    public TextMeshProUGUI guildRankText;
    public TextMeshProUGUI contestsWonText;

    [Header("My Guild Button")]
    public UnityEngine.UI.Button myGuildButton;
    [Tooltip("Small warning icon next to myGuildButton — visible only while the player's guild is in an ongoing contest, hidden otherwise.")]
    public GameObject ongoingContestWarningIcon;

    [Header("Panel (TEMPORARY — reusing GuildInfoPanelUI until GuildMemberInfoPanel exists)")]
    public GuildInfoPanelUI infoPanel;
    public LeaderboardUI leaderboardUI;

    void OnEnable()
    {
        Refresh();
        if (GuildManager.Instance != null)
        {
            GuildManager.Instance.OnMyGuildChanged += Refresh;
            // Entering/leaving an ongoing contest doesn't necessarily fire
            // OnMyGuildChanged, so the warning icon also needs this one —
            // same pair GuildSearchContestUI listens to for contest state.
            GuildManager.Instance.OnSearchingForContestChanged += Refresh;
        }

        if (myGuildButton != null)
            myGuildButton.onClick.AddListener(OpenMyGuild);
    }

    void OnDisable()
    {
        if (GuildManager.Instance != null)
        {
            GuildManager.Instance.OnMyGuildChanged -= Refresh;
            GuildManager.Instance.OnSearchingForContestChanged -= Refresh;
        }

        if (myGuildButton != null)
            myGuildButton.onClick.RemoveListener(OpenMyGuild);
    }

    void Refresh()
    {
        if (GuildManager.Instance == null || !GuildManager.Instance.HasGuild)
        {
            if (ongoingContestWarningIcon != null) ongoingContestWarningIcon.SetActive(false);
            return;
        }

        if (guildNameText != null) guildNameText.text = GuildManager.Instance.MyGuildName;
        if (guildRankText != null) guildRankText.text = "#" + Mathf.Max(GuildManager.Instance.MyGuildRank, 1);
        if (contestsWonText != null) contestsWonText.text = GuildManager.Instance.MyGuildContestsWon.ToString();
        // Logo (shape + background) is owned by GuildSearchContestUI now,
        // not here — this script used to also set it, which was writing
        // conflicting sprites onto the same Image object.

        // Visible only while actually in an ongoing contest — NOT during
        // the 24-hour Results phase afterward (that's a resolved contest,
        // nothing left to warn about), and not while merely searching.
        if (ongoingContestWarningIcon != null) ongoingContestWarningIcon.SetActive(GuildManager.Instance.MyInContest);
    }

    async void OpenMyGuild()
    {
        if (GuildManager.Instance == null || !GuildManager.Instance.HasGuild || infoPanel == null) return;

        GuildManager.GuildInfo guild = new GuildManager.GuildInfo
        {
            guildId = GuildManager.Instance.MyGuildId,
            guildName = GuildManager.Instance.MyGuildName,
            logoShape = GuildManager.Instance.MyGuildLogoShape,
            logoColor = GuildManager.Instance.MyGuildLogoColor,
            logoIconTintColor = GuildManager.Instance.MyGuildLogoIconTintColor,
            contestsWon = GuildManager.Instance.MyGuildContestsWon,
            memberCount = GuildManager.Instance.MyGuildMemberCount
        };

        // Opens INSTANTLY. Cached members (prefetched when the guild became
        // known, or from a previous open) fill the rows right away; if
        // there's nothing cached yet, the member rows stay hidden (no
        // empty-slot flash) until the fetch below lands.
        GuildManager.Instance.TryGetCachedMembers(guild.guildId, out var cachedMembers, out bool isFresh);
        infoPanel.Show(GuildManager.Instance.MyGuildRank, guild, cachedMembers);
        if (cachedMembers != null && isFresh) return; // nothing to fetch

        var members = await GuildsListUI.GetMembersIncludingSelf(guild, leaderboardUI);
        infoPanel.PopulateMembersIfShowing(guild.guildId, members);
    }
}
