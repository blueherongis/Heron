// The model's place on earth: Rhino's EarthAnchorPoint, set with Set EAP.
//
// A new Rhino model has no location. Rhino then gives a "not set" number (about -1.2 x 10^308) for the latitude, and using it as
// a real latitude ends in errors such as "Invalid latitude". So components check here first, before converting any coordinates.

using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;

namespace Heron
{
    internal static class ModelLocation
    {
        /// <summary>True if the model has a location.</summary>
        public static bool IsSet => Rhino.RhinoDoc.ActiveDoc?.EarthAnchorPoint?.EarthLocationIsSet() == true;

        /// <summary>
        /// True if the model has no location, and says so on the component. For components that can't do anything without one:
        /// if (ModelLocation.IsMissing(this)) return;
        /// </summary>
        public static bool IsMissing(GH_Component component)
        {
            if (IsSet) return false;
            component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "EarthAnchorPoint not set.  Set the location of the model with Set EarthAnchorPoint first.");
            return true;
        }

        /// <summary>
        /// Recomputes the components that use the location, after Set EAP set it: the same ones Update on Set SRS recomputes. Those
        /// with a Run input that is off don't download anything.
        /// </summary>
        public static void Changed(GH_Component setEap)
        {
            setEap.OnPingDocument()?.ScheduleSolution(5, doc =>
            {
                // A component that Set EAP gets its location from must not run again: it could give a new location each time, and the
                // two would keep starting each other
                var before = new HashSet<System.Guid>();
                AddSources(setEap, before);
                SetSRS.ExpireSrsComponents(doc, before);
            });
        }

        /// <summary>Follows the wires back from an object and lists everything it gets data from, however many steps away.</summary>
        private static void AddSources(IGH_DocumentObject to, HashSet<System.Guid> found)
        {
            var inputs = to is IGH_Component comp ? (IEnumerable<IGH_Param>)comp.Params.Input : to is IGH_Param own ? new[] { own } : new IGH_Param[0];
            foreach (var source in inputs.SelectMany(p => p.Sources))
            {
                var from = source.Attributes?.GetTopLevel?.DocObject ?? source;
                if (found.Add(from.InstanceGuid)) AddSources(from, found);
            }
        }
    }
}
