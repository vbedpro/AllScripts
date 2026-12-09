using UnityEngine;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Firebase.Auth;
using Firebase.Functions;

// In-app account deletion (Apple guideline 5.1.1(v)).
//
// Flow (started from Settings → "Delete Account"):
//   1. Confirmation popup (red "Delete" button, tap outside to cancel).
//   2. Server (deleteAccount Cloud Function): leaves their guild (even
//      mid-contest), deletes their player docs, leaderboard entry and
//      Firebase Auth user.
//   3. Deletes their Unity Authentication account.
//   4. Wipes ALL local data (PlayerPrefs). DataResetGate sees the missing
//      data epoch on the next launch and starts the game as a brand-new
//      player, with a fresh sign-in.
//   5. Shows a final "Account deleted — close and reopen the game" screen
//      that blocks everything. (iOS doesn't let apps restart or close
//      themselves; on Android a "Close game" button is offered.)
//
// If the server step fails (no internet etc.), NOTHING is deleted locally
// and the player can simply try again.
public static class AccountDeletion
{
    public static bool IsDeleted { get; private set; }
    private static bool running;

    public static void AskToDelete()
    {
        if (running || IsDeleted) return;

        SimplePopup.Show(
            "Delete your account?",
            "This permanently deletes your progress, your leaderboard entry and your guild membership. This can't be undone.",
            "Delete",
            SimplePopup.Red,
            () => { _ = RunAsync(); });
    }

    static async Task RunAsync()
    {
        if (running) return;

        // No internet → same behaviour as opening the leaderboard offline:
        // blocked, and the "please connect to internet" message fades in.
        // The confirm popup closes first so the message isn't hidden under it.
        if (!NetworkStatusManager.HasInternet)
        {
            SimplePopup.Close();
            NetworkStatusManager.RequireInternetOrShowMessage();
            return;
        }

        // Online, but sign-in hasn't finished yet (e.g. connection just came back).
        if (LeaderboardManager.Instance == null ||
            !LeaderboardManager.Instance.IsReady ||
            !LeaderboardManager.Instance.IsFirebaseReady)
        {
            SimplePopup.Show("Still connecting…", "Please wait a few seconds and try again.", "OK", SimplePopup.Red, SimplePopup.Close);
            return;
        }

        running = true;
        SimplePopup.Show("Deleting account…", "Please wait.", null, Color.clear, null, dismissable: false);

        // 1. Server side — must succeed before anything local is touched.
        try
        {
            await FirebaseFunctions.DefaultInstance.GetHttpsCallable("deleteAccount")
                .CallAsync(new Dictionary<string, object>());
        }
        catch (Exception e)
        {
            Debug.LogWarning($"AccountDeletion: server delete failed — {e.Message}");
            running = false;
            SimplePopup.Show("Couldn't delete account", "Something went wrong. Check your connection and try again.", "OK", SimplePopup.Red, SimplePopup.Close);
            return;
        }

        // 2. Unity Authentication account. If this one fails, the server
        //    data is already gone and the local wipe below still makes the
        //    next launch sign in as a new player — so carry on.
        try
        {
            if (AuthenticationService.Instance.IsSignedIn)
                await AuthenticationService.Instance.DeleteAccountAsync();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"AccountDeletion: UGS account delete failed — {e.Message}");
        }

        try { FirebaseAuth.DefaultInstance.SignOut(); } catch { }

        // 3. Local wipe. Everything else (save, nickname flag, guild state,
        //    data epoch...) lives in PlayerPrefs too. With the nickname flag
        //    gone, LeaderboardManager can no longer re-submit a score.
        PlayerPrefs.DeleteAll();
        PlayerPrefs.Save();
        PlayerBlockList.ClearCache();

        IsDeleted = true;
        running = false;

        // 4. Final screen — blocks the whole game.
        bool canQuit = Application.platform == RuntimePlatform.Android;
        SimplePopup.Show(
            "Account deleted",
            canQuit
                ? "Your account and data have been deleted."
                : "Your account and data have been deleted. Please close and reopen the game to start fresh.",
            canQuit ? "Close game" : null,
            SimplePopup.Red,
            Application.Quit,
            dismissable: false);
    }
}
