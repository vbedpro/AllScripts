using UnityEngine;
using UnityEngine.UI;

// Lives on GuildStatus_NoGuild's "Join Random Guild" button. Picks a
// random guild from whatever's already loaded in the Guilds list, joins
// it, and opens its info (TEMPORARY — reusing GuildInfoPanelUI as a
// stand-in for GuildMemberInfoPanel until that prefab/script exists).
public class JoinRandomGuildButton : MonoBehaviour
{
    public Button button;
    public GuildsListUI guildsListUI;
    public LeaderboardUI leaderboardUI;
    public GuildInfoPanelUI infoPanel; // TEMPORARY stand-in — swap for GuildMemberInfoPanel later
    [Tooltip("GuildStatus_NoGuild itself — hidden the instant the panel opens optimistically (GuildStatusController normally only swaps this once the join actually confirms, which would otherwise leave it showing underneath the panel for however long the join takes), and restored if the join fails.")]
    public GameObject guildStatusNoGuildObject;

    void OnEnable()
    {
        if (button != null) button.onClick.AddListener(OnClick);
        GuildActionButtonLock.AttachTo(button); // greyed out while any guild action is in flight
    }

    void OnDisable()
    {
        if (button != null) button.onClick.RemoveListener(OnClick);
    }

    async void OnClick()
    {
        if (GuildManager.Instance == null || guildsListUI == null) return;
        if (GuildManager.IsGuildActionBusy) return; // another guild action still waiting on the backend

        var guilds = guildsListUI.CurrentGuilds;
        if (guilds == null || guilds.Count == 0)
        {
            Debug.LogWarning("JoinRandomGuildButton: no guilds available to join.");
            return;
        }

        // Only guilds that still have room — picking a full one would just
        // get rejected by the server ("Guild is full.").
        int maxMembers = GuildManager.Instance.maxMembers;
        var openIndexes = new System.Collections.Generic.List<int>();
        for (int i = 0; i < guilds.Count; i++)
            if (guilds[i] != null && guilds[i].memberCount < maxMembers)
                openIndexes.Add(i);

        if (openIndexes.Count == 0)
        {
            Debug.LogWarning("JoinRandomGuildButton: every loaded guild is full.");
            return;
        }

        int index = openIndexes[Random.Range(0, openIndexes.Count)];
        GuildManager.GuildInfo guild = guilds[index];
        int rank = index + 1; // list is already sorted, matches display rank

        // Optimistic: disable immediately so the button visibly reacts to
        // the press instead of appearing dead during a Cloud Function cold
        // start. Also open the info panel right away with cached data and
        // empty member slots — it fills in for real below once the join
        // actually succeeds, same pattern as GuildMemberStatusUI's "My
        // Guild" button.
        if (button != null) button.interactable = false;
        if (guildStatusNoGuildObject != null) guildStatusNoGuildObject.SetActive(false);
        if (infoPanel != null)
            infoPanel.Show(rank, guild, null); // null = member rows stay hidden until the real list arrives (no empty-slot flash)

        bool success = await GuildManager.Instance.JoinGuild(guild, leaderboardUI, rank);

        if (button != null) button.interactable = true;

        if (!success)
        {
            // Roll back — nothing actually happened, so close the panel we
            // optimistically opened rather than leave it showing a guild
            // the player never joined, and bring GuildStatus_NoGuild back.
            if (infoPanel != null) infoPanel.Close();
            if (guildStatusNoGuildObject != null) guildStatusNoGuildObject.SetActive(true);
            return;
        }

        // GuildStatusController already swaps to GuildStatus_GuildMember
        // automatically via OnMyGuildChanged — this just fills the panel
        // we already opened with the real member list.
        if (infoPanel != null)
        {
            var members = await GuildsListUI.GetMembersIncludingSelf(guild, leaderboardUI);
            infoPanel.PopulateMembersIfShowing(guild.guildId, members);
        }

        // Update that guild's row (member count / total rabbits) right away.
        guildsListUI.RefreshSingleGuildTotals(guild.guildId);
    }
}
