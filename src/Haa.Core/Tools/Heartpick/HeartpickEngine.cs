namespace Haa.Core.Tools.Heartpick;

/// <summary>
/// Deterministic 32-bit LCG PRNG matching JS Math.imul(seed, 1664525) + 1013904223 >>> 0.
/// </summary>
public struct HeartpickRng
{
    private uint _state;

    public HeartpickRng(int seed) => _state = unchecked((uint)seed);
    public HeartpickRng(uint seed) => _state = seed;

    public uint CurrentState => _state;

    public double NextDouble()
    {
        _state = unchecked(_state * 1664525u + 1013904223u);
        return _state / 4294967296.0;
    }
}

public sealed class HeartpickInferenceModel
{
    private readonly int _poolLength;
    private readonly int[] _pairsFlat;
    private readonly double[][]? _choleskyR;
    private readonly int _seed;

    private readonly object _lazySync = new();
    private SampleResult? _sampleResult;
    private HeartpickRankBand[]? _bands;

    internal HeartpickInferenceModel(
        IReadOnlyList<string> pool,
        int seed,
        double[] scores,
        double[][]? covariance,
        double[][]? choleskyR,
        int[] times,
        int[] pairsFlat,
        int[] order,
        int k,
        double[] diagonal)
    {
        Pool = [.. pool];
        _poolLength = pool.Count;
        _seed = seed;
        Scores = scores;
        Covariance = covariance;
        _choleskyR = choleskyR;
        Times = times;
        _pairsFlat = pairsFlat;
        Order = order;
        K = k;
        Diagonal = diagonal;
    }

    public IReadOnlyList<string> Pool { get; }
    public double[] Scores { get; }
    public double[][]? Covariance { get; }
    public double[] Diagonal { get; }
    public int[] Times { get; }
    public int[] Order { get; }
    public int K { get; }
    public bool IsLargePool => _poolLength > HeartpickEngine.LargePoolThreshold;

    public int GetPairCount(int i, int j) => _pairsFlat[i * _poolLength + j];

    public double[] Hits => EnsureSample().Hits;
    public double[] First => EnsureSample().First;
    public double Miss => EnsureSample().Miss;
    public int[][] TopDraws => EnsureSample().TopDraws;

    public HeartpickRankBand[] Bands
    {
        get
        {
            if (_bands is not null)
                return _bands;

            var sample = EnsureSample();
            lock (_lazySync)
            {
                return _bands ??= HeartpickEngine.ComputeIntervals(sample.Samples, _poolLength);
            }
        }
    }

    private SampleResult EnsureSample()
    {
        if (_sampleResult is not null)
            return _sampleResult;

        lock (_lazySync)
        {
            return _sampleResult ??= HeartpickEngine.SamplePosterior(_seed, Scores, Diagonal, _choleskyR, K, Order);
        }
    }

    internal sealed record SampleResult(
        double[][] Samples,
        double[] Hits,
        double[] First,
        int[][] TopDraws,
        double Miss);
}

/// <summary>
/// Pure, deterministic Plackett-Luce / Bradley-Terry MAP ranking engine for Heartpick.
/// </summary>
public static class HeartpickEngine
{
    public const int LargePoolThreshold = 104;
    public const int SmallPoolDrawCount = 512;
    public const int LargePoolDrawCount = 128;

    private readonly record struct Observation(int[] Ids, int Choice, int Sign, int Level);

    [ThreadStatic]
    private static double[]? t_cachedNoise;
    [ThreadStatic]
    private static int t_cachedNoiseSeed;
    [ThreadStatic]
    private static int t_cachedNoiseLength;

    public static int CreateRandomSeed() => 2 + Random.Shared.Next(100_000_000);

    public static T[] Shuffle<T>(IReadOnlyList<T> items, ref HeartpickRng rng)
    {
        var arr = new T[items.Count];
        for (int i = 0; i < items.Count; i++)
            arr[i] = items[i];

        for (int i = arr.Length - 1; i > 0; i--)
        {
            int j = (int)Math.Floor(rng.NextDouble() * (i + 1));
            (arr[i], arr[j]) = (arr[j], arr[i]);
        }

        return arr;
    }

    /// <summary>
    /// Generates two interleaved rounds of groups (size 3..4, or smaller for tiny pools).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Rounds(IReadOnlyList<string> pool, int seed)
    {
        ArgumentNullException.ThrowIfNull(pool);
        int n = pool.Count;
        if (n == 0)
            return [];

        var rng = new HeartpickRng(seed);
        int m = (n + 3) / 4;
        var a = seed == 1 ? [.. pool] : Shuffle(pool, ref rng);

        var roundA = new List<string[]>(m);
        var roundB = new List<List<string>>(m);
        int k = 0;
        int baseLen = n / m;
        int rem = n % m;
        for (int i = 0; i < m; i++)
        {
            int len = baseLen + (i < rem ? 1 : 0);
            var group = new string[len];
            Array.Copy(a, k, group, 0, len);
            k += len;
            roundA.Add(group);
            roundB.Add(new List<string>(4));
        }

        ReadOnlySpan<int> shifts = m == 8 ? [0, 1, 3, 5] : [0, 1, 2, 3];
        for (int i = 0; i < m; i++)
        {
            var group = roundA[i];
            for (int j = 0; j < group.Length; j++)
                roundB[(i + shifts[j]) % m].Add(group[j]);
        }

        var shuffledB = Shuffle(roundB, ref rng);
        var result = new List<IReadOnlyList<string>>(m * 2);
        foreach (var group in roundA)
            result.Add(group);
        foreach (var row in shuffledB)
            result.Add(Shuffle(row, ref rng));

        return result;
    }

    public static bool Active(HeartpickRoundRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Mode == HeartpickMode.Top
            && state.Policy == 2
            && state.Log.Count >= (state.PolicyFrom ?? 0);
    }

    public static IReadOnlyList<IReadOnlyList<string>> Schedule(HeartpickRoundRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Type == HeartpickRoundType.Custom && state.Pool.Count <= 4)
        {
            var rng = new HeartpickRng(state.Seed);
            var ids = Shuffle(state.Pool, ref rng);
            var pairs = new List<IReadOnlyList<string>>(ids.Length * (ids.Length - 1) / 2);
            for (int i = 0; i < ids.Length; i++)
            {
                for (int j = i + 1; j < ids.Length; j++)
                    pairs.Add(new[] { ids[i], ids[j] });
            }
            return pairs;
        }

        return Rounds(state.Pool, state.Seed);
    }

    public static HeartpickRoundRecord CreateRound(
        HeartpickRoundType type,
        IReadOnlyList<string> pool,
        int seed,
        string? catalogRevision = null)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (pool.Count < 2)
            throw new ArgumentException("Pool must contain at least 2 characters.", nameof(pool));

        var uniquePool = new List<string>(pool.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in pool)
        {
            if (seen.Add(id))
                uniquePool.Add(id);
        }

        if (uniquePool.Count < 2)
            throw new ArgumentException("Pool must contain at least 2 distinct characters.", nameof(pool));

        int n = uniquePool.Count;
        var mode = type == HeartpickRoundType.Quick ? HeartpickMode.Top : HeartpickMode.Full;
        int end = n <= 4
            ? n * (n - 1) / 2
            : 2 * ((n + 3) / 4) + (type == HeartpickRoundType.Quick ? 10 : (n + 1) / 2);

        return new HeartpickRoundRecord
        {
            Pool = uniquePool,
            Seed = seed,
            Mode = mode,
            Policy = mode == HeartpickMode.Top ? 2 : 1,
            Log = [],
            Type = type,
            Start = 0,
            End = end,
            Finished = false,
            CatalogRevision = catalogRevision ?? HeartpickFormat.DefaultCatalogRevision
        };
    }

    public static HeartpickRoundRecord CreateRefineRound(
        HeartpickRoundRecord finishedResult,
        HeartpickCatalog? catalog = null,
        IReadOnlyList<HeartpickStandingRow>? existingStandings = null)
    {
        ArgumentNullException.ThrowIfNull(finishedResult);
        var rows = existingStandings ?? Standings(finishedResult, catalog);
        var ids = rows
            .Select(static r => r.StableId)
            .Where(id => !string.Equals(id, finishedResult.Pin, StringComparison.Ordinal))
            .ToList();

        int start = finishedResult.Log.Count;
        int n = ids.Count;
        long totalPairs = (long)n * (n - 1) / 2;
        int delta = (int)Math.Min(8L, Math.Max(1L, totalPairs));
        int end = start + delta;

        var draft = finishedResult.Clone();
        draft.Start = start;
        draft.End = end;
        draft.Type = HeartpickRoundType.Refine;
        draft.Finished = false;
        draft.Refine = new HeartpickRefineState
        {
            Start = start,
            End = end,
            Ids = ids
        };
        return draft;
    }

    public static IReadOnlyList<string> GetCurrentQuestion(
        HeartpickRoundRecord state,
        out HeartpickInferenceModel? model,
        IReadOnlyList<IReadOnlyList<string>>? cachedSchedule = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var queue = cachedSchedule ?? Schedule(state);
        int q = state.Log.Count;
        IReadOnlyList<string>? scheduled = state.Type == HeartpickRoundType.Refine || q >= queue.Count
            ? null
            : queue[q];

        model = scheduled is not null ? null : Infer(state);
        return scheduled ?? Next(state, model!, null, duel: true);
    }

    public static HeartpickRoundRecord ApplyAnswer(
        HeartpickRoundRecord state,
        IReadOnlyList<string> questionIds,
        HeartpickLogKind kind,
        string? bestId = null,
        HeartpickFeeling? feeling = null,
        string? worstId = null,
        HeartpickInferenceModel? precomputedModel = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(questionIds);

        var nextState = state.Clone();
        var entry = new HeartpickLogEntry
        {
            Ids = [.. questionIds],
            Kind = kind,
            Best = kind == HeartpickLogKind.Best ? bestId : null,
            Worst = worstId,
            Duel = questionIds.Count == 2,
            Feeling = kind == HeartpickLogKind.Tie ? feeling : null,
            Refine = state.Type == HeartpickRoundType.Refine ? true : null,
            Pin = state.Pin
        };

        if (Active(state) && entry.Refine != true)
        {
            var model = precomputedModel ?? Infer(state);
            entry.Forecast = [.. Forecast(state, model, questionIds)];
        }

        nextState.Log.Add(entry);
        if (nextState.Log.Count >= nextState.End)
        {
            bool rated = nextState.Log.Any(static e => e.Kind != HeartpickLogKind.Skip);
            nextState.Finished = rated;
        }

        return nextState;
    }

    public static HeartpickRoundRecord UndoLastAnswer(HeartpickRoundRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var nextState = state.Clone();
        if (nextState.Log.Count > nextState.Start)
        {
            nextState.Log.RemoveAt(nextState.Log.Count - 1);
            nextState.Finished = false;
        }
        return nextState;
    }

    public static HeartpickRoundRecord FinishEarly(HeartpickRoundRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var nextState = state.Clone();
        nextState.Finished = nextState.Log.Any(static e => e.Kind != HeartpickLogKind.Skip);
        return nextState;
    }

    public static HeartpickInferenceModel Infer(HeartpickRoundRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var pool = state.Pool;
        int n = pool.Count;
        var indices = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
            indices[pool[i]] = i;

        var s = new double[n];
        var times = new int[n];
        var pairsFlat = new int[n * n];
        var obs = new List<Observation>(state.Log.Count + 4);
        int maxIdsLen = 4;

        foreach (var entry in state.Log)
        {
            if (entry.Kind == HeartpickLogKind.Skip)
                continue;
            if (entry.Ids is null || entry.Ids.Count == 0)
                continue;

            var ids = new int[entry.Ids.Count];
            bool allValid = true;
            for (int a = 0; a < entry.Ids.Count; a++)
            {
                if (!indices.TryGetValue(entry.Ids[a], out int idx))
                {
                    allValid = false;
                    break;
                }
                ids[a] = idx;
            }
            if (!allValid)
                continue;

            if (ids.Length > maxIdsLen)
                maxIdsLen = ids.Length;

            for (int a = 0; a < ids.Length; a++)
            {
                int i = ids[a];
                times[i]++;
                int rowOffset = i * n;
                for (int b = 0; b < ids.Length; b++)
                    pairsFlat[rowOffset + ids[b]]++;
            }

            if (entry.Kind == HeartpickLogKind.Tie)
            {
                int level = entry.Feeling switch
                {
                    HeartpickFeeling.Like => 1,
                    HeartpickFeeling.Indifferent => -1,
                    _ => 0
                };
                obs.Add(new Observation(ids, -1, 0, level));
                continue;
            }

            if (entry.Best is null || !indices.TryGetValue(entry.Best, out int best))
                continue;

            obs.Add(new Observation(ids, best, 1, 0));

            if (entry.Worst is not null && indices.TryGetValue(entry.Worst, out int worst))
            {
                var remaining = new List<int>(ids.Length - 1);
                for (int a = 0; a < ids.Length; a++)
                {
                    if (ids[a] != best)
                        remaining.Add(ids[a]);
                }
                if (remaining.Count > 0)
                    obs.Add(new Observation([.. remaining], worst, -1, 0));
            }
        }

        bool large = n > LargePoolThreshold;
        double[][]? choleskyL = null;
        var diagonal = new double[n];
        var g = new double[n];
        var probs = new double[maxIdsLen];
        int maxIter = large ? 32 : 24;

        for (int iter = 0; iter < maxIter; iter++)
        {
            double[][]? hessian = large ? null : CreateIdentityMatrix(n);
            Array.Copy(s, g, n);
            Array.Fill(diagonal, 1.0);

            for (int o = 0; o < obs.Count; o++)
            {
                var ob = obs[o];
                var ids = ob.Ids;
                int m = ids.Length;

                if (ob.Sign == 0)
                {
                    double k = (ob.Level != 0 ? 0.6 : 1.6) / m;
                    if (ob.Level != 0)
                    {
                        double target = ob.Level > 0 ? 1.0 : 0.0;
                        double weight = 2.0 / m;
                        for (int a = 0; a < m; a++)
                        {
                            int i = ids[a];
                            double p = 1.0 / (1.0 + Math.Exp(-s[i]));
                            double curvature = weight * p * (1.0 - p);
                            g[i] += weight * (p - target);
                            diagonal[i] += curvature;
                            if (hessian is not null)
                                hessian[i][i] += curvature;
                        }
                    }

                    for (int a = 0; a < m; a++)
                    {
                        int i = ids[a];
                        for (int b = 0; b < m; b++)
                        {
                            int j = ids[b];
                            if (i == j)
                                continue;
                            g[i] += k * (s[i] - s[j]);
                            diagonal[i] += k;
                            if (hessian is not null)
                            {
                                hessian[i][i] += k;
                                hessian[i][j] -= k;
                            }
                        }
                    }
                    continue;
                }

                double t = ob.Sign / (m == 2 ? 0.37 : 0.43);
                double sum = 0.0;
                for (int a = 0; a < m; a++)
                {
                    double val = Math.Exp(s[ids[a]] * t);
                    probs[a] = val;
                    sum += val;
                }
                for (int a = 0; a < m; a++)
                    probs[a] /= sum;

                double tt = t * t;
                for (int a = 0; a < m; a++)
                {
                    int i = ids[a];
                    double pa = probs[a];
                    g[i] += t * (pa - (i == ob.Choice ? 1.0 : 0.0));
                    diagonal[i] += tt * pa * (1.0 - pa);
                    if (hessian is not null)
                    {
                        var rowH = hessian[i];
                        for (int b = 0; b < m; b++)
                            rowH[ids[b]] += tt * pa * ((a == b ? 1.0 : 0.0) - probs[b]);
                    }
                }
            }

            if (large)
            {
                double maxAbsG = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double ag = Math.Abs(g[i]);
                    if (ag > maxAbsG)
                        maxAbsG = ag;
                }
                if (maxAbsG < 1e-5)
                    break;

                for (int i = 0; i < n; i++)
                {
                    double delta = 0.47 * g[i] / diagonal[i];
                    if (delta < -0.35) delta = -0.35;
                    else if (delta > 0.35) delta = 0.35;
                    s[i] -= delta;
                }
                continue;
            }

            choleskyL = Cholesky(hessian!);
            var step = SolveCholesky(choleskyL, g);
            double maxStep = 0.0;
            for (int i = 0; i < n; i++)
            {
                double astep = Math.Abs(step[i]);
                if (astep > maxStep)
                    maxStep = astep;
            }
            if (maxStep < 1e-7)
                break;

            double scale = Math.Min(1.0, 0.48 / maxStep);
            for (int i = 0; i < n; i++)
                s[i] -= step[i] * scale;
        }

        double[][]? covariance = null;
        double[][]? choleskyR = null;
        if (!large && n > 0 && choleskyL is not null)
        {
            covariance = new double[n][];
            var unit = new double[n];
            for (int col = 0; col < n; col++)
            {
                Array.Clear(unit, 0, n);
                unit[col] = 1.0;
                covariance[col] = SolveCholesky(choleskyL, unit);
            }
            choleskyR = Cholesky(covariance);
        }

        int kSeats = Active(state) ? 5 : Math.Min(5, n >> 1);
        var order = new int[n];
        for (int i = 0; i < n; i++)
            order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            int cmp = s[b].CompareTo(s[a]);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        return new HeartpickInferenceModel(
            pool,
            state.Seed,
            s,
            covariance,
            choleskyR,
            times,
            pairsFlat,
            order,
            kSeats,
            diagonal);
    }

    internal static HeartpickInferenceModel.SampleResult SamplePosterior(
        int stateSeed,
        double[] scores,
        double[] diagonal,
        double[][]? choleskyR,
        int k,
        int[] order)
    {
        int n = scores.Length;
        int draws = choleskyR is not null ? SmallPoolDrawCount : LargePoolDrawCount;
        int seed = unchecked(83509 + stateSeed);
        int totalNoiseLen = n * draws;

        double[] noise;
        if (t_cachedNoise is not null && t_cachedNoiseSeed == seed && t_cachedNoiseLength == totalNoiseLen)
        {
            noise = t_cachedNoise;
        }
        else
        {
            var rng = new HeartpickRng(seed);
            noise = new double[totalNoiseLen];
            for (int i = 0; i < totalNoiseLen; i++)
            {
                double u1 = rng.NextDouble();
                double u2 = rng.NextDouble();
                noise[i] = Math.Sqrt(-2.0 * Math.Log(1.0 - u1)) * Math.Cos(2.0 * Math.PI * u2);
            }
            t_cachedNoise = noise;
            t_cachedNoiseSeed = seed;
            t_cachedNoiseLength = totalNoiseLen;
        }

        var hits = new double[n];
        var first = new double[n];
        var topDraws = new int[draws][];
        var samples = new double[draws][];
        double[]? sd = null;
        if (choleskyR is null)
        {
            sd = new double[n];
            for (int i = 0; i < n; i++)
                sd[i] = Math.Sqrt(diagonal[i]);
        }

        double invDraws = 1.0 / draws;
        int effectiveK = Math.Min(k, n);

        for (int d = 0; d < draws; d++)
        {
            int offset = d * n;
            var z = new double[n];
            Array.Copy(scores, z, n);

            var top = new int[effectiveK];
            int topLen = 0;

            for (int i = 0; i < n; i++)
            {
                if (choleskyR is not null)
                {
                    var rowR = choleskyR[i];
                    double acc = 0.0;
                    for (int j = 0; j <= i; j++)
                        acc += rowR[j] * noise[offset + j];
                    z[i] += acc;
                }
                else
                {
                    z[i] += noise[offset + i] / sd![i];
                }

                if (effectiveK == 0)
                    continue;
                if (topLen == effectiveK && z[i] <= z[top[effectiveK - 1]])
                    continue;

                int pos = Math.Min(topLen, effectiveK - 1);
                while (pos > 0 && z[i] > z[top[pos - 1]])
                {
                    top[pos] = top[pos - 1];
                    pos--;
                }
                top[pos] = i;
                if (topLen < effectiveK)
                    topLen++;
            }

            samples[d] = z;
            topDraws[d] = top;
            if (topLen > 0)
            {
                first[top[0]] += invDraws;
                for (int tIdx = 0; tIdx < topLen; tIdx++)
                    hits[top[tIdx]] += invDraws;
            }
        }

        double hitSum = 0.0;
        for (int i = 0; i < effectiveK; i++)
            hitSum += hits[order[i]];

        return new HeartpickInferenceModel.SampleResult(samples, hits, first, topDraws, k - hitSum);
    }

    internal static HeartpickRankBand[] ComputeIntervals(double[][] samples, int n)
    {
        if (n == 0)
            return [];

        var ids = new int[n];
        for (int i = 0; i < n; i++)
            ids[i] = i;

        var counts = new int[n][];
        for (int i = 0; i < n; i++)
            counts[i] = new int[n];

        var work = new int[n];
        foreach (var z in samples)
        {
            // Stable descending sort matching JS Array.prototype.sort on persistent ids
            Array.Copy(ids, work, n);
            var ordered = work.OrderByDescending(i => z[i]).ToArray();
            Array.Copy(ordered, ids, n);
            for (int rankIdx = 0; rankIdx < n; rankIdx++)
                counts[ids[rankIdx]][rankIdx]++;
        }

        var result = new HeartpickRankBand[n];
        double lowThreshold = 0.1 * samples.Length;
        double highThreshold = 0.9 * samples.Length;

        for (int i = 0; i < n; i++)
        {
            var row = counts[i];
            int j = 0;
            int total = row[0];
            while (total <= lowThreshold && j + 1 < n)
                total += row[++j];
            int low = j + 1;

            while (total <= highThreshold && j + 1 < n)
                total += row[++j];
            int high = j + 1;

            result[i] = new HeartpickRankBand(low, high);
        }

        return result;
    }

    public static double Sharpness(IReadOnlyList<HeartpickLogEntry> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var rows = new List<HeartpickLogEntry>();
        foreach (var e in log)
        {
            if (e.Kind == HeartpickLogKind.Best
                && e.Forecast is not null
                && e.Forecast.Count == e.Ids.Count
                && e.Best is not null)
            {
                rows.Add(e);
            }
        }

        if (rows.Count < 6)
            return 1.0;

        double b = 1.0;
        for (int k = 0; k < 6; k++)
        {
            double g = 5.0 * (b - 1.0);
            double h = 5.0;
            foreach (var row in rows)
            {
                var x = row.Forecast!;
                int m = x.Count;
                double sum = 0.0;
                var z = new double[m];
                for (int i = 0; i < m; i++)
                {
                    z[i] = Math.Exp(x[i] * b);
                    sum += z[i];
                }

                double mean = 0.0;
                for (int i = 0; i < m; i++)
                    mean += x[i] * z[i] / sum;

                int bestIdx = row.Ids.IndexOf(row.Best!);
                if (bestIdx >= 0 && bestIdx < m)
                    g += mean - x[bestIdx];

                for (int i = 0; i < m; i++)
                {
                    double diff = x[i] - mean;
                    h += z[i] * diff * diff / sum;
                }
            }

            b = Math.Max(0.65, Math.Min(1.9, b - g / h));
        }

        return b;
    }

    public static double[] Forecast(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model,
        IReadOnlyList<string> ids)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(ids);

        double denom = ids.Count == 2 ? 0.37 : 0.43;
        var raw = new double[ids.Count];
        double high = double.NegativeInfinity;
        for (int i = 0; i < ids.Count; i++)
        {
            int idx = state.Pool.IndexOf(ids[i]);
            double val = (idx >= 0 ? model.Scores[idx] : 0.0) / denom;
            raw[i] = val;
            if (val > high)
                high = val;
        }

        for (int i = 0; i < raw.Length; i++)
            raw[i] -= high;

        return raw;
    }

    public static HeartpickShortlistResult Shortlist(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);

        int pin = state.Pin is null ? -1 : state.Pool.IndexOf(state.Pin);
        if (pin < 0 || !Active(state))
            return new HeartpickShortlistResult(model.Order, model.Hits, model.Miss, -1);

        var order = new int[model.Order.Length];
        order[0] = pin;
        int pos = 1;
        foreach (int i in model.Order)
        {
            if (i != pin)
                order[pos++] = i;
        }

        var hits = new double[order.Length];
        hits[pin] = 1.0;
        var topDraws = model.TopDraws;
        double invDraws = topDraws.Length > 0 ? 1.0 / topDraws.Length : 0.0;
        int seatsLeftInit = model.K - 1;

        if (seatsLeftInit > 0)
        {
            foreach (var draw in topDraws)
            {
                int left = seatsLeftInit;
                foreach (int i in draw)
                {
                    if (i != pin)
                    {
                        hits[i] += invDraws;
                        if (--left == 0)
                            break;
                    }
                }
            }
        }

        double hitSum = 0.0;
        int limit = Math.Min(model.K, order.Length);
        for (int i = 0; i < limit; i++)
            hitSum += hits[order[i]];

        return new HeartpickShortlistResult(order, hits, model.K - hitSum, pin);
    }

    public static IReadOnlyList<string> Focus(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model,
        int width)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);

        var pool = state.Pool;
        var log = state.Log;
        var first = model.First;
        var s = model.Scores;
        int k = model.K;
        var times = model.Times;
        var cov = model.Covariance;
        var diagonal = model.Diagonal;

        var sl = Shortlist(state, model);
        var order = sl.Order;
        var hits = sl.Hits;
        int pin = sl.PinIndex;

        int t = log.Count - 2 * ((pool.Count + 3) / 4);
        var rng = new HeartpickRng(unchecked(state.Seed + log.Count * 3347 + 913));

        var last = log.Count >= 1 ? log[^1].Ids : null;
        var pen = log.Count >= 2 ? log[^2].Ids : null;
        double beta = Sharpness(log);
        bool leader = pin < 0 && t % 4 == 0 && order.Length > 0 && first[order[0]] < 0.86;
        bool explore = t % 4 == 2 || times.Any(static v => v == 0);

        var recent = new HashSet<string>(StringComparer.Ordinal);
        int recentStart = Math.Max(0, log.Count - 12);
        for (int idx = recentStart; idx < log.Count; idx++)
        {
            var e = log[idx];
            if (e.Ids.Count == width)
                recent.Add(CanonicalGroupKey(e.Ids));
        }

        var weights = new List<FocusCandidate>(order.Length);
        for (int rank = 0; rank < order.Length; rank++)
        {
            int i = order[rank];
            double p = hits[i];
            double f = first[i];
            double sd = Math.Sqrt(cov is not null ? cov[i][i] : 1.0 / diagonal[i]);
            double attention = leader
                ? f * (1.0 - f) + 0.14 * p * (1.0 - p)
                : p * (1.0 - p) + 0.035 * f * (1.0 - f);

            string id = pool[i];
            double cool = last is not null && last.Contains(id)
                ? 0.18
                : pen is not null && pen.Contains(id)
                    ? 0.76
                    : 1.0;

            double val = (attention + 0.001) * sd * cool * (0.94 + 0.12 * rng.NextDouble());
            weights.Add(new FocusCandidate(i, rank, sd, cool, val));
        }

        var eligible = weights.Where(c => c.Index != pin).ToList();
        var outsider = eligible.Where(c => c.Rank >= k).ToList();
        var picked = new List<int>(width);

        for (int j = 0; j < width; j++)
        {
            bool sample = explore && j == width - 1;
            double best = double.NegativeInfinity;
            int chosen = -1;

            var poolToTry = sample && outsider.Any(c => !picked.Contains(c.Index))
                ? outsider
                : eligible;

            foreach (var c in poolToTry)
            {
                int i = c.Index;
                if (picked.Contains(i))
                    continue;

                double value = c.BaseValue;
                if (sample)
                {
                    double u1 = rng.NextDouble();
                    double u2 = rng.NextDouble();
                    double noisy = s[i] + c.Sd * Math.Sqrt(-2.0 * Math.Log(1.0 - u1)) * Math.Cos(2.0 * Math.PI * u2);
                    value = (times[i] != 0 ? 0.0 : 100.0) + Math.Exp(Math.Min(7.0, noisy)) * c.Cool;
                }
                else if (j == 0 && c.Rank < k)
                {
                    value *= 1.8;
                }
                else if (j == 1 && ((leader && c.Rank < k) || (!leader && c.Rank >= k)))
                {
                    value *= 1.9;
                }

                foreach (int a in picked)
                {
                    value /= 1.0 + 0.21 * model.GetPairCount(i, a);
                    if (!sample)
                        value /= 1.0 + 0.13 * beta * Math.Abs(s[i] - s[a]);
                }

                if (j == width - 1)
                {
                    var group = new List<string>(picked.Count + 1);
                    foreach (int pIdx in picked)
                        group.Add(pool[pIdx]);
                    group.Add(pool[i]);
                    if (recent.Contains(CanonicalGroupKey(group)))
                        value *= 0.04;
                }

                if (value > best)
                {
                    best = value;
                    chosen = i;
                }
            }

            if (chosen < 0)
                break;
            picked.Add(chosen);
        }

        var chosenIds = new string[picked.Count];
        for (int i = 0; i < picked.Count; i++)
            chosenIds[i] = pool[picked[i]];
        return Shuffle(chosenIds, ref rng);
    }

    public static IReadOnlyList<string> Select(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model,
        int width)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);

        if (Active(state))
            return Focus(state, model, width);

        var pool = state.Pool;
        var log = state.Log;
        int n = pool.Count;
        var s = model.Scores;
        var cov = model.Covariance;
        var times = model.Times;
        var diagonal = model.Diagonal;

        var rng = new HeartpickRng(unchecked(state.Seed + log.Count * 3347));
        var last = log.Count >= 1 ? log[^1].Ids : null;
        var pen = log.Count >= 2 ? log[^2].Ids : null;

        var weights = new double[n];
        if (state.Mode == HeartpickMode.Full)
        {
            Array.Fill(weights, 1.0);
        }
        else
        {
            var hits = model.Hits;
            for (int i = 0; i < n; i++)
                weights[i] = 0.018 + Math.Pow(hits[i], 0.84) * (1.0 - hits[i]);
        }

        double sampleRate = Math.Min(1.0, 32.0 / Math.Max(1, n));
        var options = new List<(int I, int J, double Value)>();
        const double invScaleSq = 1.0 / (0.42 * 0.42);

        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (cov is null && rng.NextDouble() > sampleRate)
                    continue;

                double p = 1.0 / (1.0 + Math.Exp((s[i] - s[j]) / 0.42));
                double f = p * (1.0 - p) * invScaleSq;
                double value = 0.0;

                if (cov is not null)
                {
                    for (int kk = 0; kk < n; kk++)
                    {
                        double diff = cov[kk][i] - cov[kk][j];
                        value += weights[kk] * diff * diff;
                    }
                    value *= f / (1.0 + f * (cov[i][i] + cov[j][j] - 2.0 * cov[i][j]));
                }
                else
                {
                    double a = 1.0 / diagonal[i];
                    double b = 1.0 / diagonal[j];
                    value = f * (weights[i] * a * a + weights[j] * b * b) / (1.0 + f * (a + b));
                }

                value /= 1.0 + 0.40 * model.GetPairCount(i, j);

                string idI = pool[i];
                if (last is not null && last.Contains(idI)) value *= 0.19;
                if (pen is not null && pen.Contains(idI)) value *= 0.77;
                if (times[i] == 0) value *= 1.6;

                string idJ = pool[j];
                if (last is not null && last.Contains(idJ)) value *= 0.19;
                if (pen is not null && pen.Contains(idJ)) value *= 0.77;
                if (times[j] == 0) value *= 1.6;

                options.Add((i, j, value * (0.97 + 0.06 * rng.NextDouble())));
            }
        }

        var picks = new List<int>(width);
        while (picks.Count < width)
        {
            double best = -1.0;
            int bestX = -1;
            int bestY = -1;
            foreach (var (i, j, v) in options)
            {
                if (v > best && !picks.Contains(i) && !picks.Contains(j))
                {
                    best = v;
                    bestX = i;
                    bestY = j;
                }
            }
            if (best < 0.0)
                break;
            picks.Add(bestX);
            picks.Add(bestY);
        }

        var resultIds = new string[picks.Count];
        for (int i = 0; i < picks.Count; i++)
            resultIds[i] = pool[picks[i]];
        return Shuffle(resultIds, ref rng);
    }

    public static IReadOnlyList<string> RefinePair(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);

        var pool = state.Pool;
        var log = state.Log;
        var pin = state.Pin;
        var s = model.Scores;
        var cov = model.Covariance;
        var diagonal = model.Diagonal;
        var bands = model.Bands;
        var hits = model.Hits;
        var times = model.Times;

        var eligible = new List<int>(model.Order.Length);
        foreach (int i in model.Order)
        {
            if (!string.Equals(pool[i], pin, StringComparison.Ordinal))
                eligible.Add(i);
        }

        var seen = eligible.Where(i => times[i] > 0).ToList();
        List<int> candidates;
        if (state.Refine?.Ids is { Count: > 0 } refineIds)
        {
            var refineSet = new HashSet<string>(refineIds, StringComparer.Ordinal);
            candidates = eligible.Where(i => refineSet.Contains(pool[i])).ToList();
        }
        else
        {
            candidates = seen.Count >= 2 ? seen : eligible;
        }

        var rng = new HeartpickRng(unchecked(state.Seed + log.Count * 3347 + 531));
        var repeats = new HashSet<(string, string)>();
        var recent = new HashSet<(string, string)>();
        var used = new HashSet<(string, string)>();
        var cool = new Dictionary<string, double>(StringComparer.Ordinal);
        var interested = new HashSet<string>(StringComparer.Ordinal);
        int refineStart = state.Refine?.Start ?? int.MaxValue;

        for (int k = 0; k < log.Count; k++)
        {
            var e = log[k];
            if (e.Best is not null)
                interested.Add(e.Best);
            if (e.Feeling == HeartpickFeeling.Like)
            {
                foreach (var id in e.Ids)
                    interested.Add(id);
            }
            if (e.Ids.Count == 2)
            {
                var pair = CanonicalPairKey(e.Ids[0], e.Ids[1]);
                if (k >= refineStart)
                    used.Add(pair);
                if (e.Refine == true || e.Kind == HeartpickLogKind.Tie || e.Kind == HeartpickLogKind.Skip)
                    repeats.Add(pair);
                if (k >= log.Count - 8)
                    recent.Add(pair);
            }
            if (k >= log.Count - 4)
            {
                double coolFactor = k == log.Count - 1 ? 0.09 : k == log.Count - 2 ? 0.45 : 0.85;
                foreach (var id in e.Ids)
                    cool[id] = coolFactor;
            }
        }

        var weights = new double[candidates.Count];
        for (int c = 0; c < candidates.Count; c++)
        {
            int i = candidates[c];
            double bandWidth = (double)(bands[i].High - bands[i].Low) / Math.Max(1, pool.Count);
            double boundary = 4.0 * hits[i] * (1.0 - hits[i]);
            string id = pool[i];
            double interestFactor = interested.Contains(id) ? 1.0 : 0.62;
            double coolFactor = cool.TryGetValue(id, out double cf) ? cf : 1.0;
            weights[c] = (0.3 + bandWidth + 0.55 * boundary) * interestFactor * coolFactor;
        }

        double best = -1.0;
        string[]? answer = null;
        const double fourSigmaSq = 4.0 * 0.37 * 0.37;

        for (int a = 1; a < candidates.Count; a++)
        {
            for (int b = 0; b < a; b++)
            {
                int i = candidates[a];
                int j = candidates[b];
                string u = pool[i];
                string v = pool[j];

                double variance = cov is not null
                    ? cov[i][i] + cov[j][j] - 2.0 * cov[i][j]
                    : 1.0 / diagonal[i] + 1.0 / diagonal[j];
                double gap = Math.Abs(s[i] - s[j]);
                double z = gap / Math.Sqrt(Math.Max(1e-9, variance));
                double p = 1.0 / (1.0 + Math.Exp(1.7 * z));
                double gain = variance / (variance + fourSigmaSq);
                double value = 4.0 * p * (1.0 - p) * gain * Math.Sqrt(weights[a] * weights[b])
                    / (1.0 + 0.38 * model.GetPairCount(i, j));

                var pair = CanonicalPairKey(u, v);
                if (used.Contains(pair))
                    continue;
                if (recent.Contains(pair))
                    value *= 0.001;
                else if (repeats.Contains(pair))
                    value *= 0.12;

                value *= 0.99 + 0.02 * rng.NextDouble();
                if (value > best)
                {
                    best = value;
                    answer = [u, v];
                }
            }
        }

        if (answer is null)
        {
            return candidates.Count >= 2
                ? [pool[candidates[0]], pool[candidates[1]]]
                : [];
        }

        return Shuffle(answer, ref rng);
    }

    public static IReadOnlyList<string> Next(
        HeartpickRoundRecord state,
        HeartpickInferenceModel model,
        IReadOnlyList<string>? scheduled = null,
        bool duel = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(model);

        if (state.Refine is not null)
            return RefinePair(state, model);
        return scheduled ?? Select(state, model, duel ? 2 : 4);
    }

    public static IReadOnlyList<HeartpickStandingRow> Standings(
        HeartpickRoundRecord state,
        HeartpickCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        var rated = new HashSet<string>(StringComparer.Ordinal);
        if (state.Confirmed is not null)
        {
            foreach (var id in state.Confirmed)
                rated.Add(id);
        }
        else if (state.Light?.Kept is not null)
        {
            foreach (var id in state.Light.Kept)
                rated.Add(id);
        }

        foreach (var e in state.Log)
        {
            if (e.Kind == HeartpickLogKind.Skip)
                continue;
            foreach (var id in e.Ids)
                rated.Add(id);
        }

        var filteredPool = new List<string>(state.Pool.Count);
        foreach (var id in state.Pool)
        {
            if (rated.Contains(id))
                filteredPool.Add(id);
        }

        if (filteredPool.Count == 0)
            return [];

        var subState = new HeartpickRoundRecord
        {
            Pool = filteredPool,
            Seed = state.Seed,
            Mode = state.Mode,
            Policy = state.Policy,
            PolicyFrom = state.PolicyFrom,
            Log = state.Log,
            Type = state.Type,
            Start = state.Start,
            End = state.End,
            Finished = state.Finished,
            Pin = state.Pin,
            Confirmed = state.Confirmed,
            Refine = state.Refine,
            Light = state.Light,
            CatalogRevision = state.CatalogRevision
        };

        var m = Infer(subState);
        var confirmedSet = state.Confirmed is null
            ? null
            : new HashSet<string>(state.Confirmed, StringComparer.Ordinal);

        int Priority(int idx)
        {
            string id = filteredPool[idx];
            if (string.Equals(id, state.Pin, StringComparison.Ordinal))
                return 2;
            if (confirmedSet is not null && confirmedSet.Contains(id))
                return 1;
            return 0;
        }

        // LINQ OrderByDescending is guaranteed stable, preserving m.Order within each priority tier.
        var ordered = m.Order.OrderByDescending(Priority).ToArray();
        HeartpickRankBand[]? bands = null;

        var rows = new List<HeartpickStandingRow>(ordered.Length);
        int rank = 0;
        for (int j = 0; j < ordered.Length; j++)
        {
            int i = ordered[j];
            if (j == 0)
            {
                rank = 1;
            }
            else
            {
                int prev = ordered[j - 1];
                if (Priority(i) != Priority(prev) || m.Scores[prev] - m.Scores[i] > 0.0001)
                    rank = j + 1;
            }

            string id = filteredPool[i];
            string displayName = catalog is not null ? catalog.GetDisplayName(id) : id;
            int? legacyIndex = catalog is not null && catalog.TryGetByStableId(id, out var entry)
                ? entry.LegacyV1Index
                : null;

            double? score = m.Times[i] > 0 ? m.Scores[i] : null;
            HeartpickRankBand? range = null;
            if (m.Times[i] > 0)
            {
                bands ??= m.Bands;
                range = bands[i];
            }

            rows.Add(new HeartpickStandingRow(rank, id, displayName, score, range, legacyIndex));
        }

        return rows;
    }

    /// <summary>
    /// Reconstructs missing forecast vectors on an imported draft by replaying prefix states in order.
    /// Does not mutate the input record.
    /// </summary>
    public static HeartpickRoundRecord ReplayMissingForecasts(
        HeartpickRoundRecord state,
        out int replayedCount)
    {
        ArgumentNullException.ThrowIfNull(state);
        replayedCount = 0;

        var result = state.Clone();
        var prefixLog = new List<HeartpickLogEntry>(result.Log.Count);
        var prefixState = new HeartpickRoundRecord
        {
            Pool = result.Pool,
            Seed = result.Seed,
            Mode = result.Mode,
            Policy = result.Policy,
            PolicyFrom = result.PolicyFrom,
            Log = prefixLog,
            Type = result.Type,
            Start = result.Start,
            End = result.End,
            Finished = false,
            Pin = result.Pin,
            Confirmed = result.Confirmed,
            Refine = result.Refine,
            Light = result.Light,
            CatalogRevision = result.CatalogRevision
        };

        for (int k = 0; k < result.Log.Count; k++)
        {
            var entry = result.Log[k];
            bool needsForecast = (entry.Forecast is null || entry.Forecast.Count != entry.Ids.Count)
                && Active(prefixState)
                && entry.Refine != true;

            if (needsForecast)
            {
                var model = Infer(prefixState);
                entry.Forecast = [.. Forecast(prefixState, model, entry.Ids)];
                replayedCount++;
            }

            prefixLog.Add(entry);
        }

        return result;
    }

    public static HeartpickRoundRecord ReplayMissingForecasts(HeartpickRoundRecord state)
        => ReplayMissingForecasts(state, out _);

    private readonly record struct FocusCandidate(int Index, int Rank, double Sd, double Cool, double BaseValue);

    private static double[][] CreateIdentityMatrix(int n)
    {
        var m = new double[n][];
        for (int i = 0; i < n; i++)
        {
            var row = new double[n];
            row[i] = 1.0;
            m[i] = row;
        }
        return m;
    }

    private static double[][] Cholesky(double[][] a)
    {
        int n = a.Length;
        var l = new double[n][];
        for (int i = 0; i < n; i++)
            l[i] = new double[n];

        for (int i = 0; i < n; i++)
        {
            var li = l[i];
            var ai = a[i];
            for (int j = 0; j <= i; j++)
            {
                var lj = l[j];
                double v = ai[j];
                for (int k = 0; k < j; k++)
                    v -= li[k] * lj[k];
                li[j] = i == j ? Math.Sqrt(Math.Max(1e-10, v)) : v / lj[j];
            }
        }

        return l;
    }

    private static double[] SolveCholesky(double[][] l, double[] b)
    {
        int n = b.Length;
        var x = new double[n];
        Array.Copy(b, x, n);

        for (int i = 0; i < n; i++)
        {
            var li = l[i];
            double sum = x[i];
            for (int j = 0; j < i; j++)
                sum -= x[j] * li[j];
            x[i] = sum / li[i];
        }

        for (int i = n - 1; i >= 0; i--)
        {
            double sum = x[i];
            for (int j = i + 1; j < n; j++)
                sum -= x[j] * l[j][i];
            x[i] = sum / l[i][i];
        }

        return x;
    }

    private static string CanonicalGroupKey(IReadOnlyList<string> ids)
    {
        var copy = new string[ids.Count];
        for (int i = 0; i < ids.Count; i++)
            copy[i] = ids[i];
        Array.Sort(copy, StringComparer.Ordinal);
        return string.Join('/', copy);
    }

    private static (string, string) CanonicalPairKey(string a, string b)
        => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
}
