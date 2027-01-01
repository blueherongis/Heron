using System;

namespace Heron
{
    /// <summary>Imports a LAS or LAZ file as point clouds placed in the model with HeronSRS and the EarthAnchorPoint.</summary>
    ///All of the work is in PointCloud/ImportLazBase.cs, which Import LAZ and Import LAZ Lite share.  This class only gives the
    ///component its name, its ID and whether to place the points with the EarthAnchorPoint.
    ///IUsesHeronSrs: Set SRS recomputes it when the SRS or the vertical datum changes
    public class ImportLAZ : ImportLazBase, IUsesHeronSrs
    {
        public ImportLAZ()
          : base("Import LAZ", "ImportLAZ",
              "Import a LAS or LAZ file as Rhino point clouds with colors and intensity.  The points are reprojected to Heron's SRS and placed " +
              "with Rhino's EarthAnchorPoint, as Import Vector does.  Use the SetSRS component to set the spatial reference system used by this component.  " +
              "Use Import LAZ Lite to keep the file's coordinates.")
        {
        }

        protected override bool PlaceWithEap => true;

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_laz;

        public override Guid ComponentGuid => new Guid("21E85880-A07F-4EA9-A6D2-CF974E45D8CC");
    }
}
