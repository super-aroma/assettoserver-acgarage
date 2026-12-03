using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;

namespace AssettoServer.Server.Navi;

/// <summary>
/// Turns the lanes of the AI spline into a <see cref="RoadGraph"/>.
/// <list type="number">
/// <item>Chains: the lane files (runs of points whose NextId is the next id). Junctions, ConnectEnd and closed loops
/// are links between chains.</item>
/// <item>Side by side: for every point the nearest point of each other lane that runs the same way at the same
/// height, no farther than the AI looks for the next lane (AiParams.LaneWidthMeters and 2 m). This is geometry, not
/// LeftId/RightId: it also sees lanes that overlap (the start of an exit, the end of an on-ramp), which are the same
/// road for a driver.</item>
/// <item>Cuts: the lanes of a road are cut where a link leaves or arrives at one of them and where the set of lanes
/// of the road changes (a lane comes alongside or goes away), all of them at the same place.</item>
/// <item>Edges: pieces that run side by side for their whole length are one edge. Edges are connected the way their
/// lanes are; where edges meet is a node.</item>
/// </list>
/// So an exit is: a lane more for the length of its taper, then a diverge at the gore; an on-ramp is a merge where
/// it comes alongside, then a lane less where it ends. Lane files that overlap or follow each other are one lane.
/// Nothing here was run on a real track yet: the distances below are the ones to tune when it is.
/// </summary>
public sealed class RoadGraphBuilder
{
    /// <summary>A road that ends within this distance is a stub (an exit that leaves the map), not a way to somewhere</summary>
    public const float StubMeters = 1500;

    private const int PartnerSlots = 4;
    // Lanes side by side that are looked at as one road
    private const int MaxLanes = 12;
    private const float MaxHeightDifference = 2.5f;
    // Side by side means the same direction: cos of the angle between the lanes
    private const float MinDirectionCos = 0.8f;
    // A neighbour missing for less than this is still a neighbour (lanes wobbling around the distance limit)
    private const float GapMeters = 25;
    // Lanes that are close for less than this only cross or touch
    private const float MinRunMeters = 12;
    // No second cut this close to another one where a neighbour appears or goes away (the place is not sharp)
    private const float NeighbourSnapMeters = 8;
    // Share of a piece's points that must be beside the other piece, both ways, to be one edge
    private const float SideBySideShare = 0.6f;

    private readonly int _n;
    private readonly Vector3[] _pos;
    private readonly int[] _next;
    private readonly float _laneWidth;
    private readonly float _sideIn;
    private readonly float _sideOut;

    private readonly int[] _chainOf;
    private readonly List<int> _chainFirst = [];
    private readonly bool[] _cut;
    private readonly List<(int From, int To)> _links = [];
    private readonly float[] _dirX;
    private readonly float[] _dirZ;
    private readonly int[] _partner;
    private readonly float[] _partnerDistance;
    private readonly byte[] _active;
    private float _spacing = 1;
    private float _linkSnap = 2.5f;
    private PointGrid _grid = PointGrid.Empty;

    public static RoadGraph Build(AiSpline spline, float laneWidth) => Build(spline.Points, spline.Junctions, laneWidth);

    public static RoadGraph Build(ReadOnlySpan<SplinePoint> points, ReadOnlySpan<SplineJunction> junctions, float laneWidth)
    {
        var stopwatch = Stopwatch.StartNew();
        var builder = new RoadGraphBuilder(points, junctions, laneWidth);
        return builder.Run(stopwatch);
    }

    private RoadGraphBuilder(ReadOnlySpan<SplinePoint> points, ReadOnlySpan<SplineJunction> junctions, float laneWidth)
    {
        _n = points.Length;
        _laneWidth = Math.Max(2, laneWidth);
        // As far as AdjacentLaneDetector looks for the next lane (a lane width and 2 m); a metre more to stay beside
        _sideIn = _laneWidth + 2;
        _sideOut = _laneWidth + 3;
        _pos = new Vector3[_n];
        _next = new int[_n];
        _chainOf = new int[_n];
        _cut = new bool[_n + 1];
        _dirX = new float[_n];
        _dirZ = new float[_n];
        _partner = new int[_n * PartnerSlots];
        _partnerDistance = new float[_n * PartnerSlots];
        _active = new byte[_n];

        for (int i = 0; i < _n; i++)
        {
            _pos[i] = points[i].Position;
            int next = points[i].NextId;
            _next[i] = (uint)next < (uint)_n && next != i ? next : -1;
        }

        FindChains();
        FindLinks(junctions);
    }

    private RoadGraph Run(Stopwatch stopwatch)
    {
        if (_n == 0) return new RoadGraph { LaneWidth = _laneWidth };

        FindDirections();
        FindPartners();
        FindRuns();
        CutRoads();
        return Assemble(stopwatch);
    }

    private int ChainLast(int chain) => chain + 1 < _chainFirst.Count ? _chainFirst[chain + 1] - 1 : _n - 1;

    private float Step(int a, int b) => Vector3.Distance(_pos[a], _pos[b]);

    private void FindChains()
    {
        for (int i = 0; i < _n; i++)
        {
            if (i == 0 || _next[i - 1] != i)
            {
                _chainFirst.Add(i);
                _cut[i] = true;
            }

            _chainOf[i] = _chainFirst.Count - 1;
        }

        _cut[_n] = true;
    }

    /// <summary>Junctions, ConnectEnd and the closing of loops: where a car can go other than to the next point of its lane file</summary>
    private void FindLinks(ReadOnlySpan<SplineJunction> junctions)
    {
        var seen = new HashSet<long>();

        void Add(int from, int to)
        {
            if (!seen.Add(((long)from << 32) | (uint)to)) return;
            _links.Add((from, to));
            // The lane piece ends at 'from' and one starts at 'to'
            _cut[to] = true;
            _cut[from + 1] = true;
        }

        for (int i = 0; i < _n; i++)
        {
            if (_next[i] >= 0 && _next[i] != i + 1) Add(i, _next[i]);
        }

        foreach (ref readonly var junction in junctions)
        {
            int from = junction.StartPointId, to = junction.EndPointId;
            if ((uint)from >= (uint)_n || (uint)to >= (uint)_n || from == to || _next[from] == to) continue;
            Add(from, to);
        }
    }

    private void FindDirections()
    {
        double length = 0;
        int steps = 0;
        for (int chain = 0; chain < _chainFirst.Count; chain++)
        {
            int first = _chainFirst[chain], last = ChainLast(chain);
            for (int i = first; i <= last; i++)
            {
                int a = i < last ? i : i - 1;
                if (a < first) continue;
                float dx = _pos[a + 1].X - _pos[a].X, dz = _pos[a + 1].Z - _pos[a].Z;
                float l = MathF.Sqrt(dx * dx + dz * dz);
                if (l > 1e-4f)
                {
                    _dirX[i] = dx / l;
                    _dirZ[i] = dz / l;
                }

                if (i < last)
                {
                    length += l;
                    steps++;
                }
            }
        }

        _spacing = steps > 0 ? (float)(length / steps) : 1;
        _linkSnap = Math.Max(2.5f, 1.5f * _spacing);
    }

    /// <summary>For every point: the nearest point of up to four other lanes beside it, with the sideways distance</summary>
    private void FindPartners()
    {
        Array.Fill(_partner, -1);
        float search = _sideOut + Math.Max(3, _spacing);
        float searchSquared = search * search;
        _grid = new PointGrid(_pos, Math.Max(8, search));

        // Beside means level with the other lane's point, not past the end of that lane
        float level = Math.Max(1.5f, 1.5f * _spacing);

        Span<int> slotPoint = stackalloc int[PartnerSlots];
        Span<int> slotChain = stackalloc int[PartnerSlots];
        Span<float> slotSquared = stackalloc float[PartnerSlots];

        for (int i = 0; i < _n; i++)
        {
            float dx = _dirX[i], dz = _dirZ[i];
            if (dx == 0 && dz == 0) continue;

            var p = _pos[i];
            int chain = _chainOf[i];
            int used = 0;
            var (cx, cz) = _grid.CellOf(p);
            for (int ox = -1; ox <= 1; ox++)
            for (int oz = -1; oz <= 1; oz++)
            {
                foreach (int j in _grid.Cell(cx + ox, cz + oz))
                {
                    int other = _chainOf[j];
                    if (other == chain) continue;
                    var q = _pos[j];
                    float ex = q.X - p.X, ez = q.Z - p.Z;
                    float squared = ex * ex + ez * ez;
                    if (squared > searchSquared || MathF.Abs(q.Y - p.Y) > MaxHeightDifference) continue;
                    if (dx * _dirX[j] + dz * _dirZ[j] < MinDirectionCos) continue;

                    int slot = -1;
                    for (int k = 0; k < used; k++)
                    {
                        if (slotChain[k] == other) slot = k;
                    }

                    if (slot >= 0)
                    {
                        if (squared >= slotSquared[slot]) continue;
                    }
                    else if (used < PartnerSlots)
                    {
                        slot = used++;
                    }
                    else
                    {
                        slot = 0;
                        for (int k = 1; k < PartnerSlots; k++)
                        {
                            if (slotSquared[k] > slotSquared[slot]) slot = k;
                        }

                        if (squared >= slotSquared[slot]) continue;
                    }

                    slotChain[slot] = other;
                    slotPoint[slot] = j;
                    slotSquared[slot] = squared;
                }
            }

            int stored = 0;
            for (int k = 0; k < used; k++)
            {
                int j = slotPoint[k];
                float ahead = (p.X - _pos[j].X) * _dirX[j] + (p.Z - _pos[j].Z) * _dirZ[j];
                if (MathF.Abs(ahead) > Math.Max(level, 0.75f * StepAt(j))) continue;
                float distance = SidewaysDistance(p, j);
                if (distance > _sideOut) continue;
                _partner[i * PartnerSlots + stored] = slotPoint[k];
                _partnerDistance[i * PartnerSlots + stored] = distance;
                stored++;
            }
        }
    }

    /// <summary>Distance from a point to the next one of its lane file (to the one before for the last)</summary>
    private float StepAt(int j)
    {
        int chain = _chainOf[j];
        if (j < ChainLast(chain)) return Step(j, j + 1);
        return j > _chainFirst[chain] ? Step(j - 1, j) : 0;
    }

    /// <summary>Distance in x/z from a position to the lane around one of its points (the points are a metre or more apart)</summary>
    private float SidewaysDistance(Vector3 p, int j)
    {
        int chain = _chainOf[j];
        float best = float.MaxValue;
        if (j > _chainFirst[chain]) best = SegmentDistance(p, _pos[j - 1], _pos[j]);
        if (j < ChainLast(chain)) best = Math.Min(best, SegmentDistance(p, _pos[j], _pos[j + 1]));
        if (best == float.MaxValue)
        {
            float ex = _pos[j].X - p.X, ez = _pos[j].Z - p.Z;
            best = MathF.Sqrt(ex * ex + ez * ez);
        }

        return best;
    }

    private static float SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
    {
        float abx = b.X - a.X, abz = b.Z - a.Z;
        float apx = p.X - a.X, apz = p.Z - a.Z;
        float lengthSquared = abx * abx + abz * abz;
        float t = lengthSquared > 1e-9f ? Math.Clamp((apx * abx + apz * abz) / lengthSquared, 0, 1) : 0;
        float ex = apx - abx * t, ez = apz - abz * t;
        return MathF.Sqrt(ex * ex + ez * ez);
    }

    private sealed class NeighbourRun
    {
        public int Chain;
        public int Start;
        public int Last;
        public double StartAt;
        public double LastAt;
    }

    /// <summary>
    /// Along every lane: the stretches where another lane is beside it. One starts when the lane comes within a lane
    /// width and 2 m and lasts until it is a metre farther away than that for more than <see cref="GapMeters"/>;
    /// shorter stretches than <see cref="MinRunMeters"/> don't count.
    /// </summary>
    private void FindRuns()
    {
        var runs = new List<NeighbourRun>();

        void Close(NeighbourRun run)
        {
            if (run.LastAt - run.StartAt < MinRunMeters) return;
            int known = -1, knownAt = -1;
            for (int x = run.Start; x <= run.Last; x++)
            {
                int free = -1;
                bool found = false;
                for (int k = 0; k < PartnerSlots; k++)
                {
                    int j = _partner[x * PartnerSlots + k];
                    if (j < 0)
                    {
                        free = k;
                        break;
                    }

                    if (_chainOf[j] != run.Chain) continue;
                    _active[x] |= (byte)(1 << k);
                    known = j;
                    knownAt = x;
                    found = true;
                }

                // In a gap the neighbour is still there: as far along its lane as this lane is from where it was last seen
                if (found || free < 0 || known < 0) continue;
                _partner[x * PartnerSlots + free] = Math.Min(ChainLast(_chainOf[known]), known + x - knownAt);
                _partnerDistance[x * PartnerSlots + free] = _sideOut;
                _active[x] |= (byte)(1 << free);
            }
        }

        for (int chain = 0; chain < _chainFirst.Count; chain++)
        {
            int first = _chainFirst[chain], last = ChainLast(chain);
            runs.Clear();
            double at = 0;
            for (int i = first; i <= last; i++)
            {
                if (i > first) at += Step(i - 1, i);
                for (int k = 0; k < PartnerSlots; k++)
                {
                    int j = _partner[i * PartnerSlots + k];
                    if (j < 0) break;
                    int other = _chainOf[j];
                    NeighbourRun? run = null;
                    foreach (var r in runs)
                    {
                        if (r.Chain == other) run = r;
                    }

                    if (run != null)
                    {
                        run.Last = i;
                        run.LastAt = at;
                    }
                    else if (_partnerDistance[i * PartnerSlots + k] <= _sideIn)
                    {
                        runs.Add(new NeighbourRun { Chain = other, Start = i, Last = i, StartAt = at, LastAt = at });
                    }
                }

                for (int r = runs.Count - 1; r >= 0; r--)
                {
                    if (at - runs[r].LastAt <= GapMeters) continue;
                    Close(runs[r]);
                    runs.RemoveAt(r);
                }
            }

            foreach (var run in runs) Close(run);
        }
    }

    /// <summary>A cut (or the end of the lane file) within <paramref name="meters"/> of the point, along its lane</summary>
    private bool HasCutNear(int x, float meters)
    {
        int chain = _chainOf[x];
        int first = _chainFirst[chain], last = ChainLast(chain);
        float distance = 0;
        for (int y = x; y >= first; y--)
        {
            if (_cut[y]) return true;
            distance += Step(y - 1, y);
            if (distance > meters) break;
        }

        distance = 0;
        for (int y = x + 1;; y++)
        {
            if (y > last) return true;
            distance += Step(y - 1, y);
            if (distance > meters) break;
            if (_cut[y]) return true;
        }

        return false;
    }

    /// <summary>
    /// The lanes of the road at a point: the point itself, the points beside it, the points beside those and so on
    /// (one per lane). Returns how many were written to <paramref name="members"/>.
    /// </summary>
    private int CrossSection(int point, Span<int> members)
    {
        int count = 0;
        members[count++] = point;
        for (int m = 0; m < count; m++)
        {
            int x = members[m];
            if (_active[x] == 0) continue;
            for (int k = 0; k < PartnerSlots; k++)
            {
                int j = _partner[x * PartnerSlots + k];
                if (j < 0) break;
                if ((_active[x] & (1 << k)) == 0) continue;

                bool known = false;
                for (int o = 0; o < count; o++)
                {
                    if (_chainOf[members[o]] == _chainOf[j]) known = true;
                }

                if (!known && count < members.Length) members[count++] = j;
            }
        }

        return count;
    }

    /// <summary>
    /// The lanes of one road are cut at the same places. A cut from a link (exact) cuts every lane of the road there.
    /// Elsewhere a lane is cut where the set of lanes of its road changes: a lane comes alongside or goes away,
    /// anywhere across the road. That place is not sharp, so not within <see cref="NeighbourSnapMeters"/> of a cut.
    /// </summary>
    private void CutRoads()
    {
        Span<int> members = stackalloc int[MaxLanes];

        void Cut(int x)
        {
            if (x > 0 && x < _n && !_cut[x] && !HasCutNear(x, _linkSnap)) _cut[x] = true;
        }

        var exact = new List<int>();
        for (int b = 0; b <= _n; b++)
        {
            if (_cut[b]) exact.Add(b);
        }

        foreach (int b in exact)
        {
            // The lanes beside the first point of the piece start a piece there too
            if (b < _n)
            {
                int count = CrossSection(b, members);
                for (int m = 1; m < count; m++) Cut(members[m]);
            }

            // The end of a lane file: the lanes beside its last point end a piece there
            if (b > 0 && (b == _n || _chainOf[b - 1] != _chainOf[b]))
            {
                int count = CrossSection(b - 1, members);
                for (int m = 1; m < count; m++) Cut(members[m] + 1);
            }
        }

        for (int chain = 0; chain < _chainFirst.Count; chain++)
        {
            int first = _chainFirst[chain], last = ChainLast(chain);
            ulong previous = Signature(first, members);
            for (int i = first + 1; i <= last; i++)
            {
                ulong signature = Signature(i, members);
                if (signature != previous && !_cut[i] && !HasCutNear(i, NeighbourSnapMeters)) _cut[i] = true;
                previous = signature;
            }
        }
    }

    /// <summary>Stands for the set of lane files in the cross-section of a point</summary>
    private ulong Signature(int point, Span<int> members)
    {
        if (_active[point] == 0) return 0;
        int count = CrossSection(point, members);
        ulong signature = 0;
        for (int m = 1; m < count; m++)
        {
            ulong h = (ulong)(_chainOf[members[m]] + 1) * 0x9E3779B97F4A7C15UL;
            signature += h ^ (h >> 29);
        }

        return signature;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }

        return x;
    }

    private static void Union(int[] parent, int a, int b)
    {
        a = Find(parent, a);
        b = Find(parent, b);
        if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
    }

    private RoadGraph Assemble(Stopwatch stopwatch)
    {
        // Lane pieces between the cuts
        var segmentFirst = new List<int>();
        var pointSegment = new int[_n];
        for (int i = 0; i < _n; i++)
        {
            if (_cut[i]) segmentFirst.Add(i);
            pointSegment[i] = segmentFirst.Count - 1;
        }

        int segments = segmentFirst.Count;
        var first = segmentFirst.ToArray();
        var last = new int[segments];
        for (int s = 0; s < segments; s++) last[s] = s + 1 < segments ? first[s + 1] - 1 : _n - 1;

        var edgeOfSegment = GroupSegments(pointSegment, first, last, out int edges);

        // The lanes of each edge
        var memberStart = new int[edges + 1];
        for (int s = 0; s < segments; s++) memberStart[edgeOfSegment[s] + 1]++;
        for (int e = 0; e < edges; e++) memberStart[e + 1] += memberStart[e];
        var members = new int[segments];
        var fill = new int[edges];
        for (int s = 0; s < segments; s++)
        {
            int e = edgeOfSegment[s];
            members[memberStart[e] + fill[e]++] = s;
        }

        var edgeLanes = new byte[edges];
        var edgeLine = new Vector3[edges][];
        var edgeLineDistance = new float[edges][];
        var edgeLineLevel = new byte[edges][];
        var edgeLength = new float[edges];
        var segmentLane = new byte[segments];
        var edgeEndsLeft = new byte[edges];
        var edgeEndsRight = new byte[edges];
        var raw = new List<Vector3>();
        var lateral = new List<(float Offset, int Segment)>();
        double total = 0;

        for (int e = 0; e < edges; e++)
        {
            var lanes = members.AsSpan(memberStart[e], memberStart[e + 1] - memberStart[e]);
            int reference = lanes[0];
            foreach (int s in lanes)
            {
                if (last[s] - first[s] > last[reference] - first[reference]) reference = s;
            }

            // Left to right at the middle of the edge
            int middle = (first[reference] + last[reference]) / 2;
            var direction = new Vector3(_dirX[middle], 0, _dirZ[middle]);
            lateral.Clear();
            foreach (int s in lanes) lateral.Add((RoadGraph.Lateral(direction, _pos[(first[s] + last[s]) / 2] - _pos[middle]), s));
            lateral.Sort((a, b) => b.Offset.CompareTo(a.Offset));

            int count = 0;
            float previous = float.MaxValue;
            for (int k = 0; k < lateral.Count; k++)
            {
                // Lanes on top of each other (an exit before it leaves its lane) are one lane
                if (previous - lateral[k].Offset > _laneWidth * 0.5f)
                {
                    count++;
                    previous = lateral[k].Offset;
                }

                segmentLane[lateral[k].Segment] = (byte)Math.Min(byte.MaxValue, k);
            }

            edgeLanes[e] = (byte)Math.Clamp(count, 1, byte.MaxValue);

            // Lanes that end here: nothing after them, or they run into a lane that another lane of this edge continues as
            bool Ends(int segment)
            {
                int next = _next[last[segment]];
                if (next < 0) return true;
                if (next == last[segment] + 1) return false;
                foreach (var (_, other) in lateral)
                {
                    int otherNext = _next[last[other]];
                    if (other != segment && otherNext >= 0 && pointSegment[otherNext] == pointSegment[next]) return true;
                }

                return false;
            }

            int endsLeft = 0, endsRight = 0;
            while (endsLeft < lateral.Count && Ends(lateral[endsLeft].Segment)) endsLeft++;
            while (endsRight < lateral.Count - endsLeft && Ends(lateral[lateral.Count - 1 - endsRight].Segment)) endsRight++;
            edgeEndsLeft[e] = (byte)Math.Min(byte.MaxValue, endsLeft);
            edgeEndsRight[e] = (byte)Math.Min(byte.MaxValue, endsRight);

            // Centre line: half way between the outer lanes, at the stations of the longest one
            int left = lateral[0].Segment, right = lateral[^1].Segment;
            raw.Clear();
            int span = last[reference] - first[reference];
            for (int r = 0; r <= span; r++)
            {
                float f = span > 0 ? (float)r / span : 0;
                raw.Add((At(left, f) + At(right, f)) * 0.5f);
            }

            // Up to where the next pieces start, so that the lines of consecutive edges meet
            int nextLeft = _next[last[left]], nextRight = _next[last[right]];
            if (nextLeft >= 0 || nextRight >= 0)
            {
                var a = nextLeft >= 0 ? _pos[nextLeft] : _pos[last[left]];
                var b = nextRight >= 0 ? _pos[nextRight] : _pos[last[right]];
                var end = (a + b) * 0.5f;
                if (Vector3.DistanceSquared(end, raw[^1]) > 1e-4f) raw.Add(end);
            }

            (edgeLine[e], edgeLineLevel[e]) = Polyline.Simplify(raw, RoadGraph.LevelTolerances);
            edgeLineDistance[e] = Polyline.Distances(edgeLine[e]);
            edgeLength[e] = edgeLineDistance[e][^1];
            total += edgeLength[e];
        }

        Vector3 At(int segment, float fraction) => _pos[first[segment] + (int)MathF.Round(fraction * (last[segment] - first[segment]))];

        // Edge to edge, by the lanes
        var pairs = new HashSet<long>();
        var transitions = new Dictionary<long, (int Count, int First, int Last)>();

        void Connect(int fromSegment, int toSegment)
        {
            if (!pairs.Add(((long)fromSegment << 32) | (uint)toSegment)) return;
            int x = edgeOfSegment[fromSegment], y = edgeOfSegment[toSegment];
            // Two pieces of one lane in the same edge: not a way out of it
            if (x == y && fromSegment != toSegment && _chainOf[first[fromSegment]] == _chainOf[first[toSegment]]) return;
            long key = ((long)x << 32) | (uint)y;
            int lane = segmentLane[fromSegment];
            transitions[key] = transitions.TryGetValue(key, out var t)
                ? (t.Count + 1, Math.Min(t.First, lane), Math.Max(t.Last, lane))
                : (1, lane, lane);
        }

        for (int s = 0; s < segments; s++)
        {
            int next = _next[last[s]];
            if (next >= 0) Connect(s, pointSegment[next]);
        }

        foreach (var (from, to) in _links) Connect(pointSegment[from], pointSegment[to]);

        var keys = new List<long>(transitions.Keys);
        keys.Sort();
        var outStart = new int[edges + 1];
        var outEdge = new int[keys.Count];
        var outLaneCount = new byte[keys.Count];
        var outLaneFirst = new byte[keys.Count];
        var outLaneLast = new byte[keys.Count];
        var inStart = new int[edges + 1];
        for (int i = 0; i < keys.Count; i++)
        {
            int x = (int)(keys[i] >> 32), y = (int)(keys[i] & 0xFFFFFFFF);
            var t = transitions[keys[i]];
            outStart[x + 1]++;
            inStart[y + 1]++;
            outEdge[i] = y;
            outLaneCount[i] = (byte)Math.Min(byte.MaxValue, t.Count);
            outLaneFirst[i] = (byte)t.First;
            outLaneLast[i] = (byte)t.Last;
        }

        for (int e = 0; e < edges; e++)
        {
            outStart[e + 1] += outStart[e];
            inStart[e + 1] += inStart[e];
        }

        var inEdge = new int[keys.Count];
        Array.Clear(fill);
        for (int i = 0; i < keys.Count; i++)
        {
            int x = (int)(keys[i] >> 32), y = (int)(keys[i] & 0xFFFFFFFF);
            inEdge[inStart[y] + fill[y]++] = x;
        }

        // Nodes: the end of an edge and the start of every edge its lanes lead to are one place
        var port = new int[edges * 2];
        for (int i = 0; i < port.Length; i++) port[i] = i;
        foreach (long key in keys) Union(port, (int)(key >> 32) * 2 + 1, (int)(key & 0xFFFFFFFF) * 2);

        var nodeOfPort = new int[port.Length];
        Array.Fill(nodeOfPort, -1);
        int nodes = 0;
        var edgeFrom = new int[edges];
        var edgeTo = new int[edges];
        for (int e = 0; e < edges; e++)
        {
            int from = Find(port, e * 2), to = Find(port, e * 2 + 1);
            if (nodeOfPort[from] < 0) nodeOfPort[from] = nodes++;
            if (nodeOfPort[to] < 0) nodeOfPort[to] = nodes++;
            edgeFrom[e] = nodeOfPort[from];
            edgeTo[e] = nodeOfPort[to];
        }

        var nodeIn = new int[nodes];
        var nodeOut = new int[nodes];
        var nodeSum = new Vector3[nodes];
        var nodeLanesIn = new int[nodes];
        var nodeLanesOut = new int[nodes];
        var nodeMaxIn = new int[nodes];
        var nodeMaxOut = new int[nodes];
        for (int e = 0; e < edges; e++)
        {
            int from = edgeFrom[e], to = edgeTo[e];
            nodeOut[from]++;
            nodeSum[from] += edgeLine[e][0];
            nodeLanesOut[from] += edgeLanes[e];
            nodeMaxOut[from] = Math.Max(nodeMaxOut[from], edgeLanes[e]);
            nodeIn[to]++;
            nodeSum[to] += edgeLine[e][^1];
            nodeLanesIn[to] += edgeLanes[e];
            nodeMaxIn[to] = Math.Max(nodeMaxIn[to], edgeLanes[e]);
        }

        var nodeKind = new RoadNodeKind[nodes];
        var nodePosition = new Vector3[nodes];
        for (int v = 0; v < nodes; v++)
        {
            nodePosition[v] = nodeSum[v] / (nodeIn[v] + nodeOut[v]);
            nodeKind[v] = (nodeIn[v], nodeOut[v]) switch
            {
                (_, 0) => RoadNodeKind.End,
                (0, _) => RoadNodeKind.Start,
                (1, 1) => nodeLanesIn[v] == nodeLanesOut[v] ? RoadNodeKind.Pass : RoadNodeKind.Lanes,
                (1, _) => RoadNodeKind.Diverge,
                (_, 1) => RoadNodeKind.Merge,
                _ => RoadNodeKind.Cross
            };
        }

        var tail = Tails(edges, edgeLength, outStart, outEdge, inStart, inEdge);
        var flags = new RoadEdgeFlags[edges];
        for (int e = 0; e < edges; e++)
        {
            if (edgeLength[e] + tail[e] <= StubMeters) flags[e] |= RoadEdgeFlags.DeadEnd;
            // One lane that leaves a wider road or joins one
            if (edgeLanes[e] == 1 && ((nodeOut[edgeFrom[e]] > 1 && nodeMaxOut[edgeFrom[e]] > 1) || (nodeIn[edgeTo[e]] > 1 && nodeMaxIn[edgeTo[e]] > 1)))
                flags[e] |= RoadEdgeFlags.Ramp;
        }

        // The rest of a ramp, up to where it widens or meets another road
        bool changed = true;
        for (int pass = 0; pass < edges && changed; pass++)
        {
            changed = false;
            for (int e = 0; e < edges; e++)
            {
                if (edgeLanes[e] != 1 || (flags[e] & RoadEdgeFlags.Ramp) != 0) continue;
                bool afterRamp = inStart[e + 1] - inStart[e] == 1 && nodeOut[edgeFrom[e]] == 1 && (flags[inEdge[inStart[e]]] & RoadEdgeFlags.Ramp) != 0;
                bool beforeRamp = outStart[e + 1] - outStart[e] == 1 && nodeIn[edgeTo[e]] == 1 && (flags[outEdge[outStart[e]]] & RoadEdgeFlags.Ramp) != 0;
                if (!afterRamp && !beforeRamp) continue;
                flags[e] |= RoadEdgeFlags.Ramp;
                changed = true;
            }
        }

        return new RoadGraph
        {
            EdgeLength = edgeLength,
            EdgeLanes = edgeLanes,
            EdgeFlags = flags,
            EdgeFrom = edgeFrom,
            EdgeTo = edgeTo,
            EdgeLine = edgeLine,
            EdgeLineDistance = edgeLineDistance,
            EdgeLineLevel = edgeLineLevel,
            EdgeTail = tail,
            EdgeEndsLeft = edgeEndsLeft,
            EdgeEndsRight = edgeEndsRight,
            OutStart = outStart,
            OutEdge = outEdge,
            OutLaneCount = outLaneCount,
            OutLaneFirst = outLaneFirst,
            OutLaneLast = outLaneLast,
            InStart = inStart,
            InEdge = inEdge,
            NodeKind = nodeKind,
            NodePosition = nodePosition,
            PointPosition = _pos,
            PointSegment = pointSegment,
            SegmentFirst = first,
            SegmentLast = last,
            SegmentEdge = edgeOfSegment,
            SegmentLane = segmentLane,
            Grid = _grid,
            LaneWidth = _laneWidth,
            TotalLengthMeters = total,
            BuildMilliseconds = stopwatch.ElapsedMilliseconds
        };
    }

    /// <summary>
    /// Pieces of two lanes are one edge when most points of each are beside the other. Both ways: a short piece beside
    /// a long one is not the same stretch of road.
    /// </summary>
    private int[] GroupSegments(int[] pointSegment, int[] first, int[] last, out int edges)
    {
        int segments = first.Length;
        var beside = new HashSet<long>();
        var votes = new Dictionary<int, int>();
        for (int s = 0; s < segments; s++)
        {
            votes.Clear();
            for (int x = first[s]; x <= last[s]; x++)
            {
                if (_active[x] == 0) continue;
                for (int k = 0; k < PartnerSlots; k++)
                {
                    int j = _partner[x * PartnerSlots + k];
                    if (j < 0) break;
                    if ((_active[x] & (1 << k)) == 0) continue;
                    int t = pointSegment[j];
                    votes[t] = votes.GetValueOrDefault(t) + 1;
                }
            }

            float needed = SideBySideShare * (last[s] - first[s] + 1);
            foreach (var (t, count) in votes)
            {
                if (count >= needed) beside.Add(((long)s << 32) | (uint)t);
            }
        }

        var parent = new int[segments];
        for (int s = 0; s < segments; s++) parent[s] = s;
        foreach (long pair in beside)
        {
            int s = (int)(pair >> 32), t = (int)(pair & 0xFFFFFFFF);
            if (s < t && beside.Contains(((long)t << 32) | (uint)s)) Union(parent, s, t);
        }

        var edgeOfSegment = new int[segments];
        var edgeOfRoot = new int[segments];
        Array.Fill(edgeOfRoot, -1);
        edges = 0;
        for (int s = 0; s < segments; s++)
        {
            int root = Find(parent, s);
            if (edgeOfRoot[root] < 0) edgeOfRoot[root] = edges++;
            edgeOfSegment[s] = edgeOfRoot[root];
        }

        return edgeOfSegment;
    }

    /// <summary>For every edge the longest way from its end to where the road ends; infinite if a way on never ends (loops)</summary>
    private static float[] Tails(int edges, float[] length, int[] outStart, int[] outEdge, int[] inStart, int[] inEdge)
    {
        var tail = new float[edges];
        var open = new int[edges];
        var queue = new Queue<int>();
        for (int e = 0; e < edges; e++)
        {
            open[e] = outStart[e + 1] - outStart[e];
            if (open[e] == 0) queue.Enqueue(e);
        }

        var done = new bool[edges];
        while (queue.Count > 0)
        {
            int y = queue.Dequeue();
            done[y] = true;
            for (int i = inStart[y]; i < inStart[y + 1]; i++)
            {
                int x = inEdge[i];
                tail[x] = Math.Max(tail[x], length[y] + tail[y]);
                if (--open[x] == 0) queue.Enqueue(x);
            }
        }

        for (int e = 0; e < edges; e++)
        {
            if (!done[e]) tail[e] = float.PositiveInfinity;
        }

        return tail;
    }
}
