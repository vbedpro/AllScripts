using UnityEngine;
using TMPro;
using System.Collections;

// Holds the loading screen up on a player's FIRST launch until Unity Gaming
// Services sign-in has actually succeeded — the game can't be started
// offline the very first time. Every later launch skips the wait entirely
// (the loading screen just fades out), so returning players can play
// offline as normal, with only the internet-gated features blocked.
//
// "First launch" = the player has never finished choosing a nickname
// (same PlayerPrefs key AuthenticationPopUp writes). So someone who got
// online once but closed the app before picking a name still counts as a
// first launch next time — correct, since the nickname popup needs the
// connection too.
//
// Why this matters: before this gate, launching offline the first time
// meant no sign-in → no nickname popup → no tutorial → no quests, and the
// tutorial would later start on top of real progress (and quitting it
// mid-way wipes the save by design).
//
// SETUP:
//   - Put this on any always-active object (e.g. your managers object).
//   - Loading Screen: a full-screen panel on a Canvas with the HIGHEST
//     Sort Order in the scene, with a raycast-target Image covering the
//     whole screen (that's what blocks taps/camera drags underneath).
//     This script controls it completely — start it ACTIVE in the scene
//     so it covers frame 0.
//   - Loading Canvas Group: on that same panel (for the fade-out).
//   - Status Text: optional TMP text on the panel.
public class FirstLaunchGate : MonoBehaviour
{
    // True while the first-launch wait is still holding the game.
    public static bool IsBlocking { get; private set; } = false;

    // Same key AuthenticationPopUp/LeaderboardManager use.
    private const string HasSetNicknameKey = "RabbitUniverse_HasSetNickname";

    [Header("Loading Screen")]
    public GameObject loadingScreen;
    public CanvasGroup loadingCanvasGroup;
    public float fadeOutDuration = 0.4f;

    [Header("Status Text (optional)")]
    public TextMeshProUGUI statusText;
    public string connectingText = "Connecting...";
    public string noInternetText = "An internet connection is required to start playing.";

    void Awake()
    {
        IsBlocking = !PlayerPrefs.HasKey(HasSetNicknameKey);

        if (loadingScreen != null) loadingScreen.SetActive(true);
        if (loadingCanvasGroup != null)
        {
            loadingCanvasGroup.alpha = 1f;
            loadingCanvasGroup.blocksRaycasts = true;
            loadingCanvasGroup.interactable = true;
        }
        if (statusText != null) statusText.text = IsBlocking ? connectingText : "";
    }

    IEnumerator Start()
    {
        if (IsBlocking)
        {
            // LeaderboardManager keeps retrying sign-in on its own, so this
            // just waits — the moment the player connects, it goes through.
            while (LeaderboardManager.Instance == null || !LeaderboardManager.Instance.IsReady)
            {
                if (statusText != null)
                {
                    bool offline = Application.internetReachability == NetworkReachability.NotReachable;
                    statusText.text = offline ? noInternetText : connectingText;
                }
                yield return new WaitForSecondsRealtime(0.25f);
            }

            IsBlocking = false;
        }

        yield return FadeOut();
    }

    IEnumerator FadeOut()
    {
        if (loadingCanvasGroup != null)
        {
            float start = loadingCanvasGroup.alpha;
            float elapsed = 0f;
            while (elapsed < fadeOutDuration)
            {
                elapsed += Time.unscaledDeltaTime;
                loadingCanvasGroup.alpha = Mathf.Lerp(start, 0f, Mathf.Clamp01(elapsed / fadeOutDuration));
                yield return null;
            }
            loadingCanvasGroup.alpha = 0f;
            loadingCanvasGroup.blocksRaycasts = false;
            loadingCanvasGroup.interactable = false;
        }

        if (loadingScreen != null) loadingScreen.SetActive(false);
    }
}
