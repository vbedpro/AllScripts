using UnityEngine;
using System.Collections;
using System.Collections.Generic;

// Spawns player dots onto the globe's surface, positioned by their real
// IP-derived lat/long (see LocationService), with country flags looked up
// via CountryFlagDatabase.
//
// Dot SIZE is based purely on RANK POSITION within the currently fetched
// list (rank 1 = biggest, the last entry actually returned = smallest —
// linear in between), never on the actual score value. If the real
// leaderboard has fewer than 999 players, the "smallest" dot is simply
// whatever the last real entry is, not a hardcoded rank 999.
//
// Dots are NEVER hidden/shown based on zoom or anything else — nothing
// here ever calls SetActive(false) on a spawned dot.
//
// Decluttering: recalculated FRESH every refresh (not baked once) — if
// two players' true locations would place their dots too close together,
// they're nudged apart. If one of those dots later disappears (dropped
// out of the list), the remaining one automatically settles back to its
// true position on the next refresh, since positions are never persisted
// between refreshes.
public class GlobeDotSpawner : MonoBehaviour
{
    [Header("References")]
    [Tooltip("The sphere's own transform — dots parent to this so they rotate along with it.")]
    public Transform globeSurface;
    public GlobeDot dotPrefab;
    [Tooltip("Must match your sphere's actual radius. Unity's default primitive sphere at scale 1 has radius 0.5.")]
    public float globeRadius = 0.5f;
    [Tooltip("Dots spawn slightly ABOVE the sphere's surface (radius * this factor) so raycasts reliably hit the dot instead of ambiguously hitting the sphere collider at the same point.")]
    public float dotSurfaceOffset = 1.02f;
    [Tooltip("Flip if dots are landing at the wrong north/south position relative to your world texture — this is a known mismatch between how equirectangular textures are authored (row 0 = north pole) and how Unity samples texture V coordinates (V=0 = bottom).")]
    public bool invertLatitude = false;

    [Header("Dot Size (overrides the prefab's own min/max scale on every spawn)")]
    public float minDotScale = 0.005f;
    public float maxDotScale = 0.02f;

    [Header("Decluttering (recalculated every refresh, never persisted)")]
    [Tooltip("Minimum allowed 3D distance between any two dots. Same units as globeRadius/localPosition.")]
    public float minDotDistance = 0.02f;
    [Tooltip("More iterations untangle dense clusters better, at higher cost. 999 dots with a few iterations is still cheap since this only runs once per refresh, not per frame.")]
    public int declutterIterations = 4;

    [Header("Data Source")]
    [Tooltip("Dots mirror whatever this is currently displaying — the Global leaderboard's loaded data. No separate fetch here.")]
    public LeaderboardUI leaderboardUI;

    private readonly List<GlobeDot> spawnedDots = new List<GlobeDot>();
    private readonly Dictionary<string, GlobeDot> dotsByPlayerId = new Dictionary<string, GlobeDot>();

    // Standard equirectangular lat/long -> 3D sphere-surface conversion.
    // Matches Unity's default primitive sphere UV layout, so a standard
    // equirectangular world map texture applied directly to that sphere
    // will line up correctly with these positions.
    public static Vector3 LatLongToLocalPosition(float latDegrees, float lonDegrees, float radius)
    {
        float lat = latDegrees * Mathf.Deg2Rad;
        float lon = lonDegrees * Mathf.Deg2Rad;
        float x = radius * Mathf.Cos(lat) * Mathf.Cos(lon);
        float y = radius * Mathf.Sin(lat);
        float z = radius * Mathf.Cos(lat) * Mathf.Sin(lon);
        return new Vector3(x, y, z);
    }

    // Called whenever the Overview tab opens (and periodically while it
    // stays open — see GlobeTabController). Reads whatever LeaderboardUI
    // currently has loaded, computes each player's TRUE position from
    // their real lat/long, runs decluttering, then spawns/updates dots.
    public void PopulateFromLeaderboard()
    {
        if (leaderboardUI == null) return;

        List<LeaderboardUI.RowData> entries = leaderboardUI.GetCurrentEntries();
        if (entries == null || entries.Count == 0) return;

        int total = entries.Count;
        float placementRadius = globeRadius * dotSurfaceOffset;

        Vector3[] positions = new Vector3[total];
        for (int i = 0; i < total; i++)
        {
            float lat = invertLatitude ? -entries[i].latitude : entries[i].latitude;
            positions[i] = LatLongToLocalPosition(lat, entries[i].longitude, placementRadius);
        }

        // Decluttering temporarily disabled — dots always use their true
        // real-world position for now. Uncomment to re-enable:
        // DeclutterPositions(positions, placementRadius);

        HashSet<string> seenThisRefresh = new HashSet<string>();

        for (int i = 0; i < total; i++)
        {
            LeaderboardUI.RowData entry = entries[i];
            int rank = i + 1;
            seenThisRefresh.Add(entry.playerId);

            if (dotsByPlayerId.TryGetValue(entry.playerId, out GlobeDot dot) && dot != null)
            {
                // Detect a BigBang since the last refresh — compared BEFORE
                // overwriting bigBangCount below. Not real-time; only ever
                // as fresh as the leaderboard's own refresh interval.
                bool justBigBanged = entry.bigBangCount > dot.bigBangCount;

                dot.playerName = entry.playerName;
                dot.country = entry.country;
                dot.lifetimeRabbits = entry.lifetimeRabbits;
                dot.bigBangCount = entry.bigBangCount;
                dot.rank = rank;
                dot.equippedNickname = entry.equippedNickname;
                dot.nicknameColorIndex = entry.nicknameColorIndex;
                dot.equippedBackground = entry.equippedBackground;
                dot.minScale = minDotScale;
                dot.maxScale = maxDotScale;
                dot.ApplyScaleByRank(rank, total);
                ApplyPosition(dot, positions[i]);

                if (justBigBanged)
                {
                    GlobeDotCelebration celebration = dot.GetComponent<GlobeDotCelebration>();
                    if (celebration != null) celebration.PlayCelebration();
                }
            }
            else
            {
                GlobeDot newDot = SpawnDotAtPosition(positions[i], entry.playerId, entry.playerName, entry.country, entry.lifetimeRabbits, entry.bigBangCount, rank, total, entry.equippedNickname, entry.equippedBackground, entry.nicknameColorIndex);
                if (newDot != null) dotsByPlayerId[entry.playerId] = newDot;
            }
        }

        List<string> toRemove = new List<string>();
        foreach (KeyValuePair<string, GlobeDot> kvp in dotsByPlayerId)
            if (!seenThisRefresh.Contains(kvp.Key)) toRemove.Add(kvp.Key);

        foreach (string id in toRemove)
        {
            GlobeDot dot = dotsByPlayerId[id];
            if (dot != null)
            {
                spawnedDots.Remove(dot);
                Destroy(dot.gameObject);
            }
            dotsByPlayerId.Remove(id);
        }
    }

    // Simple iterative repulsion: any pair closer than minDotDistance gets
    // pushed apart along the line between them, then re-projected back
    // onto the sphere surface. A handful of passes is enough to untangle
    // most local clusters. Runs once per refresh, not per frame, so the
    // O(n^2) cost is acceptable even at ~999 entries.
    void DeclutterPositions(Vector3[] positions, float radius)
    {
        if (positions.Length < 2) return;

        for (int iter = 0; iter < declutterIterations; iter++)
        {
            bool anyMoved = false;

            for (int i = 0; i < positions.Length; i++)
            {
                for (int j = i + 1; j < positions.Length; j++)
                {
                    Vector3 diff = positions[i] - positions[j];
                    float distSq = diff.sqrMagnitude;

                    if (distSq <= 0.0000001f)
                    {
                        // Exact same spot (identical city) — deterministic
                        // tiny nudge so they don't divide-by-zero on direction.
                        Vector3 arbitraryOffset = new Vector3(0.0001f * (i + 1), 0.0001f * (j + 1), 0.0001f * (i - j));
                        positions[j] = (positions[j] + arbitraryOffset).normalized * radius;
                        anyMoved = true;
                        continue;
                    }

                    if (distSq < minDotDistance * minDotDistance)
                    {
                        float dist = Mathf.Sqrt(distSq);
                        float pushAmount = (minDotDistance - dist) * 0.5f;
                        Vector3 pushDir = diff / dist;

                        positions[i] = (positions[i] + pushDir * pushAmount).normalized * radius;
                        positions[j] = (positions[j] - pushDir * pushAmount).normalized * radius;
                        anyMoved = true;
                    }
                }
            }

            if (!anyMoved) break; // converged early, no need for remaining iterations
        }
    }

    void ApplyPosition(GlobeDot dot, Vector3 localPos)
    {
        dot.transform.localPosition = localPos;
        // Face outward from the globe's center, like a marker printed on
        // the surface rather than a free-floating object. If it looks
        // backwards (facing inward) once you see it, flip the sign here.
        dot.transform.localRotation = Quaternion.LookRotation(-localPos.normalized);
    }

    GlobeDot SpawnDotAtPosition(Vector3 localPos, string playerId, string playerName, string country, long lifetimeRabbits, int bigBangCount, int rank, int totalCount, string equippedNickname = null, string equippedBackground = null, int nicknameColorIndex = 0)
    {
        if (dotPrefab == null || globeSurface == null) return null;

        GlobeDot dot = Instantiate(dotPrefab, globeSurface);
        ApplyPosition(dot, localPos);

        dot.playerId = playerId;
        dot.playerName = playerName;
        dot.country = country;
        dot.lifetimeRabbits = lifetimeRabbits;
        dot.bigBangCount = bigBangCount;
        dot.rank = rank;
        dot.equippedNickname = equippedNickname;
        dot.nicknameColorIndex = nicknameColorIndex;
        dot.equippedBackground = equippedBackground;
        dot.minScale = minDotScale;
        dot.maxScale = maxDotScale;
        dot.ApplyScaleByRank(rank, totalCount);

        spawnedDots.Add(dot);
        return dot;
    }
}
