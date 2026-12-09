using UnityEngine;
using System.Collections.Generic;

public class BarnSpawner : MonoBehaviour
{
    [Header("Spawning")]
    public GameObject rabbitPrefab;
    public Transform spawnPoint;
    public float spawnInterval = 0.5f;

    [Header("Colors")]
    [Tooltip("If on, the prefab's own color (brown) is one of the random picks.")]
    public bool keepOriginalColorAsOption = true;
    [Tooltip("Extra colors picked at random (equal chance with the original brown).")]
    public Color[] rabbitTints = new Color[]
    {
        new Color(0.12f, 0.12f, 0.12f), // black
        new Color(0.55f, 0.55f, 0.55f), // grey
        new Color(0.95f, 0.95f, 0.95f), // white
    };

    [Header("Golden Rabbits")]
    [Tooltip("Chance for a hatched rabbit (manual or Robotic Hatching) to be golden. 0.01 = 1 in 100. Never during the tutorial.")]
    [Range(0f, 1f)] public float goldenChance = 0.01f;
    public Color goldenTint = new Color(1f, 0.78f, 0.12f);
    [Tooltip("Relative chance of each golden bonus (only the ones currently possible are drawn). Equal = same odds.")]
    public float carrotBonusWeight = 1f;
    public float truckBonusWeight = 1f;
    public float breedingBonusWeight = 1f;

    void Awake() { PushGoldenWeights(); }
    void OnValidate() { PushGoldenWeights(); }

    void PushGoldenWeights()
    {
        GoldenRabbitBonus.CarrotWeight = carrotBonusWeight;
        GoldenRabbitBonus.TruckWeight = truckBonusWeight;
        GoldenRabbitBonus.BreedingWeight = breedingBonusWeight;
    }

    [Header("Huts")]
    public RabbitHut[] rabbitHuts;

    private float timer = 0f;
    private bool isHolding = false;

    void Update()
    {
        if (isHolding && RoboticHatchingBoost.IsManualHatchingBlocked())
        {
            // Boost turned on mid-hold — stop the manual hold-to-spawn
            // immediately instead of letting it keep firing until release.
            isHolding = false;
        }

        if (isHolding)
        {
            timer += Time.deltaTime;
            if (timer >= spawnInterval)
            {
                SpawnRabbit();
                timer = 0f;
            }
        }
        else
        {
            timer = 0f;
        }
    }

    public void OnButtonDown()
    {
        // Robotic Hatching boost disables manual hatching entirely for
        // its duration — rabbits only come from the automatic barn rate
        // while it's active.
        if (RoboticHatchingBoost.IsManualHatchingBlocked()) return;

        isHolding = true;
        // Fire the first spawn immediately instead of waiting a full
        // spawnInterval, then let Update() continue at the normal rate.
        SpawnRabbit();
        timer = 0f;
    }
    public void OnButtonUp() { isHolding = false; }

    // Entry point for RoboticHatchingBoost — spawns exactly one rabbit,
    // same as a single manual tap, without going through the hold-to-spawn
    // timer/button state at all.
    public void AutoHatchOne()
    {
        SpawnRabbit(playSound: false, manual: false);
    }

    void SpawnRabbit(bool playSound = true, bool manual = true)
    {
        if (rabbitPrefab == null) return;

        RabbitHut targetHut = PickTargetHut();
        if (targetHut == null) return;

        targetHut.ReserveSpot();

        Vector3 spawnPos = spawnPoint != null ? spawnPoint.position : transform.position;
        spawnPos += new Vector3(Random.Range(-0.5f, 0.5f), 0, Random.Range(-0.5f, 0.5f));

        GameObject rabbit = Instantiate(rabbitPrefab, spawnPos, Quaternion.identity);
        // Golden: manual AND Robotic Hatching rabbits, but never during the tutorial.
        bool inTutorial = TutorialManager.Instance != null && TutorialManager.Instance.IsActive;
        bool golden = !inTutorial && Random.value < goldenChance;
        if (golden) RabbitColorizer.Apply(rabbit, goldenTint);
        else RabbitColorizer.ApplyRandom(rabbit, keepOriginalColorAsOption, rabbitTints);
        if (playSound) AudioManager.Instance?.PlayRabbitHatched();
        AchievementsManager.Instance?.ReportRabbitHatched();
        // Counted at the moment of hatching, not on arrival at the hut —
        // quest timers are short, so waiting for travel time isn't fair.
        // (Reported ONCE — this used to be called a second time at the
        // bottom of this method too, which made Hatch quests count double.)
        QuestManager.Instance?.ReportRabbitsHatched(1);
        _ = GuildManager.Instance?.ReportContestProgressAsync("HatchRabbits", 1);

        if (TutorialManager.Instance != null)
            TutorialManager.Instance.ReportRabbitHatched();

        RabbitMover mover = rabbit.GetComponent<RabbitMover>();
        if (mover != null)
        {
            mover.waypoints = targetHut.waypoints;
            mover.targetHut = targetHut;
            mover.isGolden = golden;
        }
    }

    RabbitHut PickTargetHut()
    {
        List<RabbitHut> available = new List<RabbitHut>();
        foreach (RabbitHut hut in rabbitHuts)
        {
            if (hut != null && hut.gameObject.activeInHierarchy && !hut.IsFull())
                available.Add(hut);
        }

        if (available.Count == 0) return null;

        return available[Random.Range(0, available.Count)];
    }
}
