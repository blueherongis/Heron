// Joins the lines of an OpenStreetMap area into closed rings.  The edge of a large lake is often drawn as several lines, which only share the numbers of their
// end points.  PolygonRegion.cs then makes a region of the rings.

using System.Collections.Generic;
using System.Linq;

namespace Heron.Osm
{
    internal static class OsmRings
    {
        /// <summary>
        /// Joins lines, given as the numbers of their points, into closed rings.  Lines only join where they share a point, so nothing is
        /// guessed from distances.  Lines that don't end up in a closed ring are put in leftOver.
        /// </summary>
        public static List<List<int>> Join(IEnumerable<List<int>> lines, List<List<int>> leftOver)
        {
            var rings = new List<List<int>>();
            var open = new List<List<int>>();
            foreach (var line in lines) if (line[0] == line[line.Count - 1]) rings.Add(line); else open.Add(line);

            // For each end point, the lines that end there
            var endsAt = new Dictionary<int, List<int>>();
            for (int i = 0; i < open.Count; i++)
                foreach (int end in new[] { open[i][0], open[i][open[i].Count - 1] })
                {
                    if (!endsAt.TryGetValue(end, out var list)) endsAt.Add(end, list = new List<int>());
                    list.Add(i);
                }

            var used = new bool[open.Count];
            for (int i = 0; i < open.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                var ring = new List<int>(open[i]);
                var parts = new List<int> { i };
                while (ring[0] != ring[ring.Count - 1])
                {
                    int end = ring[ring.Count - 1];
                    int next = endsAt[end].FindIndex(k => !used[k]);
                    if (next < 0) break;   // a dead end
                    next = endsAt[end][next];
                    used[next] = true;
                    parts.Add(next);
                    var line = open[next];
                    ring.AddRange(line[0] == end ? line.Skip(1) : Enumerable.Reverse(line).Skip(1));   // turned around if needed
                }
                if (ring[0] == ring[ring.Count - 1]) rings.Add(ring); else leftOver.AddRange(parts.Select(k => open[k]));
            }
            return rings;
        }
    }
}
