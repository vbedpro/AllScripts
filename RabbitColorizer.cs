using UnityEngine;
using System.Collections.Generic;

// Gives a spawned rabbit a random color by swapping its materials for
// tinted copies. Copies are made ONCE per (material, color) and shared by
// every rabbit of that color — no per-rabbit material leaks, and URP's
// SRP Batcher keeps batching them.
//
// No scene setup needed — BarnSpawner calls ApplyRandom right after
// spawning a rabbit.
public static class RabbitColorizer
{
    static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"); // URP Lit / Simple Lit
    static readonly int ColorId = Shader.PropertyToID("_Color");         // Built-in / legacy shaders

    static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

    static readonly Dictionary<(Material, Color, bool), Material> cache = new Dictionary<(Material, Color, bool), Material>();

    // keepOriginal = the prefab's own color counts as one of the options.
    public static void ApplyRandom(GameObject rabbit, bool keepOriginal, Color[] tints)
    {
        if (rabbit == null) return;
        int tintCount = tints != null ? tints.Length : 0;
        int options = tintCount + (keepOriginal ? 1 : 0);
        if (options <= 0) return;

        int pick = Random.Range(0, options);
        if (keepOriginal)
        {
            if (pick == 0) return; // original color — nothing to do
            pick--;
        }
        Apply(rabbit, tints[pick]);
    }

    // emissive = also turn on the material's Emission so GoldenRabbitGlow
    // can make it glow.
    public static void Apply(GameObject rabbit, Color tint, bool emissive = false)
    {
        foreach (Renderer r in rabbit.GetComponentsInChildren<Renderer>(true))
        {
            if (r is ParticleSystemRenderer) continue; // leave any particle effects alone

            Material[] mats = r.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                mats[i] = GetTinted(mats[i], tint, emissive);
                changed = true;
            }
            if (changed) r.sharedMaterials = mats;
        }
    }

    // Swaps EVERY material on the rabbit for one ready-made material (used
    // for the golden rabbit when a Golden Material is assigned).
    public static void ReplaceMaterials(GameObject rabbit, Material material)
    {
        if (rabbit == null || material == null) return;
        foreach (Renderer r in rabbit.GetComponentsInChildren<Renderer>(true))
        {
            if (r is ParticleSystemRenderer) continue;
            Material[] mats = r.sharedMaterials;
            for (int i = 0; i < mats.Length; i++) mats[i] = material;
            r.sharedMaterials = mats;
        }
    }

    static Material GetTinted(Material original, Color tint, bool emissive)
    {
        var key = (original, tint, emissive);
        if (cache.TryGetValue(key, out Material m) && m != null) return m;

        m = new Material(original) { name = original.name + (emissive ? "_Glow" : "_Tint") };
        if (m.HasProperty(BaseColorId)) m.SetColor(BaseColorId, tint);
        if (m.HasProperty(ColorId)) m.SetColor(ColorId, tint);
        if (emissive && m.HasProperty(EmissionColorId))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor(EmissionColorId, tint);
        }
        cache[key] = m;
        return m;
    }
}
