using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Endless 16-lane track that bends left/right and up/down, and morphs between a round tunnel
/// and a flat road.
///
/// Coordinates: everything along the track uses "s" = distance travelled along the track centre line.
/// The centre line is a procedurally generated curve (see Bends). A point on the track is described
/// by (k, s): k = position across the track in lane units, s = distance along it.
///
/// Morphing = "unrolling": the tunnel ring is cut along one lane boundary (the seam) and unrolled.
/// The seam lane is random for every morph cycle.
/// </summary>
public class TunnelGenerator : MonoBehaviour
{
    public const int LaneCount = 16;
    public const float LaneAngle = Mathf.PI * 2f / LaneCount;

    // Seam lane for which the road forms on the floor. Other seams rotate the cross-section.
    const int CanonicalSeam = 4;

    const float PathStep = 1f;          // spacing of the centre line samples
    const float YawRestore = 0.0004f;   // slowly pulls the heading back toward straight ahead

    [Header("References")]
    public Transform target;            // the player (must have the TunnelPlayer component)
    public Material tunnelMaterial;     // optional, a fallback is created if empty

    [Header("Shape")]
    public float baseRadius = 8f;
    public float radiusVariation = 1.5f;   // +/- radius change from noise (only while closed)
    public float noiseFrequency = 0.02f;

    [Header("Look (Tron grid)")]
    [Tooltip("Assign TunnelGrid.shader here. Required for reliable results in phone builds (an inspector reference keeps the shader in the build).")]
    public Shader gridShader;
    public Color ridgeColor = new Color(0.00f, 0.90f, 1.00f);    // base colour of the glowing grid lines
    public Color plateColor = new Color(0.012f, 0.018f, 0.035f); // the dark surface between the lines
    public float ridgeGlow = 2f;                                 // how brightly the lines glow

    [Header("Colour vibration")]
    [Range(0f, 0.5f)] public float colorHueSwing = 0.10f;   // how far the hue swings around the base colour (0 = no colour change)
    public float colorWaveLength = 400f;                    // distance along the track of one full colour cycle
    public float colorWaveSpeed = 0.15f;                    // colour cycles per second (the pattern also changes with time)
    [Range(0f, 0.8f)] public float vibrate = 0.20f;         // quick brightness shimmer of the lines
    public float vibrateSpeed = 5f;                         // speed of that shimmer

    [Header("Bends (the track curves left/right and up/down)")]
    public bool bend = true;                // false = perfectly straight
    public float bendScale = 500f;          // distance of one bend wave: bigger = longer, lazier curves
    public float minBendRadius = 150f;      // sharpest left/right turn (smaller = tighter turns)
    public float maxSlopeDegrees = 15f;     // steepest climb / descent
    public float bendStartDistance = 300f;  // the track is straight until here...
    public float bendRampDistance = 1500f;  // ...then the bends grow to full strength over this distance

    [Header("Morph tunnel <-> road (distances in units)")]
    public float tunnelLengthMin = 150f;   // every tunnel section gets a random length in this range
    public float tunnelLengthMax = 500f;
    public float roadLengthMin = 150f;     // every road section gets a random length in this range
    public float roadLengthMax = 400f;
    public float transitionLength = 120f;  // length of the opening / closing phase
    [Tooltip("Above this openness the seam is a real gap and crossing it means falling off.")]
    public float seamOpenThreshold = 0.05f;
    [Tooltip("0 = a different random pattern every run, otherwise a fixed pattern.")]
    public int seed = 0;

    [Header("Segments")]
    public float segmentLength = 20f;
    public int ringsPerSegment = 10;       // longitudinal subdivisions
    public int stepsPerLane = 3;           // curvature subdivisions per lane
    public int segmentsAhead = 12;
    public int segmentsBehind = 2;
    public int crossBandsPerSegment = 4;   // dark cross lines on the texture

    [Header("Rendering")]
    [Tooltip("Render the walls from both sides. Done in the shader (back-face culling off) when possible, otherwise the mesh gets back faces.")]
    public bool doubleSided = true;

    [Header("Floating origin")]
    public float shiftThreshold = 2000f;   // re-centre the world when the player is this far from the origin

    class Segment
    {
        public GameObject go;
        public Mesh mesh;
        public Material mat;      // own copy of the material, tinted by UpdateColors
        public float startS;
    }

    readonly Queue<Segment> active = new Queue<Segment>();
    // One entry per morph cycle (closed tunnel -> opening -> road -> closing), generated in order.
    class Cycle
    {
        public float start;        // distance at which the cycle begins (a closed tunnel)
        public float tunnel;       // length of the closed tunnel part
        public float road;         // length of the flat road part
        public float transition;   // length of the opening and of the closing phase
        public int seam;           // lane at which the tunnel is cut open in this cycle
        public float End => start + tunnel + 2f * transition + road;
    }

    readonly List<Cycle> cycles = new List<Cycle>();
    System.Random cycleRng;

    // centre line samples (one every PathStep), generated on demand
    readonly List<Vector3> pathPos = new List<Vector3>();
    readonly List<Quaternion> pathRot = new List<Quaternion>();
    float pathYaw;
    float offsetYaw, offsetPitch;

    TunnelPlayer playerRef;
    Material runtimeMaterial;
    bool hasEmission;          // the material's shader supports an emission map
    bool usingGridShader;      // the custom TunnelGrid shader is in use (unlit, always double sided)
    bool meshDoubleSided;      // fallback: the mesh itself contains back faces (shader can't do double sided)
    int baseVertexCount;       // vertices of one side of a segment
    int[] triangles;
    Vector3[] vertices, normals;
    Vector2[] uvs;
    float nextS;

    /// <summary>Raised when the world is re-centred: everything in the world moved by -shift.</summary>
    public event System.Action<Vector3> OriginShifted;

    // ---------- track shape along s ----------

    // Makes sure cycles exist at least up to distance s. Random lengths and seams are drawn in order,
    // so the result is the same no matter which distance is asked for first.
    void EnsureCycles(float s)
    {
        if (cycleRng == null)
            cycleRng = seed != 0 ? new System.Random(seed) : new System.Random();

        while (cycles.Count == 0 || cycles[cycles.Count - 1].End <= s)
        {
            Cycle prev = cycles.Count > 0 ? cycles[cycles.Count - 1] : null;
            cycles.Add(new Cycle
            {
                start = prev != null ? prev.End : 0f,
                tunnel = RandomBetween(tunnelLengthMin, tunnelLengthMax),
                road = RandomBetween(roadLengthMin, roadLengthMax),
                transition = Mathf.Max(0.01f, transitionLength),
                seam = prev == null
                    ? cycleRng.Next(LaneCount)
                    : (prev.seam + 1 + cycleRng.Next(LaneCount - 1)) % LaneCount   // never the same lane twice in a row
            });
        }
    }

    float RandomBetween(float a, float b)
    {
        return Mathf.Lerp(Mathf.Min(a, b), Mathf.Max(a, b), (float)cycleRng.NextDouble());
    }

    Cycle CycleAt(float s)
    {
        EnsureCycles(Mathf.Max(0f, s));

        int lo = 0, hi = cycles.Count - 1;   // last cycle that starts at or before s
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (cycles[mid].start <= s) lo = mid; else hi = mid - 1;
        }
        return cycles[lo];
    }

    /// <summary>0 = closed tunnel, 1 = flat road, at distance s.</summary>
    public float OpennessAt(float s)
    {
        Cycle c = CycleAt(s);
        float p = s - c.start;

        if (p < c.tunnel) return 0f;
        p -= c.tunnel;
        if (p < c.transition) return Mathf.SmoothStep(0f, 1f, p / c.transition);
        p -= c.transition;
        if (p < c.road) return 1f;
        p -= c.road;
        return 1f - Mathf.SmoothStep(0f, 1f, p / c.transition);
    }

    /// <summary>
    /// The lane at which the tunnel is cut open when it morphs into a road at distance s.
    /// Random per morph cycle, never the same lane as in the previous cycle. Only changes while
    /// the tunnel is fully closed. Cells across the track are counted from it: cell = lane - seam (mod 16).
    /// </summary>
    public int SeamLaneAt(float s) => CycleAt(s).seam;

    float RadiusFor(float s, float openness)
    {
        float n = Mathf.PerlinNoise(s * noiseFrequency, 0.37f);
        return baseRadius + (n - 0.5f) * 2f * radiusVariation * (1f - openness);
    }

    /// <summary>Width of one lane in world units at distance s.</summary>
    public float LaneWidthAt(float s) => RadiusFor(s, OpennessAt(s)) * LaneAngle;

    // ---------- centre line (the bends) ----------

    float BendAmount(float s)
    {
        if (!bend) return 0f;
        return Mathf.SmoothStep(0f, 1f, (s - bendStartDistance) / Mathf.Max(1f, bendRampDistance));
    }

    // Perlin noise remapped to -1..1
    static float Noise11(float x, float y) => Mathf.Clamp((Mathf.PerlinNoise(x, y) - 0.5f) * 2.5f, -1f, 1f);

    // how fast the heading turns (radians per unit) at distance s
    float YawRateAt(float s, float yaw)
    {
        float n = Noise11(offsetYaw + s / Mathf.Max(1f, bendScale), 0.13f);
        return BendAmount(s) * n / Mathf.Max(10f, minBendRadius) - yaw * YawRestore;
    }

    // climb angle (radians) at distance s
    float PitchAt(float s)
    {
        float n = Noise11(offsetPitch + s / Mathf.Max(1f, bendScale * 1.3f), 0.71f);
        return BendAmount(s) * Mathf.Min(maxSlopeDegrees, 45f) * Mathf.Deg2Rad * n;
    }

    static Vector3 Direction(float yaw, float pitch)
    {
        float cp = Mathf.Cos(pitch);
        return new Vector3(cp * Mathf.Sin(yaw), Mathf.Sin(pitch), cp * Mathf.Cos(yaw));
    }

    void EnsureInit()
    {
        if (pathPos.Count > 0) return;

        var rng = seed != 0 ? new System.Random(seed ^ 0x5bd1e995) : new System.Random();
        offsetYaw = (float)rng.NextDouble() * 1000f;
        offsetPitch = (float)rng.NextDouble() * 1000f;
        pathYaw = 0f;

        pathPos.Add(Vector3.zero);
        pathRot.Add(Quaternion.LookRotation(Direction(0f, PitchAt(0f)), Vector3.up));
    }

    void AppendSample()
    {
        int i = pathPos.Count - 1;
        float s = i * PathStep;

        pathYaw += YawRateAt(s + PathStep * 0.5f, pathYaw) * PathStep;
        Vector3 t1 = Direction(pathYaw, PitchAt(s + PathStep));
        Vector3 t0 = pathRot[i] * Vector3.forward;

        pathPos.Add(pathPos[i] + (t0 + t1) * (0.5f * PathStep));
        pathRot.Add(Quaternion.LookRotation(t1, Vector3.up));
    }

    /// <summary>
    /// Centre line at distance s: position, and the orientation of the cross-section
    /// (forward = direction of travel, up = ceiling, right = right wall).
    /// </summary>
    public void FrameAt(float s, out Vector3 pos, out Quaternion rot)
    {
        EnsureInit();

        if (s <= 0f)   // before the start: continue straight backwards
        {
            rot = pathRot[0];
            pos = pathPos[0] + rot * Vector3.forward * s;
            return;
        }

        float f = s / PathStep;
        int i = (int)f;
        float t = f - i;
        while (pathPos.Count <= i + 1) AppendSample();

        pos = Vector3.Lerp(pathPos[i], pathPos[i + 1], t);
        rot = Quaternion.Slerp(pathRot[i], pathRot[i + 1], t);
    }

    // ---------- surface of the track ----------

    /// <summary>
    /// Point on the track surface, in world space.
    /// k = position across the track in lane units, 0..16, counted from the seam lane
    /// (0 = left edge of the road, 8 = middle of the road). s = distance along the track.
    /// normal points toward the inside (where the player stands), forward is the direction of travel.
    /// </summary>
    public void SurfacePoint(float k, float s, out Vector3 pos, out Vector3 normal, out Vector3 forward)
    {
        float m = OpennessAt(s);
        float rot = (SeamLaneAt(s) - CanonicalSeam) * LaneAngle;
        Surface(k, RadiusFor(s, m), 1f - m, Mathf.Cos(rot), Mathf.Sin(rot), out Vector3 lp, out Vector3 ln);

        FrameAt(s, out Vector3 origin, out Quaternion q);
        pos = origin + q * lp;
        normal = q * ln;
        forward = q * Vector3.forward;
    }

    public void SurfacePoint(float k, float s, out Vector3 pos, out Vector3 normal)
    {
        SurfacePoint(k, s, out pos, out normal, out _);
    }

    // Cross-section point in the local frame (x = right, y = up, z = 0).
    // open = 1 -> full circle, open -> 0 -> flat strip of the same width.
    // cs / sn = rotation of the cross-section around the track axis (depends on the seam lane).
    static void Surface(float k, float R, float open, float cs, float sn,
                        out Vector3 pos, out Vector3 normal)
    {
        float phi = (k - LaneCount * 0.5f) * LaneAngle;   // -PI..PI, 0 at the pivot opposite the seam

        float px, py, nx, ny;
        if (open < 0.001f)
        {
            px = R * phi; py = -R;
            nx = 0f; ny = 1f;
        }
        else
        {
            float th = open * phi;
            float s = Mathf.Sin(th), c = Mathf.Cos(th);
            px = R * s / open;
            py = -R + R * (1f - c) / open;
            nx = -s; ny = c;
        }

        pos = new Vector3(px * cs - py * sn, px * sn + py * cs, 0f);
        normal = new Vector3(nx * cs - ny * sn, nx * sn + ny * cs, 0f);
    }

    // ---------- lifecycle ----------

    void Start()
    {
        if (target == null)
        {
            Debug.LogError("TunnelGenerator: assign a target (the player).");
            enabled = false;
            return;
        }

        playerRef = target.GetComponent<TunnelPlayer>();
        if (playerRef == null)
        {
            Debug.LogError("TunnelGenerator: the target needs a TunnelPlayer component.");
            enabled = false;
            return;
        }

        EnsureInit();
        runtimeMaterial = CreateMaterial();   // also decides whether the mesh needs back faces
        BuildSharedData();
        nextS = Mathf.Floor(playerRef.Distance / segmentLength) * segmentLength
                - segmentsBehind * segmentLength;
    }

    void Update()
    {
        float s = playerRef.Distance;

        while (nextS < s + segmentsAhead * segmentLength)
        {
            Segment seg;
            if (active.Count > 0 && active.Peek().startS + segmentLength < s - segmentsBehind * segmentLength)
                seg = active.Dequeue();     // recycle the oldest one
            else
                seg = CreateSegment();

            BuildSegment(seg, nextS);
            active.Enqueue(seg);
            nextS += segmentLength;
        }

        UpdateColors();

        if (target.position.sqrMagnitude > shiftThreshold * shiftThreshold) ShiftOrigin();
    }

    // ---------- floating origin ----------

    // Moves the whole world so the player is back near (0,0,0). Distances along the track (s) don't change.
    void ShiftOrigin()
    {
        Vector3 shift = target.position;

        for (int i = 0; i < pathPos.Count; i++) pathPos[i] -= shift;
        foreach (var seg in active) seg.go.transform.position -= shift;
        target.position -= shift;

        OriginShifted?.Invoke(shift);
    }

    // ---------- mesh generation ----------

    int Idx(int ring, int lane, int step) => (ring * LaneCount + lane) * (stepsPerLane + 1) + step;

    void BuildSharedData()
    {
        baseVertexCount = (ringsPerSegment + 1) * LaneCount * (stepsPerLane + 1);
        int copies = meshDoubleSided ? 2 : 1;
        vertices = new Vector3[baseVertexCount * copies];
        normals = new Vector3[baseVertexCount * copies];
        uvs = new Vector2[baseVertexCount * copies];

        int quadCount = ringsPerSegment * LaneCount * stepsPerLane;
        triangles = new int[quadCount * 6 * copies];
        int t = 0;
        for (int r = 0; r < ringsPerSegment; r++)
            for (int l = 0; l < LaneCount; l++)
                for (int s = 0; s < stepsPerLane; s++)
                {
                    int v00 = Idx(r, l, s);
                    int v10 = Idx(r, l, s + 1);
                    int v01 = Idx(r + 1, l, s);
                    int v11 = Idx(r + 1, l, s + 1);

                    // wound so the faces point toward the inside (the side the player is on)
                    triangles[t++] = v00; triangles[t++] = v01; triangles[t++] = v10;
                    triangles[t++] = v10; triangles[t++] = v01; triangles[t++] = v11;
                }

        if (meshDoubleSided)
        {
            // second copy of every vertex, triangles wound the other way: the outside of the walls
            int o = baseVertexCount;
            for (int i = 0; i < quadCount * 6; i += 3)
            {
                triangles[t++] = triangles[i] + o;
                triangles[t++] = triangles[i + 2] + o;
                triangles[t++] = triangles[i + 1] + o;
            }
        }
    }

    Segment CreateSegment()
    {
        var go = new GameObject("TunnelSegment");
        go.transform.SetParent(transform, false);

        var mesh = new Mesh { name = "TunnelSegmentMesh" };
        if (vertices.Length > 65000)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.MarkDynamic();

        var segMat = new Material(runtimeMaterial);

        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>().sharedMaterial = segMat;

        return new Segment { go = go, mesh = mesh, mat = segMat };
    }

    void BuildSegment(Segment seg, float startS)
    {
        seg.startS = startS;

        // the segment object sits at the start of its piece of centre line; vertices are relative to it
        FrameAt(startS, out Vector3 segOrigin, out _);
        seg.go.transform.position = segOrigin;
        seg.go.transform.rotation = Quaternion.identity;

        float ds = segmentLength / ringsPerSegment;
        int i = 0;

        for (int r = 0; r <= ringsPerSegment; r++)
        {
            float s = startS + r * ds;
            float m = OpennessAt(s);
            float radius = RadiusFor(s, m);
            float v = (float)r / ringsPerSegment * crossBandsPerSegment;

            FrameAt(s, out Vector3 ringOrigin, out Quaternion q);
            Vector3 rel = ringOrigin - segOrigin;

            int seam = SeamLaneAt(s);
            float rot = (seam - CanonicalSeam) * LaneAngle;
            float cs = Mathf.Cos(rot), sn = Mathf.Sin(rot);

            for (int l = 0; l < LaneCount; l++)
            {
                // position of this lane across the track (the ring is cut at the seam lane)
                int cell = (l - seam + LaneCount) % LaneCount;

                for (int st = 0; st <= stepsPerLane; st++)
                {
                    float tLane = (float)st / stepsPerLane;
                    Surface(cell + tLane, radius, 1f - m, cs, sn, out Vector3 p, out Vector3 n);

                    vertices[i] = rel + q * p;
                    normals[i] = q * n;
                    uvs[i] = new Vector2((l + tLane) / LaneCount, v);
                    i++;
                }
            }
        }

        if (meshDoubleSided)
        {
            for (int k = 0; k < baseVertexCount; k++)
            {
                vertices[baseVertexCount + k] = vertices[k];
                normals[baseVertexCount + k] = -normals[k];
                uvs[baseVertexCount + k] = uvs[k];
            }
        }

        var mesh = seg.mesh;
        mesh.Clear();
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();
    }

    // ---------- colour vibration ----------

    // A wave of hue that travels along the track and also changes with time, plus a quick brightness
    // shimmer. Every segment has its own material, so each piece of tunnel gets the colour for its distance.
    void UpdateColors()
    {
        Color.RGBToHSV(ridgeColor, out float baseHue, out float sat, out float val);
        float time = Time.time;

        foreach (var seg in active)
        {
            float s = seg.startS + segmentLength * 0.5f;

            // slow wave: the hue swings around the base colour, depending on distance and time
            float phase = (s / Mathf.Max(1f, colorWaveLength) - time * colorWaveSpeed) * (Mathf.PI * 2f);
            float hue = Mathf.Repeat(baseHue + colorHueSwing * Mathf.Sin(phase), 1f);

            // fast vibration: brightness shimmer, slightly different for every segment
            float shimmer = 1f + vibrate * Mathf.Sin(time * vibrateSpeed + s * 0.07f);

            Color c = Color.HSVToRGB(hue, sat, val);
            if (usingGridShader)
            {
                seg.mat.SetColor("_GlowColor", c * (ridgeGlow * shimmer));
            }
            else
            {
                if (hasEmission) seg.mat.SetColor("_EmissionColor", c * (ridgeGlow * shimmer));
                // also tint the base colour: the lines are in the base texture too, so they keep their
                // colour even if the phone build has no emission variant of the shader
                seg.mat.color = c * Mathf.Clamp01(shimmer);
            }
        }
    }

    // ---------- material / texture ----------

    Material CreateMaterial()
    {
        bool custom = tunnelMaterial != null;
        Material mat;
        if (custom)
        {
            mat = new Material(tunnelMaterial);
        }
        else
        {
            // 1) the TunnelGrid shader (assigned in the inspector, so it is guaranteed to be in the build)
            Shader sh = gridShader;
            if (sh == null) sh = Shader.Find("Custom/TunnelGrid");
            if (sh == null || !sh.isSupported)
            {
                // 2) otherwise the pipeline's own shaders. These can lose features in phone builds
                //    (unused shader variants are stripped), so the grid is also baked into the base texture.
                sh = Shader.Find("Universal Render Pipeline/Lit");
                if (sh == null) sh = Shader.Find("Standard");
                if (sh == null) sh = Shader.Find("Sprites/Default");
            }
            mat = new Material(sh);
        }

        usingGridShader = mat.HasProperty("_GlowTex") && mat.HasProperty("_GlowColor");
        hasEmission = !usingGridShader && mat.HasProperty("_EmissionColor") && mat.HasProperty("_EmissionMap");

        BuildTunnelTextures(!usingGridShader, out Texture2D albedo, out Texture2D glow);
        mat.mainTexture = albedo;

        if (usingGridShader)
        {
            mat.SetTexture("_GlowTex", glow);
            mat.SetColor("_GlowColor", ridgeColor * ridgeGlow);          // animated per segment in UpdateColors
        }
        else if (hasEmission)
        {
            mat.EnableKeyword("_EMISSION");
            mat.SetTexture("_EmissionMap", glow);
            mat.SetColor("_EmissionColor", ridgeColor * ridgeGlow);
        }

        if (!custom && !usingGridShader)
        {
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.6f);   // URP
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.6f);   // Standard
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.15f);
        }

        // Double sided walls. The TunnelGrid shader always is. For other shaders: switch off back-face
        // culling if they have the setting, otherwise the mesh itself gets back faces.
        meshDoubleSided = false;
        if (doubleSided && !usingGridShader)
        {
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);                  // URP Lit: Render Face = Both
            else if (mat.HasProperty("_CullMode")) mat.SetFloat("_CullMode", 0f);
            else if (mat.shader.name != "Sprites/Default") meshDoubleSided = true;    // Sprites/Default is already double sided
        }
        return mat;
    }

    // The texture holds all 16 lanes side by side (U across the track). V repeats along the track,
    // crossBandsPerSegment times per segment, so each lane is a row of grid cells.
    // The glow texture is grey (line brightness only): the colour comes from the material, per segment.
    void BuildTunnelTextures(bool linesInAlbedo, out Texture2D albedo, out Texture2D glow)
    {
        const int laneW = 64, h = 96;
        int w = LaneCount * laneW;

        albedo = NewTunnelTexture(w, h);
        glow = NewTunnelTexture(w, h);
        var ap = new Color32[w * h];
        var gp = new Color32[w * h];

        for (int y = 0; y < h; y++)
            for (int l = 0; l < LaneCount; l++)
                for (int x = 0; x < laneW; x++)
                {
                    float u = (x + 0.5f) / laneW, v = (y + 0.5f) / h;
                    float dx = Mathf.Min(u, 1f - u);      // distance to the nearest lane line
                    float dy = Mathf.Min(v, 1f - v);      // distance to the nearest cross line

                    PixelGrid(l, u, v, dx, dy, out float line, out float shade);

                    Color plate = plateColor * shade;
                    float lit = linesInAlbedo ? line : 0f;   // only needed when the shader has no emission
                    int idx = y * w + l * laneW + x;
                    ap[idx] = new Color32(ToByte(plate.r + lit), ToByte(plate.g + lit), ToByte(plate.b + lit), 255);

                    byte g = ToByte(line);
                    gp[idx] = new Color32(g, g, g, 255);
                }

        albedo.SetPixels32(ap);
        albedo.Apply(true);
        glow.SetPixels32(gp);
        glow.Apply(true);
    }

    // Thin lines; every 4th lane line is brighter and a little wider.
    static void PixelGrid(int lane, float u, float v, float dx, float dy, out float line, out float shade)
    {
        // the line between lane 3|4, 7|8, ... is a major line (both halves must agree)
        bool major = (lane % 4 == 0 && u < 0.5f) || ((lane + 1) % 4 == 0 && u >= 0.5f);

        float laneLine = Line(dx, major ? 0.026f : 0.016f) * (major ? 1f : 0.7f);
        float crossLine = Line(dy, 0.010f) * 0.45f;
        float faint = Mathf.Max(Line(Mathf.Abs(u - 0.5f), 0.008f), Line(Mathf.Abs(v - 0.5f), 0.005f)) * 0.10f;

        line = Mathf.Max(laneLine, Mathf.Max(crossLine, faint));
        shade = 0.8f + 0.4f * Mathf.Clamp01(Mathf.Min(dx / 0.25f, dy / 0.2f));
    }

    // Shader-style smoothstep(edge0, edge1, x): 0 below edge0, 1 above edge1, smooth in between.
    // (Mathf.SmoothStep(from, to, t) is a different function: it blends between two values.)
    static float Edge(float edge0, float edge1, float x)
    {
        float k = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
        return k * k * (3f - 2f * k);
    }

    // soft glowing line: bright core, gentle halo (d = distance from the line, w = half width)
    static float Line(float d, float w)
    {
        float core = 1f - Edge(0.35f * w, w, d);
        float halo = 0.30f * Mathf.Exp(-Mathf.Pow(d / (3f * w), 2f));
        return Mathf.Clamp01(core + halo);
    }

    static byte ToByte(float v) => (byte)(Mathf.Clamp01(v) * 255f);

    static Texture2D NewTunnelTexture(int w, int h)
    {
        return new Texture2D(w, h, TextureFormat.RGBA32, true)
        {
            filterMode = FilterMode.Trilinear,
            anisoLevel = 8,
            wrapModeU = TextureWrapMode.Clamp,
            wrapModeV = TextureWrapMode.Repeat
        };
    }
}