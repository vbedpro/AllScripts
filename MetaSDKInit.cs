// MetaSDKInit.cs — Rabbit Universe
// Starts the Meta (Facebook) SDK on Android so Meta can see installs and app opens.
// Setup: create an empty GameObject named "MetaSDK" in your FIRST scene (loading scene)
// and add this script to it. It survives scene changes on its own.
// iOS and the Editor ignore it completely.

using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using Facebook.Unity;
#endif

public class MetaSDKInit : MonoBehaviour
{
    private static MetaSDKInit instance;

    private void Awake()
    {
        if (instance != null) { Destroy(gameObject); return; }
        instance = this;
        DontDestroyOnLoad(gameObject);

#if UNITY_ANDROID && !UNITY_EDITOR
        if (FB.IsInitialized)
            FB.ActivateApp();
        else
            FB.Init(OnInitComplete);
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private void OnInitComplete()
    {
        if (FB.IsInitialized)
        {
            FB.ActivateApp();
            Debug.Log("[MetaSDK] Initialized");
        }
        else
        {
            Debug.LogWarning("[MetaSDK] Failed to initialize");
        }
    }

    private void OnApplicationPause(bool paused)
    {
        // Each time the player comes back to the game counts as an app open
        if (!paused && FB.IsInitialized)
            FB.ActivateApp();
    }
#endif
}
