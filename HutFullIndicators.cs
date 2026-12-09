using UnityEngine;
using System.Collections.Generic;

// Shows a floating 3D warning sign above every hut that is FULL, and hides
// it as soon as the hut has room again. One instance in the scene handles
// every hut (all planets — huts are shared objects, only their data changes).
//
// Setup: put this on any GameObject in the scene (e.g. an empty one called
// "HutFullIndicators"). Optional: assign your own sign prefab. If left
// empty, a simple yellow "!" warning triangle is built in code.
public class HutFullIndicators : MonoBehaviour
{
    [Header("Sign")]
    [Tooltip("Optional — your own 3D warning sign. Leave empty to use the built-in yellow '!' triangle.")]
    public GameObject warningPrefab;
    [Tooltip("Size of the sign (multiplies the prefab's own scale).")]
    public float signScale = 1f;
    [Tooltip("Extra height above the top of the hut.")]
    public float heightAboveHut = 0.6f;

    [Header("Animation")]
    public float bobHeight = 0.15f;
    public float bobSpeed = 2f;
    [Tooltip("Degrees per second. 0 = always face the camera instead.")]
    public float spinSpeed = 0f;
    public float popDuration = 0.2f;

    [Header("Built-in sign colors")]
    public Color signColor = new Color(1f, 0.82f, 0.1f);
    public Color markColor = new Color(0.1f, 0.1f, 0.1f);

    class Entry
    {
        public RabbitHut hut;
        public Renderer[] hutRenderers;
        public Transform sign;
        public float pop;     // 0 hidden → 1 fully shown
        public float phase;
    }

    readonly List<Entry> entries = new List<Entry>();
    Camera cam;

    void Start()
    {
        cam = Camera.main;
        foreach (RabbitHut hut in FindObjectsByType<RabbitHut>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            var e = new Entry
            {
                hut = hut,
                hutRenderers = hut.GetComponentsInChildren<Renderer>(true),
                phase = Random.Range(0f, Mathf.PI * 2f),
            };
            e.sign = CreateSign().transform;
            e.sign.SetParent(transform, true);
            e.sign.gameObject.SetActive(false);
            entries.Add(e);
        }
    }

    void LateUpdate()
    {
        if (cam == null) cam = Camera.main;

        foreach (Entry e in entries)
        {
            if (e.hut == null || e.sign == null) continue;

            bool full = e.hut.gameObject.activeInHierarchy
                        && e.hut.GetMaxCapacity() > 0
                        && e.hut.GetCurrentRabbits() >= e.hut.GetMaxCapacity();

            float target = full ? 1f : 0f;
            float step = popDuration > 0f ? Time.deltaTime / popDuration : 1f;
            e.pop = Mathf.MoveTowards(e.pop, target, step);

            bool visible = e.pop > 0f;
            if (e.sign.gameObject.activeSelf != visible) e.sign.gameObject.SetActive(visible);
            if (!visible) continue;

            // Position: just above the top of the hut, gently bobbing.
            Vector3 top = HutTop(e);
            float bob = Mathf.Sin(Time.time * bobSpeed + e.phase) * bobHeight;
            e.sign.position = top + Vector3.up * (heightAboveHut + bob);

            // Rotation: spin, or face the camera (upright).
            if (spinSpeed != 0f)
            {
                e.sign.Rotate(Vector3.up, spinSpeed * Time.deltaTime, Space.World);
            }
            else if (cam != null)
            {
                Vector3 toCam = cam.transform.position - e.sign.position;
                toCam.y = 0f;
                if (toCam.sqrMagnitude > 0.0001f)
                    e.sign.rotation = Quaternion.LookRotation(-toCam.normalized, Vector3.up);
            }

            // Pop-in / pop-out with a little overshoot.
            float t = e.pop;
            float s = t < 1f ? EaseOutBack(t) : 1f;
            e.sign.localScale = Vector3.one * signScale * s;
        }
    }

    Vector3 HutTop(Entry e)
    {
        bool any = false;
        Bounds b = default;
        foreach (Renderer r in e.hutRenderers)
        {
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
            if (r is ParticleSystemRenderer) continue;
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        if (!any) return e.hut.transform.position + Vector3.up * 2f;
        return new Vector3(b.center.x, b.max.y, b.center.z);
    }

    static float EaseOutBack(float t)
    {
        const float c1 = 1.70158f, c3 = c1 + 1f;
        float x = t - 1f;
        return 1f + c3 * x * x * x + c1 * x * x;
    }

    // ── Sign creation ────────────────────────────────────────────────

    GameObject CreateSign()
    {
        if (warningPrefab != null)
        {
            GameObject go = Instantiate(warningPrefab);
            go.name = "HutFullSign";
            return go;
        }
        return BuildDefaultSign();
    }

    // Yellow triangle plate with a black "!" — built from code, no assets.
    GameObject BuildDefaultSign()
    {
        GameObject root = new GameObject("HutFullSign");

        Material yellow = MakeMaterial(signColor);
        Material black = MakeMaterial(markColor);

        // Triangle plate (extruded).
        GameObject plate = new GameObject("Plate");
        plate.transform.SetParent(root.transform, false);
        plate.AddComponent<MeshFilter>().sharedMesh = BuildTriangleMesh(0.9f, 0.12f);
        plate.AddComponent<MeshRenderer>().sharedMaterial = yellow;

        // "!" — a bar and a dot, on BOTH faces so it reads from any side.
        foreach (float side in new[] { -1f, 1f })
        {
            CreateBox(root.transform, black, new Vector3(0f, 0.38f, side * 0.07f), new Vector3(0.11f, 0.32f, 0.03f));
            CreateBox(root.transform, black, new Vector3(0f, 0.14f, side * 0.07f), new Vector3(0.11f, 0.1f, 0.03f));
        }
        return root;
    }

    static void CreateBox(Transform parent, Material mat, Vector3 localPos, Vector3 size)
    {
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Destroy(box.GetComponent<Collider>());
        box.transform.SetParent(parent, false);
        box.transform.localPosition = localPos;
        box.transform.localScale = size;
        box.GetComponent<MeshRenderer>().sharedMaterial = mat;
    }

    static Mesh BuildTriangleMesh(float size, float depth)
    {
        float h = size * 0.866f; // equilateral
        Vector3 a = new Vector3(-size / 2f, 0f, 0f), b = new Vector3(size / 2f, 0f, 0f), c = new Vector3(0f, h, 0f);
        float d = depth / 2f;
        Vector3 f = new Vector3(0, 0, -d), k = new Vector3(0, 0, d);

        var v = new List<Vector3>();
        var tris = new List<int>();
        void Face(Vector3 p0, Vector3 p1, Vector3 p2)
        {
            int i = v.Count;
            v.Add(p0); v.Add(p1); v.Add(p2);
            tris.Add(i); tris.Add(i + 1); tris.Add(i + 2);
        }
        void Quad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) { Face(p0, p1, p2); Face(p0, p2, p3); }

        Face(a + f, c + f, b + f);          // front
        Face(a + k, b + k, c + k);          // back
        Quad(a + f, b + f, b + k, a + k);   // bottom
        Quad(b + f, c + f, c + k, b + k);   // right
        Quad(c + f, a + f, a + k, c + k);   // left

        var mesh = new Mesh { name = "WarningTriangle" };
        mesh.SetVertices(v);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    static Material MakeMaterial(Color color)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Lit");
        if (shader == null) shader = Shader.Find("Standard");
        var m = new Material(shader);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
        if (m.HasProperty("_Color")) m.SetColor("_Color", color);
        return m;
    }
}
