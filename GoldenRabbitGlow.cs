using UnityEngine;

// Golden aura: a soft, glowing halo AROUND a golden rabbit (behind it,
// always facing the camera, gently pulsing). Added automatically by
// BarnSpawner — no scene setup, no texture or material asset needed: the
// halo texture is generated once in code and shared by every golden rabbit.
public class GoldenRabbitGlow : MonoBehaviour
{
    public Color auraColor = new Color(1f, 0.8f, 0.2f, 0.75f);
    [Tooltip("Halo diameter compared to the rabbit's size.")]
    public float sizeMultiplier = 2.2f;
    [Tooltip("How much the halo grows/shrinks while pulsing (0.15 = ±15%).")]
    public float pulseAmount = 0.15f;
    [Tooltip("Pulses per second.")]
    public float pulseSpeed = 1.2f;

    static Sprite sharedHaloSprite;

    Transform halo;
    SpriteRenderer haloRenderer;
    Renderer[] rabbitRenderers;
    Camera cam;
    float baseScale = 1f;
    float phase;

    void Start()
    {
        cam = Camera.main;
        rabbitRenderers = GetComponentsInChildren<Renderer>();
        phase = Random.Range(0f, Mathf.PI * 2f);

        GameObject go = new GameObject("GoldenAura");
        halo = go.transform;
        halo.SetParent(transform, false);

        haloRenderer = go.AddComponent<SpriteRenderer>();
        haloRenderer.sprite = GetHaloSprite();
        haloRenderer.color = auraColor;

        // Size the halo from the rabbit's actual visible size.
        Bounds b = GetRabbitBounds();
        float rabbitSize = Mathf.Max(b.size.x, b.size.y, b.size.z);
        if (rabbitSize <= 0f) rabbitSize = 1f;
        float worldDiameter = rabbitSize * sizeMultiplier;
        float parentScale = Mathf.Max(0.0001f, transform.lossyScale.x);
        baseScale = worldDiameter / parentScale; // sprite is 1 world unit wide at scale 1
    }

    void LateUpdate()
    {
        if (halo == null) return;
        if (cam == null) cam = Camera.main;

        Bounds b = GetRabbitBounds();
        Vector3 center = b.size != Vector3.zero ? b.center : transform.position;

        if (cam != null)
        {
            // Face the camera, and sit slightly BEHIND the rabbit (from the
            // camera's point of view) so it glows around it, not over it.
            halo.rotation = cam.transform.rotation;
            float pushBack = Mathf.Max(b.extents.x, b.extents.z, 0.1f);
            halo.position = center + cam.transform.forward * pushBack;
        }
        else
        {
            halo.position = center;
        }

        float pulse = 1f + Mathf.Sin(Time.time * pulseSpeed * Mathf.PI * 2f + phase) * pulseAmount;
        halo.localScale = Vector3.one * baseScale * pulse;

        Color c = auraColor;
        c.a = auraColor.a * Mathf.Lerp(0.75f, 1f, (pulse - (1f - pulseAmount)) / Mathf.Max(0.0001f, 2f * pulseAmount));
        haloRenderer.color = c;
    }

    Bounds GetRabbitBounds()
    {
        Bounds b = new Bounds(transform.position, Vector3.zero);
        bool any = false;
        if (rabbitRenderers == null) return b;
        foreach (Renderer r in rabbitRenderers)
        {
            if (r == null || r == haloRenderer || r is ParticleSystemRenderer) continue;
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        return b;
    }

    // Soft radial gradient: bright center fading smoothly to fully transparent.
    static Sprite GetHaloSprite()
    {
        if (sharedHaloSprite != null) return sharedHaloSprite;

        const int size = 128;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            name = "GoldenAuraTex"
        };

        var pixels = new Color32[size * size];
        float r = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - r) / r, dy = (y - r) / r;
                float d = Mathf.Sqrt(dx * dx + dy * dy);       // 0 center → 1 edge
                float a = Mathf.Clamp01(1f - d);
                a = a * a * (3f - 2f * a);                     // smooth falloff
                pixels[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
            }
        }
        tex.SetPixels32(pixels);
        tex.Apply(false, true);

        // pixelsPerUnit = size → the sprite is exactly 1 world unit wide.
        sharedHaloSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
        sharedHaloSprite.name = "GoldenAura";
        return sharedHaloSprite;
    }
}
