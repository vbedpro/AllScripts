using UnityEngine;
using UnityEngine.Networking;
using System.Collections;

// Fetches this device's approximate location (country + lat/long) via
// ipwho.is, ONCE per install — cached permanently in PlayerPrefs, never
// re-queried on later sessions. If the player later travels, we don't
// care — this is a deliberate one-time snapshot, not live tracking.
//
// ipwho.is requires no signup/API key, free tier is 1,000 requests/day
// per client IP. (ipapi.co was the original plan, but their free tier
// has since tightened to require registration — ipwho.is uses identical
// JSON field names, so this was a one-line swap.)
//
// If an attempt fails because of the NETWORK (e.g. the player launched
// offline and connected later), it keeps retrying during this session
// every retryIntervalSeconds until it succeeds — previously it only tried
// once at launch, so a player who connected afterward played their whole
// first session with no country flag and a globe dot sitting at lat/long
// 0,0. If ipwho.is itself answers but says success=false (IP it can't
// locate), it stops retrying for this session — asking again won't change
// the answer — and tries again next launch.
public class LocationService : MonoBehaviour
{
    public static LocationService Instance;

    private const string HasLocationKey = "RabbitUniverse_HasLocation";
    private const string CountryCodeKey = "RabbitUniverse_CountryCode";
    private const string LatitudeKey = "RabbitUniverse_Latitude";
    private const string LongitudeKey = "RabbitUniverse_Longitude";

    [Tooltip("Seconds between retries after a network failure. Only counts while the device actually has a connection.")]
    public float retryIntervalSeconds = 15f;

    public string CountryCode { get; private set; } = "";
    public float Latitude { get; private set; } = 0f;
    public float Longitude { get; private set; } = 0f;

    // True once the first attempt has finished (successfully or not) —
    // LeaderboardManager reads the fields above only once this is true.
    // A later successful retry simply updates the fields; the next score
    // submit picks them up automatically.
    public bool IsReady { get; private set; } = false;

    // True only once real data is actually known (cached or fetched).
    public bool HasLocation { get; private set; } = false;

    [System.Serializable]
    private class IpWhoResponse
    {
        public bool success;
        public string country_code;
        public float latitude;
        public float longitude;
    }

    private enum FetchResult { Success, NetworkFailure, GaveUp }

    void Awake()
    {
        if (Instance == null) Instance = this;
        else { Destroy(gameObject); return; }
    }

    void Start()
    {
        if (PlayerPrefs.HasKey(HasLocationKey))
        {
            CountryCode = PlayerPrefs.GetString(CountryCodeKey, "");
            Latitude = PlayerPrefs.GetFloat(LatitudeKey, 0f);
            Longitude = PlayerPrefs.GetFloat(LongitudeKey, 0f);
            HasLocation = true;
            IsReady = true;
        }
        else
        {
            StartCoroutine(FetchUntilDone());
        }
    }

    IEnumerator FetchUntilDone()
    {
        while (true)
        {
            if (Application.internetReachability != NetworkReachability.NotReachable)
            {
                FetchResult result = FetchResult.NetworkFailure;
                yield return FetchLocation(r => result = r);
                IsReady = true;

                if (result != FetchResult.NetworkFailure) yield break; // got it, or ipwho.is can't place this IP — either way, done for this session
            }
            else
            {
                // Offline right now — mark "finished trying" so nothing
                // waits on us, then keep checking until a connection shows up.
                IsReady = true;
            }

            yield return new WaitForSecondsRealtime(retryIntervalSeconds);
        }
    }

    IEnumerator FetchLocation(System.Action<FetchResult> onDone)
    {
        using (UnityWebRequest req = UnityWebRequest.Get("https://ipwho.is/"))
        {
            yield return req.SendWebRequest();

            if (req.result != UnityWebRequest.Result.Success)
            {
                Debug.LogWarning("LocationService: ipwho.is request failed (will retry) — " + req.error);
                onDone(FetchResult.NetworkFailure);
                yield break;
            }

            try
            {
                IpWhoResponse response = JsonUtility.FromJson<IpWhoResponse>(req.downloadHandler.text);
                if (response == null || !response.success)
                {
                    Debug.LogWarning("LocationService: ipwho.is returned success=false for this IP — will try again next launch.");
                    onDone(FetchResult.GaveUp);
                    yield break;
                }

                CountryCode = response.country_code ?? "";
                Latitude = response.latitude;
                Longitude = response.longitude;
                HasLocation = true;

                PlayerPrefs.SetInt(HasLocationKey, 1);
                PlayerPrefs.SetString(CountryCodeKey, CountryCode);
                PlayerPrefs.SetFloat(LatitudeKey, Latitude);
                PlayerPrefs.SetFloat(LongitudeKey, Longitude);
                PlayerPrefs.Save();

                onDone(FetchResult.Success);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("LocationService: failed to parse ipwho.is response — " + e.Message);
                onDone(FetchResult.GaveUp);
            }
        }
    }
}
