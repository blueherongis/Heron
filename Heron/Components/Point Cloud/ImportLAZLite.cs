using System;
using Grasshopper.Kernel;

namespace Heron
{
    /// <summary>Imports a LAS or LAZ file as point clouds in the file's own coordinates.  Needs no Rhino document, so it can run headless.</summary>
    ///All of the work is in PointCloud/ImportLazBase.cs, which Import LAZ and Import LAZ Lite share.  This class only gives the
    ///component its name, its ID and whether to place the points with the EarthAnchorPoint.
    public class ImportLAZLite : ImportLazBase
    {
        public ImportLAZLite()
          : base("Import LAZ Lite", "ImportLAZLite",
              "This is a basic version of the Import LAZ component that keeps the coordinates of the LAS or LAZ file.  " +
              "Heron's SetSRS and Rhino's EarthAnchorPoint will have no effect.")
        {
        }

        protected override bool PlaceWithEap => false;

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_laz_lite;

        public override Guid ComponentGuid => new Guid("DD3B6BAB-1E08-48D4-9F9F-F30918199D5B");
    }
}
