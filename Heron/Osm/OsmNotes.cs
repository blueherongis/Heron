// Collects what went wrong with single features during an import, and makes one warning out of it.  So one bad feature doesn't stop
// the rest, and a hundred of them don't give a hundred warnings.

using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Data;

namespace Heron.Osm
{
    internal sealed class OsmNotes
    {
        private const int Shown = 10;   // how many features to list for each reason

        private readonly List<string> _reasons = new List<string>();   // in the order they came up
        private readonly Dictionary<string, List<(OsmFeature Feature, string Detail)>> _features = new Dictionary<string, List<(OsmFeature, string)>>();

        /// <summary>
        /// The branch each imported feature is on, so the warning can say where to look.  It is the same branch in all outputs.  A feature that was
        /// skipped has none.
        /// </summary>
        public readonly Dictionary<OsmFeature, GH_Path> Branches = new Dictionary<OsmFeature, GH_Path>();

        /// <summary>
        /// Notes a feature.  The reason is written to follow a number, such as "skipped because a point is missing from the file".
        /// </summary>
        public void Add(string reason, OsmFeature feature, string detail = null)
        {
            if (!_features.TryGetValue(reason, out var list)) { _features.Add(reason, list = new List<(OsmFeature, string)>()); _reasons.Add(reason); }
            if (!list.Contains((feature, detail))) list.Add((feature, detail));
        }

        /// <summary>A line of the warning, such as "{0;0;6;271} way 288511106, 555 California Street".</summary>
        private string Describe((OsmFeature Feature, string Detail) note)
        {
            string name = note.Feature.Tag("name");
            return "   " + (Branches.TryGetValue(note.Feature, out var branch) ? branch.ToString() : "(not in the output)") + " " + note.Feature +
                (string.IsNullOrWhiteSpace(name) ? "" : ", " + name) + (note.Detail == null ? "" : " (" + note.Detail + ")");
        }

        /// <summary>The warning, with the features listed under each reason, or null if there is nothing to say.</summary>
        public string Text()
        {
            if (_reasons.Count == 0) return null;
            return "Some features need a look.  The numbers in braces are their branches.\n" + string.Join("\n", _reasons.Select(reason =>
            {
                var list = _features[reason];
                return list.Count + " " + reason + ":\n" + string.Join("\n", list.Take(Shown).Select(Describe)) + (list.Count > Shown ? "\n   and " + (list.Count - Shown) + " more" : "");
            }));
        }
    }
}
