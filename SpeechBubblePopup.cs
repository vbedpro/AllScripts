using UnityEngine;
using UnityEngine.UI;
using TMPro;
using System;

// Small speech-bubble popup that points at a leaderboard row:
// white rounded box, black outline, a tail pointing at the tapped spot,
// a short text and one small colored button. Tapping anywhere else closes
// it. Built entirely in code (the bubble shape is drawn into a texture at
// runtime), so there's nothing to set up in the scene.
//
// Normally sits ABOVE the row with the tail pointing down; flips BELOW the
// row (tail pointing up) if there isn't enough room above.
public class SpeechBubblePopup : MonoBehaviour
{
    // Size in canvas units (reference resolution 1080x1920).
    const int W = 560, BoxH = 150, TailH = 44, TailHalfW = 26, Radius = 34, Outline = 6;
    const int H = BoxH + TailH;

    private static SpeechBubblePopup current;
    private static Sprite buttonSprite;
    private Texture2D bubbleTex;

    // anchorRow: the row tapped. tapScreenPos: where the finger touched
    // (the tail points at that X).
    public static void Show(RectTransform anchorRow, Vector2 tapScreenPos, string text, string buttonLabel, Color buttonColor, Action onConfirm)
    {
        Close();
        if (anchorRow == null) return;

        GameObject root = new GameObject("SpeechBubblePopup");
        DontDestroyOnLoad(root);
        current = root.AddComponent<SpeechBubblePopup>();

        Canvas canvas = root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 32000;
        CanvasScaler scaler = root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1080, 1920);
        scaler.matchWidthOrHeight = 0.5f;
        root.AddComponent<GraphicRaycaster>();
        RectTransform canvasRt = root.GetComponent<RectTransform>();

        // Invisible full-screen catcher: tap anywhere else → close.
        GameObject catcher = NewUI("TapOutside", root.transform);
        Stretch(catcher.GetComponent<RectTransform>());
        Image catchImg = catcher.AddComponent<Image>();
        catchImg.color = new Color(0f, 0f, 0f, 0f);
        Button catchBtn = catcher.AddComponent<Button>();
        catchBtn.transition = Selectable.Transition.None;
        catchBtn.onClick.AddListener(Close);

        // Force a layout pass so the canvas has its real size before we
        // convert screen points into it.
        Canvas.ForceUpdateCanvases();

        // ---- Where is the row on screen? ----
        Canvas rowCanvas = anchorRow.GetComponentInParent<Canvas>();
        Camera rowCam = (rowCanvas != null && rowCanvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
            ? rowCanvas.rootCanvas.worldCamera : null;
        Vector3[] corners = new Vector3[4];
        anchorRow.GetWorldCorners(corners); // 0 bottom-left, 1 top-left, 2 top-right, 3 bottom-right
        Vector2 rowTopScreen = RectTransformUtility.WorldToScreenPoint(rowCam, corners[1]);
        Vector2 rowBottomScreen = RectTransformUtility.WorldToScreenPoint(rowCam, corners[0]);

        RectTransformUtility.ScreenPointToLocalPointInRectangle(canvasRt, new Vector2(tapScreenPos.x, rowTopScreen.y), null, out Vector2 topLocal);
        RectTransformUtility.ScreenPointToLocalPointInRectangle(canvasRt, new Vector2(tapScreenPos.x, rowBottomScreen.y), null, out Vector2 bottomLocal);

        Rect cr = canvasRt.rect;
        const float margin = 20f;

        // Above the row unless that would leave the screen.
        bool below = topLocal.y + H + margin > cr.yMax;
        float tipY = below ? bottomLocal.y : topLocal.y;
        float tipX = topLocal.x;

        // Keep the box on screen; the tail slides to keep pointing at the tap.
        float left = Mathf.Clamp(tipX - W * 0.3f, cr.xMin + margin, cr.xMax - margin - W);
        float tailX = Mathf.Clamp(tipX - left, Radius + TailHalfW + 4, W - Radius - TailHalfW - 4);

        // ---- Bubble image ----
        current.bubbleTex = DrawBubbleTexture(tailX, below);
        Sprite bubbleSprite = Sprite.Create(current.bubbleTex, new Rect(0, 0, W, H), new Vector2(0f, 0f), 100f);

        GameObject bubble = NewUI("Bubble", root.transform);
        RectTransform brt = bubble.GetComponent<RectTransform>();
        brt.anchorMin = brt.anchorMax = new Vector2(0.5f, 0.5f);
        brt.pivot = new Vector2(0f, below ? 1f : 0f);
        brt.sizeDelta = new Vector2(W, H);
        brt.anchoredPosition = new Vector2(left, tipY);
        Image bimg = bubble.AddComponent<Image>();
        bimg.sprite = bubbleSprite;
        bimg.raycastTarget = true; // taps on the bubble itself don't close it

        // Content area = the box part (not the tail).
        float boxBottom = below ? 0f : TailH;
        float boxTop = below ? BoxH : H;

        // Text (left)
        GameObject txtGo = NewUI("Text", bubble.transform);
        RectTransform trt = txtGo.GetComponent<RectTransform>();
        trt.anchorMin = trt.anchorMax = trt.pivot = Vector2.zero;
        trt.anchoredPosition = new Vector2(30, boxBottom + 10);
        trt.sizeDelta = new Vector2(W - 30 - 190, (boxTop - boxBottom) - 20);
        TextMeshProUGUI t = txtGo.AddComponent<TextMeshProUGUI>();
        if (SimplePopup.Font != null) t.font = SimplePopup.Font;
        t.text = text;
        t.fontSize = 40;
        t.fontStyle = FontStyles.Bold;
        t.color = new Color(0.1f, 0.1f, 0.1f);
        t.alignment = TextAlignmentOptions.MidlineLeft;
        t.enableAutoSizing = true; t.fontSizeMin = 24; t.fontSizeMax = 40;
        t.raycastTarget = false;

        // Button (right)
        GameObject btnGo = NewUI("Button", bubble.transform);
        RectTransform rbt = btnGo.GetComponent<RectTransform>();
        rbt.anchorMin = rbt.anchorMax = rbt.pivot = Vector2.zero;
        rbt.sizeDelta = new Vector2(150, 96);
        rbt.anchoredPosition = new Vector2(W - 30 - 150, boxBottom + ((boxTop - boxBottom) - 96) / 2f);
        Image btnImg = btnGo.AddComponent<Image>();
        btnImg.sprite = GetButtonSprite();
        btnImg.type = Image.Type.Sliced;
        btnImg.color = buttonColor;
        Button b = btnGo.AddComponent<Button>();
        b.targetGraphic = btnImg;
        b.onClick.AddListener(() => onConfirm?.Invoke());

        GameObject lblGo = NewUI("Label", btnGo.transform);
        Stretch(lblGo.GetComponent<RectTransform>());
        TextMeshProUGUI lbl = lblGo.AddComponent<TextMeshProUGUI>();
        if (SimplePopup.Font != null) lbl.font = SimplePopup.Font;
        lbl.text = buttonLabel;
        lbl.fontSize = 42;
        lbl.fontStyle = FontStyles.Bold;
        lbl.color = Color.white;
        lbl.alignment = TextAlignmentOptions.Center;
        lbl.raycastTarget = false;
    }

    public static void Close()
    {
        if (current != null) Destroy(current.gameObject);
        current = null;
    }

    void OnDestroy()
    {
        if (bubbleTex != null) Destroy(bubbleTex);
    }

    // ---- Drawing ----

    // Signed distance to a rounded box centered at c with half-size hs.
    static float SdRoundBox(Vector2 p, Vector2 c, Vector2 hs, float r)
    {
        Vector2 q = new Vector2(Mathf.Abs(p.x - c.x), Mathf.Abs(p.y - c.y)) - hs + new Vector2(r, r);
        Vector2 qMax = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f));
        return qMax.magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - r;
    }

    // Signed distance to a triangle (Inigo Quilez's formula).
    static float SdTriangle(Vector2 p, Vector2 p0, Vector2 p1, Vector2 p2)
    {
        Vector2 e0 = p1 - p0, e1 = p2 - p1, e2 = p0 - p2;
        Vector2 v0 = p - p0, v1 = p - p1, v2 = p - p2;
        Vector2 pq0 = v0 - e0 * Mathf.Clamp01(Vector2.Dot(v0, e0) / Vector2.Dot(e0, e0));
        Vector2 pq1 = v1 - e1 * Mathf.Clamp01(Vector2.Dot(v1, e1) / Vector2.Dot(e1, e1));
        Vector2 pq2 = v2 - e2 * Mathf.Clamp01(Vector2.Dot(v2, e2) / Vector2.Dot(e2, e2));
        float s = Mathf.Sign(e0.x * e2.y - e0.y * e2.x);
        Vector2 d0 = new Vector2(Vector2.Dot(pq0, pq0), s * (v0.x * e0.y - v0.y * e0.x));
        Vector2 d1 = new Vector2(Vector2.Dot(pq1, pq1), s * (v1.x * e1.y - v1.y * e1.x));
        Vector2 d2 = new Vector2(Vector2.Dot(pq2, pq2), s * (v2.x * e2.y - v2.y * e2.x));
        Vector2 d = Vector2.Min(Vector2.Min(d0, d1), d2);
        return -Mathf.Sqrt(d.x) * Mathf.Sign(d.y);
    }

    static Texture2D DrawBubbleTexture(float tailX, bool tailOnTop)
    {
        Texture2D tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
        tex.wrapMode = TextureWrapMode.Clamp;
        Color32[] px = new Color32[W * H];

        float half = Outline * 0.5f;
        // Box (inset by half the outline so the outline stays inside the texture)
        float boxY0 = tailOnTop ? 0f : TailH;
        Vector2 boxC = new Vector2(W * 0.5f, boxY0 + BoxH * 0.5f);
        Vector2 boxHs = new Vector2(W * 0.5f - half - 1, BoxH * 0.5f - half - 1);

        // Tail: base overlaps into the box, tip at the texture edge.
        Vector2 tip, b0, b1;
        if (!tailOnTop)
        {
            tip = new Vector2(tailX - 6, half + 1);
            b0 = new Vector2(tailX - TailHalfW, TailH + Radius * 0.5f);
            b1 = new Vector2(tailX + TailHalfW, TailH + Radius * 0.5f);
        }
        else
        {
            tip = new Vector2(tailX - 6, H - half - 1);
            b0 = new Vector2(tailX + TailHalfW, BoxH - Radius * 0.5f);
            b1 = new Vector2(tailX - TailHalfW, BoxH - Radius * 0.5f);
        }

        Color32 white = new Color32(255, 255, 255, 255);
        Color32 black = new Color32(20, 20, 20, 255);

        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                float d = Mathf.Min(SdRoundBox(p, boxC, boxHs, Radius), SdTriangle(p, tip, b0, b1));
                // d < -half: fill, -half..+half: outline, > +half: outside
                float alpha = Mathf.Clamp01(half + 0.5f - d);
                float inner = Mathf.Clamp01(-half + 0.5f - d); // 1 = white fill, 0 = outline
                Color32 c = Color32.Lerp(black, white, inner);
                c.a = (byte)(alpha * 255f);
                px[y * W + x] = c;
            }
        }

        tex.SetPixels32(px);
        tex.Apply(false, true);
        return tex;
    }

    // White rounded rectangle (tinted by Image.color) for the button.
    static Sprite GetButtonSprite()
    {
        if (buttonSprite != null) return buttonSprite;
        const int S = 64, R = 22;
        Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
        tex.wrapMode = TextureWrapMode.Clamp;
        Color32[] px = new Color32[S * S];
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = SdRoundBox(new Vector2(x + 0.5f, y + 0.5f), new Vector2(S * 0.5f, S * 0.5f), new Vector2(S * 0.5f - 1, S * 0.5f - 1), R);
                px[y * S + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(0.5f - d) * 255f));
            }
        tex.SetPixels32(px);
        tex.Apply(false, true);
        buttonSprite = Sprite.Create(tex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(R + 2, R + 2, R + 2, R + 2));
        return buttonSprite;
    }

    static GameObject NewUI(string name, Transform parent)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
    }
}
