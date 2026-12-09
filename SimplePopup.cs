using UnityEngine;
using UnityEngine.UI;
using TMPro;
using System;

// Small code-built popup (no prefab or scene setup needed):
//   - a dimmed full-screen layer — tapping anywhere outside the box closes
//     the popup (unless it's a blocking popup)
//   - a white box with a title, an optional line of smaller text, and one
//     colored button.
// Lives on its own overlay Canvas with a very high sort order, so it always
// sits above every other panel.
//
// Font: uses TMP's default font unless SimplePopup.Font is set (the Settings
// panel sets it from its "Popup Font" Inspector slot).
public class SimplePopup : MonoBehaviour
{
    public static TMP_FontAsset Font;
    public static readonly Color Red = new Color32(0xE5, 0x2B, 0x2B, 0xFF);

    private static SimplePopup current;

    // Shows a popup. buttonLabel == null → no button. dismissable == false →
    // tapping outside does nothing (used while deleting / after deletion).
    public static SimplePopup Show(string title, string body, string buttonLabel, Color buttonColor, Action onButton, bool dismissable = true)
    {
        Close();

        GameObject root = new GameObject("SimplePopup");
        DontDestroyOnLoad(root);
        current = root.AddComponent<SimplePopup>();

        Canvas canvas = root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 32000;
        CanvasScaler scaler = root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1080, 1920);
        scaler.matchWidthOrHeight = 0.5f;
        root.AddComponent<GraphicRaycaster>();

        // Full-screen dim layer — also catches "tap anywhere else".
        GameObject dim = NewUI("Dim", root.transform);
        Stretch(dim.GetComponent<RectTransform>());
        Image dimImg = dim.AddComponent<Image>();
        dimImg.color = new Color(0f, 0f, 0f, 0.55f);
        if (dismissable)
        {
            Button dimBtn = dim.AddComponent<Button>();
            dimBtn.transition = Selectable.Transition.None;
            dimBtn.onClick.AddListener(Close);
        }

        // Box
        GameObject box = NewUI("Box", root.transform);
        RectTransform boxRt = box.GetComponent<RectTransform>();
        boxRt.anchorMin = boxRt.anchorMax = new Vector2(0.5f, 0.5f);
        boxRt.sizeDelta = new Vector2(860, 0);
        Image boxImg = box.AddComponent<Image>();
        boxImg.color = Color.white; // also blocks taps from reaching the dim layer
        VerticalLayoutGroup v = box.AddComponent<VerticalLayoutGroup>();
        v.padding = new RectOffset(60, 60, 60, 60);
        v.spacing = 36;
        v.childAlignment = TextAnchor.MiddleCenter;
        v.childControlWidth = true; v.childControlHeight = true;
        v.childForceExpandWidth = true; v.childForceExpandHeight = false;
        ContentSizeFitter fit = box.AddComponent<ContentSizeFitter>();
        fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        AddText(box.transform, title, 54, FontStyles.Bold);
        if (!string.IsNullOrEmpty(body)) AddText(box.transform, body, 36, FontStyles.Normal, new Color(0.3f, 0.3f, 0.3f));

        if (!string.IsNullOrEmpty(buttonLabel))
        {
            GameObject btn = NewUI("Button", box.transform);
            Image btnImg = btn.AddComponent<Image>();
            btnImg.color = buttonColor;
            LayoutElement le = btn.AddComponent<LayoutElement>();
            le.preferredHeight = 140;
            Button b = btn.AddComponent<Button>();
            b.targetGraphic = btnImg;
            b.onClick.AddListener(() => onButton?.Invoke());

            TextMeshProUGUI label = AddText(btn.transform, buttonLabel, 52, FontStyles.Bold, Color.white);
            Stretch(label.rectTransform);
        }

        return current;
    }

    public static void Close()
    {
        if (current != null) Destroy(current.gameObject);
        current = null;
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

    static TextMeshProUGUI AddText(Transform parent, string text, float size, FontStyles style, Color? color = null)
    {
        GameObject go = NewUI("Text", parent);
        TextMeshProUGUI t = go.AddComponent<TextMeshProUGUI>();
        if (Font != null) t.font = Font;
        t.text = text;
        t.fontSize = size;
        t.fontStyle = style;
        t.color = color ?? new Color(0.1f, 0.1f, 0.1f);
        t.alignment = TextAlignmentOptions.Center;
        t.textWrappingMode = TextWrappingModes.Normal;
        t.raycastTarget = false;
        return t;
    }
}
