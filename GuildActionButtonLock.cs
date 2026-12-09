using UnityEngine;
using UnityEngine.UI;

// Greys out + blocks a guild button while ANY guild action (create / join /
// leave / search contest) is waiting on the backend — see
// GuildManager.IsGuildActionBusy.
//
// Works through a CanvasGroup on the button's own GameObject (added
// automatically) instead of touching Button.interactable, so it never fights
// the scripts that already manage interactable themselves (Join button's
// full/has-guild check, Create button's name/carrots check, Search Contest's
// Results-phase cooldown...). The button just shows its normal Disabled look
// while locked.
//
// Most guild buttons get this attached automatically by their own script.
// Only add it by hand to buttons with no guild script on them — i.e. the
// "Create Guild" button on GuildStatus_NoGuild that opens the creation panel.
[DisallowMultipleComponent]
public class GuildActionButtonLock : MonoBehaviour
{
    private CanvasGroup group;

    // Call from any script that owns a guild button — adds this component
    // if it isn't there yet. Safe to call repeatedly.
    public static void AttachTo(Selectable target)
    {
        if (target == null) return;
        if (target.GetComponent<GuildActionButtonLock>() == null)
            target.gameObject.AddComponent<GuildActionButtonLock>();
    }

    void Awake()
    {
        group = GetComponent<CanvasGroup>();
        if (group == null) group = gameObject.AddComponent<CanvasGroup>();
    }

    void OnEnable()
    {
        GuildManager.OnGuildActionBusyChanged += Apply;
        Apply();
    }

    void OnDisable()
    {
        GuildManager.OnGuildActionBusyChanged -= Apply;
    }

    void Apply()
    {
        if (group == null) return;
        group.interactable = !GuildManager.IsGuildActionBusy;
    }
}
