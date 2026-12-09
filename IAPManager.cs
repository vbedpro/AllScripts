using UnityEngine;
using UnityEngine.Purchasing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

// Handles the 3 real-money carrot purchases, written against Unity IAP
// v5's new API (StoreController/UnityIAPServices — NOT the old
// IStoreListener/ProcessPurchase pattern from IAP v4 and earlier, which
// this project's installed version, 5.4.2, has fully replaced).
//
// Wire your 3 shop buttons to call BuyCarrots1000() / BuyCarrots5000() /
// BuyCarrots15000() directly — these product IDs must EXACTLY match what
// you set as the uSKU on the Unity Dashboard Catalog.
//
// Self-healing: if connecting to the store or fetching products fails
// (e.g. the game was launched offline), or the store disconnects later,
// a watchdog loop keeps retrying with a growing delay (10s, 20s, 40s...
// up to 5 min), and retries immediately when the internet comes back or
// the app returns from the background. Before this, one failure left the
// shop dead until the next app launch.
public class IAPManager : MonoBehaviour
{
    public static IAPManager Instance { get; private set; }

    public const string Product1000 = "carrots_2000";
    public const string Product5000 = "carrots_10000";
    public const string Product15000 = "carrots_30000";

    // How many carrots each product grants. Kept here (not on the store
    // side) since Unity IAP only knows about price/ID, not what the
    // product actually gives the player in-game.
    private static readonly Dictionary<string, long> carrotAmounts = new Dictionary<string, long>
    {
        { Product1000, 2000 },
        { Product5000, 10000 },
        { Product15000, 30000 },
    };

    [Header("Retry")]
    [Tooltip("Delay before the first retry after a failure. Doubles after each failure in a row.")]
    public float firstRetryDelay = 10f;
    [Tooltip("Longest wait between retries.")]
    public float maxRetryDelay = 300f;
    [Tooltip("If the store hasn't answered a connect or product fetch after this many seconds, try again.")]
    public float fetchTimeout = 60f;

    private StoreController storeController;
    private bool isInitialized = false;   // products fetched → purchases possible
    private bool isConnected = false;
    private bool isBusy = false;          // a connect or product fetch is in progress
    private float busySince;
    private bool disconnectedDuringConnect = false;
    private int consecutiveFailures = 0;
    private float nextAttemptTime = 0f;

    private static readonly List<ProductDefinition> productsToFetch = new List<ProductDefinition>
    {
        new ProductDefinition(Product1000, ProductType.Consumable),
        new ProductDefinition(Product5000, ProductType.Consumable),
        new ProductDefinition(Product15000, ProductType.Consumable),
    };

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
    }

    void OnEnable()
    {
        NetworkStatusManager.OnInternetStatusChanged += OnInternetStatusChanged;
    }

    void OnDisable()
    {
        NetworkStatusManager.OnInternetStatusChanged -= OnInternetStatusChanged;
    }

    void Start()
    {
        storeController = UnityIAPServices.StoreController();

        // Every callback attached ONCE, up front, before Connect() — per
        // Unity's v5 migration guide (and so retries below never attach
        // a second copy of any handler).
        storeController.OnPurchasePending += OnPurchasePending;
        storeController.OnPurchaseFailed += OnPurchaseFailed;
        storeController.OnPurchaseDeferred += OnPurchaseDeferred;
        storeController.OnStoreConnected += OnStoreConnected;
        storeController.OnStoreDisconnected += OnStoreDisconnected;
        storeController.OnPurchaseConfirmed += OnPurchaseConfirmed;
        storeController.OnProductsFetched += OnProductsFetched;
        storeController.OnProductsFetchFailed += OnProductsFetchFailed;
        storeController.OnPurchasesFetched += OnPurchasesFetched;
        storeController.OnPurchasesFetchFailed += OnPurchasesFetchFailed;

        StartCoroutine(StoreWatchdog());
    }

    // Runs for the whole session: whenever the shop isn't usable and
    // nothing is in progress, try again (respecting the retry delay).
    IEnumerator StoreWatchdog()
    {
        var wait = new WaitForSecondsRealtime(1f);
        while (true)
        {
            // A connect or product fetch that never answered → give up on it.
            if (isBusy && Time.realtimeSinceStartup - busySince > fetchTimeout)
            {
                Debug.LogWarning("IAPManager: Store connect/fetch timed out.");
                isBusy = false;
                ScheduleRetry();
            }

            if (!isInitialized && !isBusy
                && Time.realtimeSinceStartup >= nextAttemptTime
                && NetworkStatusManager.HasInternet)
            {
                _ = ConnectAndFetchAsync();
            }

            yield return wait;
        }
    }

    async Task ConnectAndFetchAsync()
    {
        isBusy = true;
        busySince = Time.realtimeSinceStartup;

        if (!isConnected)
        {
            disconnectedDuringConnect = false;
            try
            {
                await storeController.Connect();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"IAPManager: Connect failed — {e.Message}");
                isBusy = false;
                ScheduleRetry();
                return;
            }

            if (disconnectedDuringConnect)
            {
                // OnStoreDisconnected already scheduled the retry.
                isBusy = false;
                return;
            }

            isConnected = true;
        }

        // Answer arrives in OnProductsFetched / OnProductsFetchFailed,
        // which clear isBusy.
        busySince = Time.realtimeSinceStartup;
        storeController.FetchProducts(productsToFetch);
    }

    void ScheduleRetry()
    {
        consecutiveFailures++;
        float delay = Mathf.Min(maxRetryDelay, firstRetryDelay * Mathf.Pow(2f, consecutiveFailures - 1));
        nextAttemptTime = Time.realtimeSinceStartup + delay;
    }

    // Internet back → retry right away instead of waiting out the delay.
    void OnInternetStatusChanged(bool hasInternet)
    {
        if (!hasInternet) return;
        consecutiveFailures = 0;
        nextAttemptTime = 0f;
    }

    // Back from background → same idea.
    void OnApplicationPause(bool paused)
    {
        if (paused) return;
        consecutiveFailures = 0;
        nextAttemptTime = 0f;
    }

    void OnStoreConnected()
    {
        isConnected = true;
    }

    // Lost the store (or never reached it) → shop unusable until the
    // watchdog reconnects and re-fetches products.
    void OnStoreDisconnected(StoreConnectionFailureDescription description)
    {
        Debug.LogWarning($"IAPManager: OnStoreDisconnected fired — {description}");
        disconnectedDuringConnect = true;
        isConnected = false;
        isInitialized = false;
        isBusy = false;
        ScheduleRetry();
    }

    void OnProductsFetched(List<Product> products)
    {
        isInitialized = true;
        isBusy = false;
        consecutiveFailures = 0;

        // Matches Unity's own v5 example: FetchPurchases() should be
        // called right after products are fetched — this appears to be
        // part of what actually arms the purchase-pending pipeline,
        // rather than just being for restoring old purchases.
        storeController.FetchPurchases();
    }

    void OnPurchasesFetched(Orders orders)
    {
    }

    void OnPurchasesFetchFailed(PurchasesFetchFailureDescription failure)
    {
        Debug.LogWarning($"IAPManager: OnPurchasesFetchFailed — {failure}");
    }

    void OnProductsFetchFailed(ProductFetchFailed failure)
    {
        Debug.LogWarning($"IAPManager: OnProductsFetchFailed — {failure}");
        isBusy = false;
        ScheduleRetry();
    }

    public bool IsReady() => isInitialized;

    // Wire these directly to your 3 buy buttons' OnClick().
    public void BuyCarrots1000() => BuyProduct(Product1000);
    public void BuyCarrots5000() => BuyProduct(Product5000);
    public void BuyCarrots15000() => BuyProduct(Product15000);

    void BuyProduct(string productId)
    {
        if (!NetworkStatusManager.RequireInternetOrShowMessage())
        {
            return;
        }

        if (!isInitialized)
        {
            Debug.LogWarning("IAPManager: Store not ready yet — retrying now.");
            // Skip any remaining retry delay so it's ready ASAP.
            consecutiveFailures = 0;
            nextAttemptTime = 0f;
            return;
        }

        storeController.PurchaseProduct(productId);
    }

    // Called for every new purchase (fake-store test purchases included).
    // NOTE: order.CartOrdered.Items() is the documented v5 pattern for
    // reading which product(s) were purchased — if your exact installed
    // sub-version renamed this, Unity's compiler error will point at the
    // exact correct name; send it my way and I'll adjust this one line.
    void OnPurchasePending(PendingOrder order)
    {
        foreach (CartItem item in order.CartOrdered.Items())
        {
            string productId = item.Product.definition.id;

            if (carrotAmounts.TryGetValue(productId, out long amount))
            {
                GameManager.Instance?.AddCarrots(amount);
                AudioManager.Instance?.PlayBoostBought(); // reuse existing purchase sound for now
            }
            else
            {
                Debug.LogWarning($"IAPManager: Unknown product '{productId}' — no carrots granted.");
            }
        }

        // Confirms the purchase with the store — REQUIRED, without this
        // the transaction stays pending forever and the store considers
        // it unresolved.
        storeController.ConfirmPurchase(order);
    }

    void OnPurchaseFailed(FailedOrder order)
    {
        Debug.LogWarning($"IAPManager: OnPurchaseFailed fired — {order.FailureReason}: {order.Details}");
    }

    // Fires for purchases that need external approval before they can
    // complete — e.g. a parent approving an "Ask to Buy" request, or a
    // pending payment method. Rare on the Fake Store, but v5 requires
    // this handler to exist before Purchase()/PurchaseProduct() will
    // proceed at all, even for purchases that never actually defer.
    void OnPurchaseDeferred(DeferredOrder order)
    {
    }

    void OnPurchaseConfirmed(Order order)
    {
    }
}
