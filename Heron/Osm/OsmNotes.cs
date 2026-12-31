// Collects what went wrong with single features during an import, and makes one warning out of it.  So one bad feature doesn't stop
// the rest, and a hundred of them don't give a hundred warnings.

using System.Collections.Generic;
using System.Linq;

namespace Heron.Osm
{
    internal sealed class OsmNotes
    {
        private const int Shown = 5;   // how many ids to list for each reason

        private readonly List<string> _reasons = new List<string>();   // in the order they came up
        private readonly Dictionary<string, List<string>> _features = new Dictionary<string, List<string>>();

        /// <summary>
        /// Notes a feature.  The reason is written to follow a number, such as "skipped because a point is missing from the file".
        /// </summary>
        public void Add(string reason, OsmFeature feature, string detail = null)
        {
            if (!_features.TryGetValue(reason, out var list)) { _features.Add(reason, list = new List<string>()); _reasons.Add(reason); }
            string text = feature + (detail == null ? "" : " (" + detail + ")");
            if (!list.Contains(text)) list.Add(text);
        }

        /// <summary>The warning, with a line for each reason, or null if there is nothing to say.</summary>
        public string Text()
        {
            if (_reasons.Count == 0) return null;
            return "Some features need a look.\n" + string.Join("\n", _reasons.Select(reason =>
            {
                var list = _features[reason];
                return "- " + list.Count + " " + reason + ": " + string.Join(", ", list.Take(Shown)) + (list.Count > Shown ? " and " + (list.Count - Shown) + " more" : "");
            }));
        }
    }
}
