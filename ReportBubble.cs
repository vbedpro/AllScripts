using UnityEngine;
using UnityEngine.UI;
using System;
using System.Collections;

// Put this on the ROOT of your Report & Block speech-bubble prefab.
//
// Inspector:
//   - Ok Button: the OK button inside the bubble.
//   - Tail Tip:  the empty GameObject placed exactly at the tip of the tail.
//                The bubble is moved so THIS point lands on the tapped row
//                (top edge of the row, at the X where the finger touched).
//
// LeaderboardUI spawns the prefab (once) and calls Show(). Tapping anywhere
// outside the bubble closes it — an invisible full-screen catcher is created
// automatically behind the bubble, nothing to set up for that.
public class ReportBubble : MonoBehaviour
{
    [Tooltip("The OK button inside the bubble.")]
    public Button okButton;
    [Tooltip("Empty GameObject placed exactly at the tip of the tail.")]
    public RectTransform tailTip;
    [Tooltip("Minimum gap (canvas units) kept between the bubble and the screen edges.")]
    public float screenMargin = 16f;
    [Tooltip("Quick fade-in when the bubble appears. 0 = instant.")]
    public float fadeInSeconds = 0.1f;

    [Header("Calibration (canvas units) — tweak live in Play mode while the bubble is open")]
    [Range(-300f, 300f)] public float offsetX = 0f;
    [Range(-300f, 300f)] public float offsetY = 0f;

    // Remembered so the bubble can re-place itself live while you drag the sliders.
    private RectTransform lastRow;
    private Vector2 lastTap;
    private float appliedOffsetX, appliedOffsetY;

    private Action onOk;
    private Button tapOutside;
    private CanvasGroup group;
    private Coroutine fadeCoroutine;

    void Awake()
    {
        group = GetComponent<CanvasGroup>();
        if (group == null) group = gameObject.AddComponent<CanvasGroup>();
        if (okButton != null) okButton.onClick.AddListener(OnOkPressed);
    }

    // row: the tapped leaderboard row. tapScreenPos: where the finger touched.
    // onConfirm: what OK does (block + report).
    public void Show(RectTransform row, Vector2 tapScreenPos, Action onConfirm)
    {
        if (row == null) return;
        onOk = onConfirm;

        EnsureTapOutsideCatcher();
        tapOutside.gameObject.SetActive(true);
        tapOutside.transform.SetAsLastSibling();
        gameObject.SetActive(true);
        transform.SetAsLastSibling(); // bubble above the catcher

        lastRow = row;
        lastTap = tapScreenPos;
        Reposition();

        if (fadeCoroutine != null) StopCoroutine(fadeCoroutine);
        if (fadeInSeconds > 0f) fadeCoroutine = StartCoroutine(FadeIn());
        else group.alpha = 1f;
    }

    public void Hide()
    {
        onOk = null;
        if (tapOutside != null) tapOutside.gameObject.SetActive(false);
        gameObject.SetActive(false);
    }

    void OnOkPressed()
    {
        Action action = onOk;
        Hide();
        action?.Invoke();
    }

    // ---- Positioning ----

    void Reposition()
    {
        if (lastRow == null) return;
        Canvas.ForceUpdateCanvases(); // make sure sizes/positions are current
        PlaceTipOnRow(lastRow, lastTap);
        ApplyOffset();
        KeepOnScreen();
        appliedOffsetX = offsetX;
        appliedOffsetY = offsetY;
    }

    // Calibration nudge, in canvas units (same units as RectTransform values).
    void ApplyOffset()
    {
        if (offsetX == 0f && offsetY == 0f) return;
        Canvas c = GetComponentInParent<Canvas>();
        Transform canvasRoot = c != null ? c.rootCanvas.transform : transform.parent;
        transform.position += canvasRoot.TransformVector(new Vector3(offsetX, offsetY, 0f));
    }

    // Live calibration: moving the sliders while the bubble is open re-places it.
    void Update()
    {
        if (!Mathf.Approximately(offsetX, appliedOffsetX) || !Mathf.Approximately(offsetY, appliedOffsetY))
            Reposition();
    }

    static Camera CanvasCamera(Transform t)
    {
        Canvas c = t.GetComponentInParent<Canvas>();
        if (c == null) return null;
        c = c.rootCanvas;
        return c.renderMode == RenderMode.ScreenSpaceOverlay ? null : c.worldCamera;
    }

    // Centers the bubble over the row: the tail tip (or the bubble's bottom
    // edge if no tail tip is assigned) goes on the middle of the row's top
    // edge. Done directly in world space — the bubble is spawned on the
    // same Canvas as the rows, so no screen/camera conversion is needed.
    void PlaceTipOnRow(RectTransform row, Vector2 tapScreenPos)
    {
        Vector3[] rc = new Vector3[4];
        row.GetWorldCorners(rc); // 0 bottom-left, 1 top-left, 2 top-right, 3 bottom-right
        Vector3 rowTopCenter = (rc[1] + rc[2]) * 0.5f;

        Vector3 anchor;
        if (tailTip != null)
        {
            anchor = tailTip.position;
        }
        else
        {
            Vector3[] bc = new Vector3[4];
            ((RectTransform)transform).GetWorldCorners(bc);
            anchor = (bc[0] + bc[3]) * 0.5f; // bottom-center of the bubble
        }

        transform.position += rowTopCenter - anchor;
    }

    // Slides the bubble back inside the screen if it pokes out of an edge
    // (e.g. tapping near the far left/right of a row).
    void KeepOnScreen()
    {
        RectTransform rt = transform as RectTransform;
        RectTransform parent = transform.parent as RectTransform;
        if (rt == null || parent == null) return;

        Camera cam = CanvasCamera(transform);
        Canvas canvas = GetComponentInParent<Canvas>();
        float marginPx = screenMargin * (canvas != null ? canvas.rootCanvas.scaleFactor : 1f);

        Vector3[] c = new Vector3[4];
        rt.GetWorldCorners(c);
        Vector2 min = RectTransformUtility.WorldToScreenPoint(cam, c[0]);
        Vector2 max = RectTransformUtility.WorldToScreenPoint(cam, c[2]);

        Vector2 shift = Vector2.zero;
        if (min.x < marginPx) shift.x = marginPx - min.x;
        else if (max.x > Screen.width - marginPx) shift.x = (Screen.width - marginPx) - max.x;
        if (max.y > Screen.height - marginPx) shift.y = (Screen.height - marginPx) - max.y;
        if (shift == Vector2.zero) return;

        if (RectTransformUtility.ScreenPointToWorldPointInRectangle(parent, min, cam, out Vector3 a) &&
            RectTransformUtility.ScreenPointToWorldPointInRectangle(parent, min + shift, cam, out Vector3 b))
            transform.position += b - a;
    }

    // ---- Tap outside to close ----

    void EnsureTapOutsideCatcher()
    {
        if (tapOutside != null) return;

        GameObject go = new GameObject("ReportBubble_TapOutside", typeof(RectTransform));
        go.transform.SetParent(transform.parent, false);
        RectTransform rt = (RectTransform)go.transform;
        // Far bigger than the parent so it covers the whole screen even if
        // the parent is a smaller panel.
        rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(-5000f, -5000f);
        rt.offsetMax = new Vector2(5000f, 5000f);

        Image img = go.AddComponent<Image>();
        img.color = new Color(0f, 0f, 0f, 0f); // invisible, still catches taps
        tapOutside = go.AddComponent<Button>();
        tapOutside.transition = Selectable.Transition.None;
        tapOutside.onClick.AddListener(Hide);
    }

    void OnDestroy()
    {
        if (tapOutside != null) Destroy(tapOutside.gameObject);
    }

    IEnumerator FadeIn()
    {
        group.alpha = 0f;
        float t = 0f;
        while (t < fadeInSeconds)
        {
            t += Time.unscaledDeltaTime;
            group.alpha = Mathf.Clamp01(t / fadeInSeconds);
            yield return null;
        }
        group.alpha = 1f;
        fadeCoroutine = null;
    }
}
