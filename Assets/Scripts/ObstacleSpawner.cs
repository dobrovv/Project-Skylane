using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Spawns rows of cube obstacles on the track lanes ahead of the player.
/// - The number of cubes per row ramps up slowly with distance, then stays constant.
/// - Every row keeps a guaranteed free "safe path" (it moves at most one lane between rows),
///   so the course can always be completed.
/// - Patterns: now and then a hand-made pattern is spawned instead of plain random rows
///   (fence, burst, slalom, gate, fork, funnel, train, weave, zigzag, staircase, chevron).
///   Every pattern keeps a free path too, and the harder ones only unlock later in the run.
/// - Collision is a cheap analytic check (lane + Z overlap): no colliders or rigidbodies needed.
/// - Look: dark glossy cubes with glowing neon edge lines (Tron style).
/// </summary>
public class ObstacleSpawner : MonoBehaviour
{
    const int Lanes = TunnelGenerator.LaneCount;

    class Obstacle
    {
        public Transform tf;
        public Renderer rend;
        public float z;     // scene-space Z of the cube centre
        public int cell;    // position across the track, 0..15, counted from the seam lane
        public int seam;    // seam lane that "cell" is counted from
    }

    [Header("References")]
    public TunnelGenerator tunnel;
    public TunnelPlayer player;
    public Material obstacleMaterial;   // optional: if set it is used as-is, otherwise the neon material is created

    [Header("Cube size")]
    [Range(0.2f, 1f)] public float widthFraction = 0.7f;   // of one lane's width
    public float height = 1.5f;
    public float length = 2f;

    [Header("Look")]
    [Tooltip("Assign ObstacleGlow.shader here. Required for reliable results in phone builds (an inspector reference keeps the shader in the build).")]
    public Shader obstacleShader;
    [Tooltip("Row colours: the first is used at the start, the last at the highest difficulty.")]
    public Color[] palette =
    {
        new Color(0.15f, 0.85f, 1.00f),   // cyan   (easy)
        new Color(0.55f, 0.40f, 1.00f),   // violet
        new Color(1.00f, 0.25f, 0.75f),   // pink
        new Color(1.00f, 0.55f, 0.10f)    // orange (hard)
    };
    [Range(0f, 0.6f)] public float bodyGlow = 0.2f;   // self-lighting of the faces: higher = brighter, never dark
    public float edgeBrightness = 2.5f;               // glow of the edge lines

    [Header("Spawning")]
    public float firstRowOffset = 80f;    // first row appears this far ahead of the start
    public float spawnAhead = 200f;       // keep rows spawned this far ahead (stay below the tunnel view distance)
    public float despawnBehind = 15f;
    public float minRowSpacing = 16f;     // minimum distance between rows
    public float minRowTime = 0.45f;      // ...and at least this many seconds apart at the current speed

    [Header("Difficulty (obstacles per row)")]
    public int startObstaclesPerRow = 1;
    public int maxObstaclesPerRow = 5;    // hard cap, difficulty stays constant after this
    public float rampDistance = 15000f;   // distance at which the cap is reached (same as the speed ramp)

    [Header("Density noise (empty stretches and packed stretches)")]
    public bool useNoise = true;
    public float noiseScale = 350f;                 // distance of one noise "wave": smaller = shorter gaps and bursts
    [Range(0f, 1f)] public float emptyBelow = 0.4f; // noise below this value: no obstacles at all
    [Range(0f, 1f)] public float fullAbove = 0.6f;  // noise above this value: the maximum number of obstacles
    float noiseOffset;                              // random per run, so every run has a different pattern

    [System.Flags]
    public enum PatternSet
    {
        Fence = 1 << 0,       // every second lane blocked: one free lane between each obstacle
        Burst = 1 << 1,       // rows of obstacles close together, then empty rows
        Slalom = 1 << 2,      // a wall with a gap that sweeps sideways
        Gate = 1 << 3,        // a wall with a single gap
        Fork = 1 << 4,        // a wall with two gaps
        Funnel = 1 << 5,      // a wall whose gap gets narrower row by row
        Train = 1 << 6,       // cubes in a line along a few lanes, then empty rows
        Weave = 1 << 7,       // fences in a row, the free lane shifting by one each time
        Zigzag = 1 << 8,      // half walls: left side, right side, left side...
        Staircase = 1 << 9,   // a diagonal line of cubes
        Chevron = 1 << 10     // a V shaped line of cubes
    }

    [Header("Patterns")]
    public bool usePatterns = true;
    [Tooltip("Which patterns may appear.")]
    public PatternSet enabledPatterns = (PatternSet)(-1);
    [Tooltip("The harder patterns (weave, zigzag, fork...) only appear later in the run.")]
    public bool unlockByDifficulty = true;
    [Range(0f, 1f)] public float patternChance = 0.35f;   // chance per row that a pattern starts (scaled by the density noise, so patterns appear in the busy stretches)
    public float patternsStartDistance = 400f;            // only plain random rows before this distance
    public int minRowsBetweenPatterns = 3;                // plain rows between two patterns
    public int maxRowsBetweenPatterns = 6;

    [Header("Pattern settings")]
    public float closeRowSpacing = 8f;         // distance between rows that are "close together" (at least)...
    public float closeRowTime = 0.25f;         // ...and at least this many seconds apart at the current speed
    public int gapStart = 4;                   // width of the gaps in walls (slalom, gate, fork, funnel end) at the start...
    public int gapEnd = 2;                     // ...and at maximum difficulty
    public int burstRows = 3;                  // burst: rows of obstacles close together...
    public int burstGapRows = 3;               // ...followed by this many empty rows
    public int trainRows = 3;                  // train: rows with cubes in the same lanes, close together...
    public int trainGapRows = 3;               // ...followed by this many empty rows
    public int slalomRows = 6;
    public int funnelRows = 4;
    public int funnelStartGap = 8;             // gap width of the first funnel row
    public int weaveRows = 4;
    public float weaveRowTime = 0.35f;         // time between weave rows (the free lane moves one lane each time)
    public int zigzagRows = 4;
    public int staircaseRows = 6;
    public int chevronRows = 4;

    readonly List<Obstacle> active = new List<Obstacle>();
    readonly Stack<Obstacle> pool = new Stack<Obstacle>();
    readonly int[] cellBuffer = new int[Lanes];
    Material[] mats;
    float nextRowZ;
    int safeCell = -1;
    int rowSeam;

    static int Wrap(int v) => ((v % Lanes) + Lanes) % Lanes;

    // ---------- lifecycle ----------

    void Start()
    {
        if (tunnel == null || player == null)
        {
            Debug.LogError("ObstacleSpawner: assign Tunnel and Player.");
            enabled = false;
            return;
        }

        // Collision is checked by the player, which needs a reference to this spawner.
        // Connect it automatically so a missing inspector reference can't silently disable collisions.
        if (player.obstacles != this)
        {
            if (player.obstacles == null)
                Debug.Log("ObstacleSpawner: the player had no 'Obstacles' reference, connected it automatically.", this);
            player.obstacles = this;
        }

        noiseOffset = Random.Range(0f, 1000f);
        mats = CreateMaterials();
        tunnel.OriginShifted += OnOriginShifted;
        nextRowZ = player.Distance + firstRowOffset;   // positions along the track are distances (s)
    }

    void OnDestroy()
    {
        if (tunnel != null) tunnel.OriginShifted -= OnOriginShifted;
    }

    void Update()
    {
        if (player.IsDead) return;

        float pz = player.Distance;

        // recycle obstacles that are behind the player
        while (active.Count > 0 && active[0].z + length * 0.5f < pz - despawnBehind)
        {
            var o = active[0];
            active.RemoveAt(0);
            o.tf.gameObject.SetActive(false);
            pool.Push(o);
        }

        // spawn new rows ahead
        while (nextRowZ < pz + spawnAhead)
        {
            nextRowZ += SpawnNext(nextRowZ);   // spawns the next row / pattern step, returns the distance to the one after
        }
    }

    // The world was re-centred: move the cubes with it. Distances along the track (o.z) don't change.
    void OnOriginShifted(Vector3 shift)
    {
        foreach (var o in active) o.tf.position -= shift;
    }

    // ---------- difficulty ----------

    /// <summary>0 at the start, 1 once the maximum difficulty is reached.</summary>
    public float DifficultyT => Mathf.Clamp01(player.Distance / Mathf.Max(1f, rampDistance));

    /// <summary>
    /// 0..1 density at a row: Perlin noise over the distance travelled.
    /// Below emptyBelow = 0 (no obstacles), above fullAbove = 1 (maximum), smooth in between.
    /// </summary>
    float DensityAt(float rowZ)
    {
        if (!useNoise) return 1f;

        float rowDistance = rowZ;   // distance along the track
        float n = Mathf.PerlinNoise(noiseOffset + rowDistance / Mathf.Max(1f, noiseScale), 0.37f);
        return Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(emptyBelow, fullAbove, n));
    }

    int ObstacleCount(float rowZ)
    {
        // the ceiling rises slowly with distance (start -> max), the noise decides how much of it is used
        float cap = Mathf.Lerp(startObstaclesPerRow, maxObstaclesPerRow, DifficultyT);
        float target = cap * DensityAt(rowZ);
        int c = Mathf.FloorToInt(target);
        if (Random.value < target - c) c++;          // fractional part = chance of one extra cube
        return Mathf.Clamp(c, 0, Lanes - 1);         // never fill a whole row
    }

    // ---------- spawning ----------

    // ----- what comes next: a plain random row, or the next step of a pattern -----

    enum Pattern { None, Fence, Burst, Slalom, Gate, Fork, Funnel, Train, Weave, Zigzag, Staircase, Chevron }
    const int PatternCount = 12;

    // difficulty (0..1) from which each pattern may appear when "Unlock By Difficulty" is on
    static readonly float[] UnlockAt =
    {
        0f,      // None
        0f,      // Fence
        0f,      // Burst
        0.10f,   // Slalom
        0f,      // Gate
        0.20f,   // Fork
        0.10f,   // Funnel
        0f,      // Train
        0.40f,   // Weave
        0.30f,   // Zigzag
        0f,      // Staircase
        0f       // Chevron
    };

    Pattern pattern = Pattern.None;
    int patternStep;
    int patternColor;
    int patternGap;
    int rowsUntilPattern;
    int stepDir;                                   // sideways direction (slalom, weave, staircase)
    bool chevronOpening;
    int trainCount;
    readonly int[] trainCells = new int[Lanes];
    readonly bool[] mask = new bool[Lanes];        // which cells the current row blocks
    readonly Pattern[] patternOptions = new Pattern[PatternCount];

    float CloseSpacing => Mathf.Max(closeRowSpacing, player.forwardSpeed * closeRowTime);

    // Spawns whatever comes next at distance z and returns the distance to the next spawn point.
    float SpawnNext(float z)
    {
        float normal = Mathf.Max(minRowSpacing, player.forwardSpeed * minRowTime);

        if (pattern == Pattern.None && ShouldStartPattern(z)) StartPattern();

        switch (pattern)
        {
            case Pattern.Fence: return DoFence(z, normal);
            case Pattern.Burst: return DoBurst(z, normal);
            case Pattern.Slalom: return DoSlalom(z, normal);
            case Pattern.Gate: return DoGate(z, normal);
            case Pattern.Fork: return DoFork(z, normal);
            case Pattern.Funnel: return DoFunnel(z, normal);
            case Pattern.Train: return DoTrain(z, normal);
            case Pattern.Weave: return DoWeave(z, normal);
            case Pattern.Zigzag: return DoZigzag(z, normal);
            case Pattern.Staircase: return DoStaircase(z, normal);
            case Pattern.Chevron: return DoChevron(z, normal);
        }

        // no pattern: an ordinary random row
        int seam = StepSafeCell(z, true);
        SpawnRandomRow(z, seam, PickColor());
        if (rowsUntilPattern > 0) rowsUntilPattern--;
        return normal;
    }

    bool ShouldStartPattern(float z)
    {
        if (!usePatterns || rowsUntilPattern > 0) return false;
        if (player.Distance < patternsStartDistance) return false;

        // patterns show up in the busy stretches of the density noise, never in the empty ones
        return Random.value < patternChance * DensityAt(z);
    }

    void StartPattern()
    {
        // collect the patterns that are enabled and unlocked
        int n = 0;
        for (int p = 1; p < PatternCount; p++)
        {
            if (((int)enabledPatterns & (1 << (p - 1))) == 0) continue;
            if (unlockByDifficulty && DifficultyT < UnlockAt[p]) continue;
            patternOptions[n++] = (Pattern)p;
        }
        if (n == 0) return;

        pattern = patternOptions[Random.Range(0, n)];
        patternStep = 0;
        patternColor = PickColor();                  // the whole pattern has one colour
        patternGap = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(gapStart, gapEnd, DifficultyT)), 1, Lanes - 1);
    }

    void EndPattern()
    {
        pattern = Pattern.None;
        rowsUntilPattern = Random.Range(Mathf.Max(0, minRowsBetweenPatterns),
                                        Mathf.Max(minRowsBetweenPatterns, maxRowsBetweenPatterns) + 1);
    }

    // Counts a step and ends the pattern after the given number of steps.
    void NextStep(int totalSteps)
    {
        patternStep++;
        if (patternStep >= totalSteps) EndPattern();
    }

    // ----- the patterns -----
    // Every pattern fills "mask" (the cells to block) relative to the free path (safeCell),
    // then SpawnMask makes sure the free path stays free.

    // 1. Fence: one row, every second lane blocked: one free lane between each obstacle.
    float DoFence(float z, float normal)
    {
        int seam = StepSafeCell(z, true);
        FillFence();
        SpawnMask(z, seam, patternColor);
        EndPattern();
        return normal;
    }

    // 2. Burst: rows of obstacles close together, then empty rows (a breather).
    float DoBurst(float z, float normal)
    {
        float advance = normal;

        if (patternStep < burstRows)
        {
            int seam = StepSafeCell(z, true);
            SpawnRandomRow(z, seam, patternColor);
            if (patternStep < burstRows - 1) advance = CloseSpacing;
        }
        // the steps after the burst rows are the empty ones: nothing is spawned

        NextStep(burstRows + burstGapRows);
        return advance;
    }

    // 3. Slalom: a wall across the track with a gap that moves one lane per row.
    float DoSlalom(float z, float normal)
    {
        int seam = StepSafeCell(z, false);           // convert to this row's seam, but don't wander randomly

        if (patternStep == 0)
        {
            stepDir = safeCell < Lanes / 2 ? 1 : -1;         // sweep toward the middle / other side
            if (Random.value < 0.25f) stepDir = -stepDir;
        }
        else
        {
            int next = safeCell + stepDir;
            if (next < 0 || next >= Lanes)                   // bounce at the edge of the track
            {
                stepDir = -stepDir;
                next = safeCell + stepDir;
            }
            safeCell = next;
        }

        FillWall(safeCell, patternGap);
        SpawnMask(z, seam, patternColor);
        NextStep(slalomRows);
        return normal;
    }

    // 4. Gate: one wall across the whole track with a single gap.
    float DoGate(float z, float normal)
    {
        int seam = StepSafeCell(z, true);
        FillWall(safeCell, patternGap);
        SpawnMask(z, seam, patternColor);
        EndPattern();
        return normal;
    }

    // 5. Fork: a wall with two gaps, the second one further away.
    float DoFork(float z, float normal)
    {
        int seam = StepSafeCell(z, true);
        FillWall(safeCell, patternGap);

        int other = safeCell < Lanes / 2 ? safeCell + Random.Range(6, 10) : safeCell - Random.Range(6, 10);
        other = Mathf.Clamp(other, 0, Lanes - 1);
        int low = Mathf.Clamp(other - (patternGap - 1) / 2, 0, Lanes - patternGap);
        for (int c = low; c < low + patternGap; c++) mask[c] = false;

        SpawnMask(z, seam, patternColor);
        EndPattern();
        return normal;
    }

    // 6. Funnel: walls whose gap gets narrower row by row.
    float DoFunnel(float z, float normal)
    {
        int seam = StepSafeCell(z, true);

        float t = funnelRows <= 1 ? 1f : (float)patternStep / (funnelRows - 1);
        int gap = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(funnelStartGap, patternGap, t)), 1, Lanes - 1);

        FillWall(safeCell, gap);
        SpawnMask(z, seam, patternColor);
        NextStep(funnelRows);
        return normal;
    }

    // 7. Train: cubes in the same few lanes, rows close together, then empty rows.
    float DoTrain(float z, float normal)
    {
        float advance = normal;

        if (patternStep < trainRows)
        {
            int seam = StepSafeCell(z, false);       // the free path stays where it is
            if (patternStep == 0) PickTrainCells();

            ClearMask();
            for (int i = 0; i < trainCount; i++) mask[trainCells[i]] = true;
            SpawnMask(z, seam, patternColor);

            if (patternStep < trainRows - 1) advance = CloseSpacing;
        }

        NextStep(trainRows + trainGapRows);
        return advance;
    }

    void PickTrainCells()
    {
        int want = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(2f, 5f, DifficultyT)), 1, 6);

        int n = 0;
        for (int c = 0; c < Lanes; c++)
        {
            int d = Mathf.Abs(c - safeCell);
            d = Mathf.Min(d, Lanes - d);             // the ring wraps while the tunnel is closed
            if (d >= 2) cellBuffer[n++] = c;         // keep the free lane and its neighbours free
        }

        trainCount = Mathf.Min(want, n);
        for (int i = 0; i < trainCount; i++)
        {
            int j = Random.Range(i, n);
            (cellBuffer[i], cellBuffer[j]) = (cellBuffer[j], cellBuffer[i]);
            trainCells[i] = cellBuffer[i];
        }
    }

    // 8. Weave: fences in a row, the free lane shifts by one lane every row (checkerboard).
    float DoWeave(float z, float normal)
    {
        int seam = StepSafeCell(z, false);

        if (patternStep == 0)
        {
            stepDir = safeCell < Lanes / 2 ? 1 : -1;
        }
        else
        {
            int next = safeCell + stepDir;
            if (next < 0 || next >= Lanes) next = safeCell - stepDir;   // at the edge: go the other way
            safeCell = next;
            stepDir = -stepDir;                                         // zig, then zag
        }

        FillFence();
        SpawnMask(z, seam, patternColor);

        NextStep(weaveRows);
        return pattern == Pattern.None ? normal : Mathf.Max(closeRowSpacing, player.forwardSpeed * weaveRowTime);
    }

    // 9. Zigzag: half walls. Left side blocked, then right side, then left side...
    //    The free lane has to cross the middle between the rows.
    float DoZigzag(float z, float normal)
    {
        int seam = StepSafeCell(z, false);
        bool even = (patternStep & 1) == 0;

        int b;                                                   // boundary between the left and the right half
        if (patternStep == 0) b = Mathf.Clamp(safeCell, 3, Lanes - 3);
        else if (!even) b = Mathf.Clamp(safeCell, 1, Lanes - 1);       // previous row was even: its free lane was b
        else b = Mathf.Clamp(safeCell + 1, 1, Lanes - 1);              // previous row was odd: its free lane was b - 1

        safeCell = even ? b : b - 1;
        for (int c = 0; c < Lanes; c++) mask[c] = even ? c < b : c >= b;

        SpawnMask(z, seam, patternColor);
        NextStep(zigzagRows);
        return normal;
    }

    // 10. Staircase: a diagonal line of cubes across the track.
    float DoStaircase(float z, float normal)
    {
        int seam = StepSafeCell(z, false);
        if (patternStep == 0) stepDir = Random.value < 0.5f ? 1 : -1;

        int c0 = stepDir > 0 ? 1 + patternStep : Lanes - 3 - patternStep;   // one lane further each row
        ClearMask();
        mask[Mathf.Clamp(c0, 0, Lanes - 1)] = true;
        mask[Mathf.Clamp(c0 + 1, 0, Lanes - 1)] = true;
        SpawnMask(z, seam, patternColor);

        NextStep(staircaseRows);
        return pattern == Pattern.None ? normal : CloseSpacing;
    }

    // 11. Chevron: a V shaped line of cubes around the free lane, spreading apart or closing in.
    float DoChevron(float z, float normal)
    {
        int seam = StepSafeCell(z, false);
        if (patternStep == 0) chevronOpening = Random.value < 0.5f;

        int d = chevronOpening ? 2 + patternStep : 2 + (chevronRows - 1 - patternStep);
        ClearMask();
        for (int w = 0; w < 2; w++)                               // each arm is two cubes wide
        {
            int left = safeCell - (d + w), right = safeCell + (d + w);
            if (left >= 0) mask[left] = true;
            if (right < Lanes) mask[right] = true;
        }
        SpawnMask(z, seam, patternColor);

        NextStep(chevronRows);
        return pattern == Pattern.None ? normal : CloseSpacing;
    }

    // ----- building blocks -----

    void ClearMask()
    {
        for (int i = 0; i < Lanes; i++) mask[i] = false;
    }

    // every second lane blocked, the free lane (safeCell) is one of the free ones
    void FillFence()
    {
        for (int c = 0; c < Lanes; c++) mask[c] = ((c - safeCell) & 1) != 0;
    }

    // everything blocked except a gap of the given width around "center"
    void FillWall(int center, int gap)
    {
        int low = Mathf.Clamp(center - (gap - 1) / 2, 0, Lanes - gap);
        for (int c = 0; c < Lanes; c++) mask[c] = c < low || c >= low + gap;
    }

    // Spawns a cube for every blocked cell. The free lane is always kept free, whatever the pattern did.
    void SpawnMask(float z, int seam, int colorIndex)
    {
        mask[safeCell] = false;
        for (int c = 0; c < Lanes; c++)
            if (mask[c]) SpawnCube(c, z, seam, colorIndex);
    }

    // Converts the free path to this row's seam, and optionally moves it by at most one lane.
    // Returns the seam of this row.
    int StepSafeCell(float z, bool wander)
    {
        // Cells are counted from the lane where the tunnel is cut, which changes every morph cycle,
        // so everything that is stored in cells is converted to the seam of this row first
        // (this keeps the same physical lanes).
        int seam = tunnel.SeamLaneAt(z);

        if (safeCell < 0)
        {
            // the first row starts at the player's lane
            safeCell = Wrap(player.CurrentCell + player.CurrentSeam - seam);
        }
        else
        {
            if (seam != rowSeam)
            {
                int shift = rowSeam - seam;
                safeCell = Wrap(safeCell + shift);
                if (pattern == Pattern.Train)
                    for (int i = 0; i < trainCount; i++) trainCells[i] = Wrap(trainCells[i] + shift);
            }
            if (wander) safeCell = Mathf.Clamp(safeCell + Random.Range(-1, 2), 0, Lanes - 1);
        }
        rowSeam = seam;
        return seam;
    }

    // A plain row: random lanes (the count comes from difficulty and noise), never the free lane.
    void SpawnRandomRow(float z, int seam, int colorIndex)
    {
        int n = 0;
        for (int c = 0; c < Lanes; c++)
            if (c != safeCell) cellBuffer[n++] = c;

        int count = Mathf.Min(ObstacleCount(z), n);
        for (int i = 0; i < count; i++)
        {
            int j = Random.Range(i, n);              // partial Fisher-Yates shuffle
            (cellBuffer[i], cellBuffer[j]) = (cellBuffer[j], cellBuffer[i]);
            SpawnCube(cellBuffer[i], z, seam, colorIndex);
        }
    }

    void SpawnCube(int cell, float z, int seam, int colorIndex)
    {
        Obstacle o = pool.Count > 0 ? pool.Pop() : CreateObstacle();
        o.rend.sharedMaterial = mats[Mathf.Clamp(colorIndex, 0, mats.Length - 1)];
        o.cell = cell;
        o.seam = seam;
        o.z = z;

        float laneWidth = tunnel.LaneWidthAt(z);
        tunnel.SurfacePoint(cell + 0.5f, z, out Vector3 p, out Vector3 normal, out Vector3 forward);

        o.tf.localScale = new Vector3(laneWidth * widthFraction, height, length);
        o.tf.rotation = Quaternion.LookRotation(forward, normal);
        o.tf.position = p + normal * (height * 0.5f);
        o.tf.gameObject.SetActive(true);

        active.Add(o);
    }

    Obstacle CreateObstacle()
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "Obstacle";
        Destroy(go.GetComponent<Collider>());        // collision is done analytically
        var rend = go.GetComponent<Renderer>();
        rend.sharedMaterial = mats[0];
        go.transform.SetParent(transform, true);
        return new Obstacle { tf = go.transform, rend = rend };
    }

    // ---------- look ----------

    // Colour follows the difficulty: the palette is walked from first to last, with some mixing
    // so the change is gradual.
    int PickColor()
    {
        if (mats.Length <= 1) return 0;
        float f = DifficultyT * (mats.Length - 1) + Random.Range(-0.6f, 0.6f);
        return Mathf.Clamp(Mathf.RoundToInt(f), 0, mats.Length - 1);
    }

    // One material per palette colour (shared by all cubes of that colour).
    Material[] CreateMaterials()
    {
        if (obstacleMaterial != null)                // your own material is used as-is
            return new[] { new Material(obstacleMaterial) };

        Color[] colors = (palette != null && palette.Length > 0)
            ? palette
            : new[] { new Color(1f, 0.55f, 0.1f) };

        // The ObstacleGlow shader is assigned in the inspector, so it is guaranteed to be in the build.
        // It is unlit and has no keywords, so a phone build cannot strip anything from it.
        // Without it the pipeline's own Lit / Standard shader is used; those can lose features in phone
        // builds (unused shader variants are stripped), so the edge lines are then also baked into the base texture.
        Shader glowShader = obstacleShader != null ? obstacleShader : Shader.Find("Custom/ObstacleGlow");
        bool useGlowShader = glowShader != null && glowShader.isSupported;

        Texture2D albedo = BuildAlbedoTexture(!useGlowShader);
        Texture2D glow = BuildGlowTexture();

        var result = new Material[colors.Length];
        for (int i = 0; i < colors.Length; i++)
            result[i] = useGlowShader
                ? MakeGlowMaterial(glowShader, colors[i], albedo, glow)
                : MakeLitMaterial(colors[i], albedo, glow);
        return result;
    }

    // Material for the ObstacleGlow shader.
    Material MakeGlowMaterial(Shader shader, Color c, Texture2D albedo, Texture2D glow)
    {
        var m = new Material(shader);
        m.mainTexture = albedo;                                          // body
        m.SetTexture("_GlowTex", glow);                                  // edge lines
        m.SetColor("_Color", c);                                         // body colour
        m.SetColor("_GlowColor", Color.Lerp(c, Color.white, 0.35f) * edgeBrightness);   // edges glow a bit lighter
        return m;
    }

    // Fallback material for URP Lit / Standard.
    Material MakeLitMaterial(Color c, Texture2D albedo, Texture2D glow)
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        if (sh == null) sh = Shader.Find("Sprites/Default");
        var m = new Material(sh);

        m.mainTexture = albedo;
        m.color = c;

        if (m.HasProperty("_EmissionColor"))
        {
            Color e = Color.Lerp(c, Color.white, 0.35f);   // edges glow a bit lighter than the body
            m.EnableKeyword("_EMISSION");
            if (m.HasProperty("_EmissionMap")) m.SetTexture("_EmissionMap", glow);
            m.SetColor("_EmissionColor", e * edgeBrightness);
        }
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.45f);   // URP
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.45f);   // Standard
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);          // metal would look dark
        return m;
    }

    // Colour texture: bright body, a little lighter toward the edges (tinted by the palette colour).
    // With edgeLines (fallback shaders) the edge lines are part of this texture too.
    static Texture2D BuildAlbedoTexture(bool edgeLines)
    {
        const int N = 64;
        var tex = NewTexture(N);
        var px = new Color32[N * N];
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float d = EdgeDistance(x, y, N);                        // 0 at the edge, 0.5 in the middle
                float v = 0.72f + 0.28f * (1f - d * 2f);

                if (edgeLines)
                {
                    float rim = Mathf.Clamp01(1f - d / 0.07f);
                    rim *= rim;
                    v = Mathf.Lerp(0.45f + 0.15f * (1f - d * 2f), 1f, rim);   // darker body, bright edge line
                }

                byte b = (byte)(Mathf.Clamp01(v) * 255f);
                px[y * N + x] = new Color32(b, b, b, 255);
            }
        tex.SetPixels32(px);
        tex.Apply(true);
        return tex;
    }

    // Emission texture: soft glow over the whole face, bright edge lines and a thin inner line.
    Texture2D BuildGlowTexture()
    {
        const int N = 128;
        var tex = NewTexture(N);
        var px = new Color32[N * N];
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float d = EdgeDistance(x, y, N);

                float rim = Mathf.Clamp01(1f - d / 0.07f);
                rim *= rim;                                              // bright edge line, soft falloff
                float inner = Mathf.Exp(-Mathf.Pow((d - 0.20f) / 0.012f, 2f)) * 0.45f;   // thin inner line
                float body = bodyGlow * (0.8f + 0.4f * (1f - d * 2f));   // faces glow a little, more near the edges

                byte b = (byte)(Mathf.Clamp01(body + rim + inner) * 255f);
                px[y * N + x] = new Color32(b, b, b, 255);
            }
        tex.SetPixels32(px);
        tex.Apply(true);
        return tex;
    }

    static Texture2D NewTexture(int n)
    {
        return new Texture2D(n, n, TextureFormat.RGBA32, true)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            anisoLevel = 4
        };
    }

    static float EdgeDistance(int x, int y, int n)
    {
        float u = (x + 0.5f) / n, v = (y + 0.5f) / n;
        return Mathf.Min(Mathf.Min(u, 1f - u), Mathf.Min(v, 1f - v));
    }

    // ---------- collision ----------

    /// <summary>
    /// Is the player overlapping any cube? kPlayer is the player's position across the track
    /// (lane units, 0..16). The Z range from zFrom to zTo is swept so fast frames can't tunnel through.
    /// </summary>
    public bool CheckHit(float kPlayer, float zFrom, float zTo, bool wrapAround,
                         float playerHalfWidthLanes, float playerHalfLength, int playerSeam)
    {
        float zMin = Mathf.Min(zFrom, zTo) - playerHalfLength;
        float zMax = Mathf.Max(zFrom, zTo) + playerHalfLength;
        float reach = widthFraction * 0.5f + playerHalfWidthLanes;
        float halfLen = length * 0.5f;

        foreach (var o in active)
        {
            if (o.z + halfLen < zMin || o.z - halfLen > zMax) continue;

            // the obstacle's cell may be counted from a different seam (only near a cycle boundary)
            float d = Mathf.Abs(kPlayer - (o.cell + 0.5f + (o.seam - playerSeam)));
            if (wrapAround)
            {
                d = Mathf.Repeat(d, Lanes);
                d = Mathf.Min(d, Lanes - d);               // the ring wraps while the tunnel is closed
            }
            if (d < reach) return true;
        }
        return false;
    }
}