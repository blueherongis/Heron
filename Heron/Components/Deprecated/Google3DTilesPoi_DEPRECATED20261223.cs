// The Google3DTilesPoi component as released in v0.5.3, with its "Google Logo" output. Retired on 2026-12-23 when that output
// was removed (the Attribution component now shows the Google Maps logo). Definitions saved with the old component
// still open with it: it is the current component plus the old Logo output, hidden from the menu.
using System;
using System.Collections.Generic;
using Grasshopper.Kernel;

namespace Heron
{
    public class Google3DTilesPoi_DEPRECATED20261223_OBSOLETE : Google3DTilesPoi
    {
        public override Guid ComponentGuid => new Guid("8C543C55-4CA4-4AC7-98C9-E04A839A1A31"); // the released component's ID
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        // Keeps its old icon. Without this line it would take the new one from the component it's based on.
        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            base.RegisterOutputParams(p);
            p.AddGenericParameter("Google Logo", "Logo", "Google Maps logo bitmap. Must be displayed with attribution per Google's policy.", GH_ParamAccess.item);
        }

        protected override void SetExtraOutputs(IGH_DataAccess da)
        {
            base.SetExtraOutputs(da);
            da.SetData(5, new Grasshopper.Kernel.Types.GH_ObjectWrapper(AttributionLogos.GoogleMaps()));
        }
    }
}
