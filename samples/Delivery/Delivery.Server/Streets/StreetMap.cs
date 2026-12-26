using System.Text.Json;
using DeliverySample.Contracts;
using DeliverySample.Server.Orders;

namespace DeliverySample.Server.Streets;

/// <summary>
/// The streets a bicycle may take, and the shortest way through them. It stands in for the routing service a real app
/// would ask (OSRM, Valhalla, Google and others answer the same question for the whole world).
/// </summary>
public sealed class StreetMap
{
    private const double CyclingMetresPerSecond = 5;
    private const double ClosedMetres = 25;

    // A long straight street gets nodes in between, so that every place on a street has a node close to it.
    private const double LongestEdge = 40;

    // The bits of a street's flags in the map file. samples/Delivery/map/README.md describes the file.
    private const int OneWay = 1;
    private const int IsBridge = 2;
    private const int NoBicycles = 4;

    private readonly Spot[] _nodes;
    private readonly Edge[][] _edges;
    private readonly int[] _routable;

    private StreetMap(Spot[] nodes, Edge[][] edges, int[] routable)
    {
        _nodes = nodes;
        _edges = edges;
        _routable = routable;
    }

    /// <summary>Reads the map that is built into this assembly.</summary>
    public static StreetMap Load()
    {
        using Stream stream = typeof(StreetMap).Assembly.GetManifestResourceStream("amsterdam.json")
            ?? throw new InvalidOperationException("The map is not built into the server.");
        MapFile file = JsonSerializer.Deserialize<MapFile>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The map is empty.");

        List<Spot> nodes = [];
        List<List<Edge>> edges = [];
        int Add(Spot spot)
        {
            nodes.Add(spot);
            edges.Add([]);
            return nodes.Count - 1;
        }

        for (int i = 0; i < file.Nodes.Length; i += 2)
        {
            Add(new Spot(file.Box.South + (file.Nodes[i + 1] / file.Scale), file.Box.West + (file.Nodes[i] / file.Scale)));
        }

        // A street is [kind, flags, name, node, node, ...].
        foreach (int[] street in file.Streets)
        {
            int flags = street[1];
            if ((flags & NoBicycles) != 0)
            {
                continue;
            }

            string? bridge = (flags & IsBridge) != 0 ? file.Names[street[2]] : null;
            for (int i = 4; i < street.Length; i++)
            {
                Spot a = nodes[street[i - 1]];
                Spot b = nodes[street[i]];
                int pieces = Math.Max(1, (int)Math.Ceiling(OrderRules.Metres(a, b) / LongestEdge));
                double metres = OrderRules.Metres(a, b) / pieces;
                int from = street[i - 1];
                for (int piece = 1; piece <= pieces; piece++)
                {
                    double part = (double)piece / pieces;
                    int to = piece == pieces ? street[i] : Add(new Spot(a.Lat + ((b.Lat - a.Lat) * part), a.Lng + ((b.Lng - a.Lng) * part)));
                    edges[from].Add(new Edge(to, metres, bridge));
                    if ((flags & OneWay) == 0)
                    {
                        edges[to].Add(new Edge(from, metres, bridge));
                    }

                    from = to;
                }
            }
        }

        Edge[][] all = [.. edges.Select(e => e.ToArray())];
        return new StreetMap([.. nodes], all, Connected(all));
    }

    /// <summary>
    /// The shortest way between two places, or null when there is none. <paramref name="closed"/> is a bridge that
    /// cannot be crossed.
    /// </summary>
    public StreetRoute? Find(GeoPoint from, GeoPoint to, double pace, GeoPoint? closed = null)
    {
        int start = Nearest(Spot.From(from));
        int end = Nearest(Spot.From(to));
        Spot? barrier = closed is null ? null : Spot.From(closed);

        double[] best = new double[_nodes.Length];
        Array.Fill(best, double.MaxValue);
        int[] before = new int[_nodes.Length];
        Array.Fill(before, -1);
        PriorityQueue<int, double> open = new();
        best[start] = 0;
        open.Enqueue(start, 0);
        while (open.TryDequeue(out int node, out double priority))
        {
            if (node == end)
            {
                break;
            }

            // An entry from before a shorter way to this node was found.
            if (priority > best[node] + OrderRules.Metres(_nodes[node], _nodes[end]) + 0.001)
            {
                continue;
            }

            foreach (Edge edge in _edges[node])
            {
                double metres = best[node] + edge.Metres;
                if (metres >= best[edge.To] || (edge.Bridge is not null && barrier is Spot b && IsClosed(node, edge.To, b)))
                {
                    continue;
                }

                best[edge.To] = metres;
                before[edge.To] = node;
                open.Enqueue(edge.To, metres + OrderRules.Metres(_nodes[edge.To], _nodes[end]));
            }
        }

        return best[end] == double.MaxValue ? null : Route(start, end, before, best[end], pace);
    }

    /// <summary>The place itself when a courier can come there, or else the nearest place where they can.</summary>
    public GeoPoint DoorNear(GeoPoint place) =>
        HasStreetNear(place, LongestEdge) ? place : Rounded(_nodes[Nearest(Spot.From(place))]);

    /// <summary>True when a street that a courier can reach is within <paramref name="metres"/> of a place.</summary>
    public bool HasStreetNear(GeoPoint place, double metres)
    {
        Spot spot = Spot.From(place);
        return OrderRules.Metres(_nodes[Nearest(spot)], spot) <= metres;
    }

    private StreetRoute Route(int start, int end, int[] before, double metres, double pace)
    {
        List<int> way = [end];
        while (way[^1] != start)
        {
            way.Add(before[way[^1]]);
        }

        way.Reverse();
        List<Bridge> bridges = [];
        double along = 0;
        bool onBridge = false;
        for (int i = 1; i < way.Count; i++)
        {
            Edge edge = _edges[way[i - 1]].Where(e => e.To == way[i]).MinBy(e => e.Metres);
            if (edge.Bridge is not null && !onBridge)
            {
                Spot a = _nodes[way[i - 1]];
                Spot b = _nodes[way[i]];
                bridges.Add(new Bridge(
                    edge.Bridge.Length == 0 ? null : edge.Bridge, new GeoPoint((a.Lat + b.Lat) / 2, (a.Lng + b.Lng) / 2), Math.Round(along)));
            }

            onBridge = edge.Bridge is not null;
            along += edge.Metres;
        }

        // A line has two points at least, also when both places are at the same corner.
        List<GeoPoint> line = [.. way.Select(n => Rounded(_nodes[n]))];
        if (line.Count == 1)
        {
            line.Add(line[0]);
        }

        return new StreetRoute(line, Math.Round(metres), Math.Round(metres / (CyclingMetresPerSecond * pace), 1), bridges);
    }

    private static GeoPoint Rounded(Spot spot) => new(Math.Round(spot.Lat, 5), Math.Round(spot.Lng, 5));

    private bool IsClosed(int from, int to, Spot barrier)
    {
        Spot a = _nodes[from];
        Spot b = _nodes[to];
        return OrderRules.Metres(new Spot((a.Lat + b.Lat) / 2, (a.Lng + b.Lng) / 2), barrier) < ClosedMetres;
    }

    private int Nearest(Spot place)
    {
        int nearest = _routable[0];
        double best = double.MaxValue;
        foreach (int node in _routable)
        {
            double metres = OrderRules.Metres(_nodes[node], place);
            if (metres < best)
            {
                best = metres;
                nearest = node;
            }
        }

        return nearest;
    }

    /// <summary>
    /// The largest set of nodes that all lead to each other. The edge of the map and private paths cut some streets off,
    /// and a way that starts or ends on one of those would not exist.
    /// </summary>
    private static int[] Connected(Edge[][] edges)
    {
        List<int>[] back = new List<int>[edges.Length];
        for (int i = 0; i < back.Length; i++)
        {
            back[i] = [];
        }

        for (int from = 0; from < edges.Length; from++)
        {
            foreach (Edge edge in edges[from])
            {
                back[edge.To].Add(from);
            }
        }

        int[] largest = [];
        bool[] seen = new bool[edges.Length];
        for (int i = 0; i < edges.Length; i++)
        {
            if (seen[i] || edges[i].Length == 0)
            {
                continue;
            }

            HashSet<int> ahead = Reach(i, n => edges[n].Select(e => e.To));
            HashSet<int> behind = Reach(i, n => back[n]);
            int[] both = [.. ahead.Where(behind.Contains)];
            foreach (int node in both)
            {
                seen[node] = true;
            }

            if (both.Length > largest.Length)
            {
                largest = both;
            }

            // Nothing that is left can be larger.
            if (largest.Length > edges.Length / 2)
            {
                break;
            }
        }

        return largest;
    }

    private static HashSet<int> Reach(int start, Func<int, IEnumerable<int>> next)
    {
        HashSet<int> reached = [start];
        Queue<int> open = new([start]);
        while (open.TryDequeue(out int node))
        {
            foreach (int to in next(node))
            {
                if (reached.Add(to))
                {
                    open.Enqueue(to);
                }
            }
        }

        return reached;
    }

    /// <summary>One direction of a piece of street. <c>Bridge</c> is null off a bridge, and empty on one without a name.</summary>
    private readonly record struct Edge(int To, double Metres, string? Bridge);

    private sealed record MapFile(MapBox Box, double Scale, int[] Nodes, string[] Names, int[][] Streets);

    private sealed record MapBox(double South, double West, double North, double East);
}
