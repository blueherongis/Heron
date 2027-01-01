// Collects what was special about single features during an import, such as a roof that could not be built, for the Info output.  So one bad
// feature doesn't stop the rest, and it doesn't turn the component orange.

using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Data;

namespace Heron.Osm
{
    internal sealed class OsmNotes
    {
        private readonly List<string> _reasons = new List<string>();   // in the order they came up
        private readonly Dictionary<string, List<(OsmFeature Feature, string Detail)>> _features = new Dictionary<string, List<(OsmFeature, string)>>();

        /// <summary>
        /// The branch each imported feature is on, so Info can say where to look.  It is the same branch in all outputs.  A feature that was
        /// skipped has none.
        /// </summary>
        public readonly Dictionary<OsmFeature, GH_Path> Branches = new Dictionary<OsmFeature, GH_Path>();

        /// <summary>Buildings and parts that were built at the default height, because their tags don't give one.  There can be thousands, so Info only counts them.</summary>
        public readonly HashSet<OsmFeature> DefaultHeight = new HashSet<OsmFeature>();

        /// <summary>
        /// Notes a feature.  The reason is written to follow a number, such as "skipped because a point is missing from the file".
        /// </summary>
        public void Add(string reason, OsmFeature feature, string detail = null)
        {
            if (!_features.TryGetValue(reason, out var list)) { _features.Add(reason, list = new List<(OsmFeature, string)>()); _reasons.Add(reason); }
            if (!list.Contains((feature, detail))) list.Add((feature, detail));
        }

        /// <summary>A line of Info, such as "{0;0;6;271} way 288511106, 555 California Street".</summary>
        private string Describe((OsmFeature Feature, string Detail) note)
        {
            string name = note.Feature.Tag("name");
            return "   " + (Branches.TryGetValue(note.Feature, out var branch) ? branch.ToString() : "(not in the output)") + " " + note.Feature +
                (string.IsNullOrWhiteSpace(name) ? "" : ", " + name) + (note.Detail == null ? "" : " (" + note.Detail + ")");
        }

        public bool Any => _reasons.Count > 0;

        /// <summary>A line with the number of buildings and parts without a height, such as "186 buildings have no height ...".  Null if all have one.</summary>
        private string DefaultHeightLine()
        {
            int parts = DefaultHeight.Count(f => !f.Is("building")), buildings = DefaultHeight.Count - parts;
            if (DefaultHeight.Count == 0) return null;
            string Number(int n, string one) => n == 0 ? null : n + " " + one + (n == 1 ? "" : "s");
            string who = string.Join(" and ", new[] { Number(buildings, "building"), Number(parts, "building part") }.Where(t => t != null));
            return who + (DefaultHeight.Count == 1 ? " has no height or floors in OpenStreetMap and is" : " have no height or floors in OpenStreetMap and are") +
                " drawn " + OsmBuildings.DefaultHeight + " m tall.";
        }

        /// <summary>
        /// The number of buildings without a height, if there are any.  Then one line for each reason, followed by a line for each of its features.
        /// If there are none, one line that says so.
        /// </summary>
        public IEnumerable<string> Lines()
        {
            string heights = DefaultHeightLine();
            var first = heights == null ? new string[0] : new[] { heights };
            if (_reasons.Count == 0) return first.Append(heights == null ? "No features need a look." : "Nothing else needs a look.");
            return first.Concat(new[] { "Some features need a look.  The numbers in braces are their branches." })
                .Concat(_reasons.SelectMany(reason => _features[reason].Select(Describe).Prepend(_features[reason].Count + " " + reason + ":")));
        }
    }
}
