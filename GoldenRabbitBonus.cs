using UnityEngine;
using System.Collections.Generic;

// Picks and grants ONE random bonus when a golden rabbit enters its hut.
// No scene setup — RabbitMover calls Grant() directly.
//
// Bonus pool (equal chance among whichever are currently possible):
//   - +1 golden carrot ............ always possible
//   - -3s on the CURRENT truck cooldown ... only while the truck is on cooldown
//   - +1% breeding rate (this planet) ..... only once this planet has at
//                                           least one breeding-rate shop upgrade
// Breeding bonus is per-planet and wiped by BigBang (see UpgradeManager /
// PlanetManager). Carrots are global, as always.
public static class GoldenRabbitBonus
{
    const long CarrotAmount = 1;
    const float TruckSecondsOff = 3f;
    const float BreedingPercent = 1f;

    enum Bonus { Carrot, Truck, Breeding }

    // Relative chances (set from BarnSpawner's Inspector). Only bonuses
    // that are currently possible take part in the draw.
    public static float CarrotWeight = 1f;
    public static float TruckWeight = 1f;
    public static float BreedingWeight = 1f;

    public static void Grant(Vector3 hutWorldPos)
    {
        GameManager gm = GameManager.Instance;
        if (gm == null) return;

        var pool = new List<Bonus> { Bonus.Carrot };

        float truckRemaining = gm.GetTruckTimeRemaining();
        if (!gm.truckAvailable && truckRemaining > 0f)
            pool.Add(Bonus.Truck);

        if (UpgradeManager.Instance != null && UpgradeManager.Instance.HasAnyReproductionUpgrade())
            pool.Add(Bonus.Breeding);

        Bonus pick = PickWeighted(pool);
        Vector3 popupPos = hutWorldPos + Vector3.up * 1.5f;

        switch (pick)
        {
            case Bonus.Carrot:
                gm.AddCarrots(CarrotAmount);
                FloatingIconManager.Instance?.ShowCarrotGain(popupPos, CarrotAmount);
                break;

            case Bonus.Truck:
                // Only shortens the cooldown that's running right now —
                // the next one starts from the normal full cooldown.
                float newRemaining = truckRemaining - TruckSecondsOff;
                gm.SetTruckState(newRemaining <= 0f, Mathf.Max(0f, newRemaining));
                FloatingIconManager.Instance?.ShowTruckBonus(popupPos, "-" + TruckSecondsOff.ToString("0") + "s");
                break;

            case Bonus.Breeding:
                UpgradeManager.Instance.AddGoldenReproductionBonusPercent(BreedingPercent);
                FloatingIconManager.Instance?.ShowBreedingBonus(popupPos, "+" + BreedingPercent.ToString("0") + "%");
                break;
        }
    }

    static Bonus PickWeighted(List<Bonus> pool)
    {
        float total = 0f;
        foreach (Bonus b in pool) total += Weight(b);
        if (total <= 0f) return Bonus.Carrot;

        float roll = Random.value * total;
        foreach (Bonus b in pool)
        {
            roll -= Weight(b);
            if (roll <= 0f) return b;
        }
        return pool[pool.Count - 1];
    }

    static float Weight(Bonus b)
    {
        switch (b)
        {
            case Bonus.Carrot: return Mathf.Max(0f, CarrotWeight);
            case Bonus.Truck: return Mathf.Max(0f, TruckWeight);
            default: return Mathf.Max(0f, BreedingWeight);
        }
    }
}
