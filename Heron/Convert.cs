using System;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using System.Linq;
using System.Data;
using System.Drawing;
using System.Reflection;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Net;

using Rhino;
using Rhino.Geometry;
using Rhino.DocObjects;

using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

using OSGeo.OGR;
using OSGeo.GDAL;
using OSGeo.OSR;
using System.Text.RegularExpressions;

namespace Heron
{
    class Convert
    {
        private static RhinoDoc ActiveDoc => RhinoDoc.ActiveDoc;
        private static EarthAnchorPoint EarthAnchorPoint => ActiveDoc.EarthAnchorPoint;
        //////////////////////////////////////////////////////
        ///Basic Rhino transforms
        ///Using Rhino's EarthAnchorPoint to Transform.  GetModelToEarthTransform() translates to WGS84.
        ///https://github.com/gHowl/gHowlComponents/blob/master/gHowl/gHowl/GEO/XYZtoGeoComponent.cs
        ///https://github.com/mcneel/rhinocommon/blob/master/dotnet/opennurbs/opennurbs_3dm_settings.cs  search for "model_to_earth"
        ///
        ///This is the real sausce for Rhino projection method for decimal degress to xyz:
        ///https://github.com/mcneel/opennurbs/blob/e15c463638f10a74c3f503c1dab0c59eb68fb781/opennurbs_3dm_settings.cpp#L3354
        ///May be able to swap out the semimajor/semiminor axis radii used by default Rhino WGS84 to use other geographic coordinate systems
        ///

        public static Point3d XYZToWGS(Point3d xyz)
        {
            var point = new Point3d(xyz);
            point.Transform(XYZToWGSTransform());
            return point;
        }

        /// <summary>
        /// From the model to longitude (X), latitude (Y) and height in meters (Z), in WGS84.  Rhino only gives how many degrees a meter along
        /// X and Y is, which also holds the north of the EAP if it was turned.  The units, the base point and the elevation are added here:
        /// Rhino 9.2 ignores the units of the file, and both Rhino 8 and 9 put the elevation in the wrong place of the transform, so that
        /// everything landed thousands of kilometers away with an elevation other than 0.
        /// </summary>
        public static Transform XYZToWGSTransform()
        {
            EarthAnchorPoint eap = EarthAnchorPoint;
            Transform degreesPerMeter = eap.GetModelToEarthTransform(Rhino.UnitSystem.Meters);
            double toMeters = Rhino.RhinoMath.UnitScale(ActiveDoc.ModelUnitSystem, Rhino.UnitSystem.Meters);

            Transform turnAndScale = Transform.Identity;
            turnAndScale.M00 = degreesPerMeter.M00 * toMeters;
            turnAndScale.M01 = degreesPerMeter.M01 * toMeters;
            turnAndScale.M10 = degreesPerMeter.M10 * toMeters;
            turnAndScale.M11 = degreesPerMeter.M11 * toMeters;
            turnAndScale.M22 = toMeters;

            ///The base point goes to 0,0 first, and ends up at the longitude, latitude and elevation of the EAP
            Vector3d place = new Vector3d(eap.EarthBasepointLongitude, eap.EarthBasepointLatitude, eap.EarthBasepointElevation);
            return Transform.Translation(place) * turnAndScale * Transform.Translation(Point3d.Origin - eap.ModelBasePoint);
        }

        public static Point3d WGSToXYZ(Point3d wgs)
        {
            var transformedPoint = new Point3d(wgs);
            transformedPoint.Transform(WGSToXYZTransform());
            return transformedPoint;
        }

        public static Transform WGSToXYZTransform()
        {
            var XYZToWGS = XYZToWGSTransform();
            if (XYZToWGS.TryGetInverse(out Transform transform))
            {
                return transform;
            }
            return Transform.Unset;
        }

        /// <summary>True for a flat map grid, such as UTM or State Plane; false for latitude and longitude, such as WGS84.</summary>
        public static bool IsGrid(OSGeo.OSR.SpatialReference srs) => srs.IsProjected() != 0 || srs.IsLocal() != 0;

        /// <summary>
        /// How far the north of the EAP is turned from World Y, in radians, counterclockwise.  0 if it isn't turned.  This is the turn
        /// that XYZToWGSTransform gives to latitude and longitude, so that map grids can be turned by the same amount.
        /// </summary>
        public static double NorthTurn()
        {
            ///The direction in the model that goes north and not at all east or west: the longitude doesn't change along it
            Transform toDegrees = XYZToWGSTransform();
            double x = -toDegrees.M01, y = toDegrees.M00;
            if (toDegrees.M10 * x + toDegrees.M11 * y < 0) { x = -x; y = -y; }
            double turn = Math.Atan2(-x, y);
            ///Less than a hundredth of a millimeter at 10 km is only rounding
            return Math.Abs(turn) < 1e-9 ? 0 : turn;
        }

        ///Only for deprecated components, which keep placing things as they always did.  Use GetUserSRSToHeronSRSTransform instead.
        ///With a map grid such as UTM, this one takes a point half a degree to the east as "east", which is neither grid north nor
        ///quite true north, so what it places is turned a little from everything else (see HeronPlacement.cs).
        public static Transform GetUserSRSToModelTransform(OSGeo.OSR.SpatialReference userSRS)
        {
            ///TODO: Check what units the userSRS is in and coordinate with the scaling function.  Currently only accounts for a userSRS in meters.
            ///TODO: translate or scale GCS (decimal degrees) to something like a Projectected Coordinate System.  Need to go dd to xy

            ///Gdal setup
            Heron.GdalConfiguration.Configure();

            ///transform rhino EAP from rhinoSRS to userSRS
            double eapLat = EarthAnchorPoint.EarthBasepointLatitude;
            double eapLon = EarthAnchorPoint.EarthBasepointLongitude;
            double eapElev = EarthAnchorPoint.EarthBasepointElevation;
            Plane eapPlane = EarthAnchorPoint.GetEarthAnchorPlane(out Vector3d eapNorth);

            OSGeo.OSR.SpatialReference rhinoSRS = new OSGeo.OSR.SpatialReference("");
            rhinoSRS.SetWellKnownGeogCS("WGS84");


            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            var units = heronSRS.GetLinearUnits();

            OSGeo.OSR.CoordinateTransformation coordTransform = new OSGeo.OSR.CoordinateTransformation(rhinoSRS, userSRS);
            //OSGeo.OGR.Geometry userAnchorPointDD = Heron.Convert.Point3dToOgrPoint(new Point3d(eapLon, eapLat, eapElev));
            OSGeo.OGR.Geometry userAnchorPointDD = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPoint);
            userAnchorPointDD.AddPoint(eapLon, eapLat, eapElev);
            Transform t = new Transform(1.0);

            userAnchorPointDD.Transform(coordTransform);

            Point3d userAnchorPointPT = Heron.Convert.OgrPointToPoint3d(userAnchorPointDD, t);

            ///setup userAnchorPoint plane for move and rotation
            double eapLatNorth = EarthAnchorPoint.EarthBasepointLatitude + 0.5;
            double eapLonEast = EarthAnchorPoint.EarthBasepointLongitude + 0.5;

            //OSGeo.OGR.Geometry userAnchorPointDDNorth = Heron.Convert.Point3dToOgrPoint(new Point3d(eapLon, eapLatNorth, eapElev));
            OSGeo.OGR.Geometry userAnchorPointDDNorth = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPoint);
            userAnchorPointDDNorth.AddPoint(eapLon, eapLatNorth, eapElev);

            //OSGeo.OGR.Geometry userAnchorPointDDEast = Heron.Convert.Point3dToOgrPoint(new Point3d(eapLonEast, eapLat, eapElev));
            OSGeo.OGR.Geometry userAnchorPointDDEast = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPoint);
            userAnchorPointDDEast.AddPoint(eapLonEast, eapLat, eapElev);

            userAnchorPointDDNorth.Transform(coordTransform);
            userAnchorPointDDEast.Transform(coordTransform);
            Point3d userAnchorPointPTNorth = Heron.Convert.OgrPointToPoint3d(userAnchorPointDDNorth, t);
            Point3d userAnchorPointPTEast = Heron.Convert.OgrPointToPoint3d(userAnchorPointDDEast, t);
            Vector3d userAnchorNorthVec = userAnchorPointPTNorth - userAnchorPointPT;
            Vector3d userAnchorEastVec = userAnchorPointPTEast - userAnchorPointPT;

            Plane userEapPlane = new Plane(userAnchorPointPT, userAnchorEastVec, userAnchorNorthVec);

            ///shift (move and rotate) from userSRS EAP to 0,0 based on SRS north direction
            Transform scale = Transform.Scale(new Point3d(0.0, 0.0, 0.0), (1 / Rhino.RhinoMath.UnitScale(Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem, Rhino.UnitSystem.Meters)));

            if (userSRS.GetLinearUnitsName().ToUpper().Contains("FEET") || userSRS.GetLinearUnitsName().ToUpper().Contains("FOOT"))
            {
                scale = Transform.Scale(new Point3d(0.0, 0.0, 0.0), (1 / Rhino.RhinoMath.UnitScale(Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem, Rhino.UnitSystem.Feet)));
            }

            ///if SRS is geographic (ie WGS84) use Rhino's internal projection
            ///this is still buggy as it doesn't work with other geographic systems like NAD27
            if ((userSRS.IsProjected() == 0) && (userSRS.IsLocal() == 0))
            {
                userEapPlane.Transform(WGSToXYZTransform());
                scale = WGSToXYZTransform();
            }

            Transform shift = Transform.ChangeBasis(eapPlane, userEapPlane);

            Transform shiftScale = Transform.Multiply(scale, shift);

            return shiftScale;
        }

        public static Transform GetModelToUserSRSTransform(OSGeo.OSR.SpatialReference userSRS)
        {
            var xyzToUserSRS = GetUserSRSToModelTransform(userSRS);
            if (xyzToUserSRS.TryGetInverse(out Transform transform))
            {
                return transform;
            }
            return Transform.Unset;
        }

        public static Transform GetUserSRSToHeronSRSTransform(OSGeo.OSR.SpatialReference userSRS)
        {
            ///Gdal setup
            Heron.GdalConfiguration.Configure();

            ///transform rhino EAP from rhinoSRS to userSRS
            OSGeo.OSR.SpatialReference rhinoSRS = new OSGeo.OSR.SpatialReference("");
            rhinoSRS.SetWellKnownGeogCS("WGS84");

            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            var unitsToMeters = userSRS.GetLinearUnits();

            OSGeo.OSR.CoordinateTransformation coordTransform = new OSGeo.OSR.CoordinateTransformation(rhinoSRS, heronSRS);
            OSGeo.OGR.Geometry userAnchorPointDD = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPoint);
            userAnchorPointDD.AddPoint(EarthAnchorPoint.EarthBasepointLongitude, EarthAnchorPoint.EarthBasepointLatitude, EarthAnchorPoint.EarthBasepointElevation);
            Transform t = new Transform(1.0);

            userAnchorPointDD.Transform(coordTransform);

            OSGeo.OSR.CoordinateTransformation coordTransformHeronSRStoUserSRS = new OSGeo.OSR.CoordinateTransformation(heronSRS, userSRS);
            userAnchorPointDD.Transform(coordTransformHeronSRStoUserSRS);


            Point3d userAnchorPointPT = Heron.Convert.OgrPointToPoint3d(userAnchorPointDD, t);
            ///From the units of userSRS to the units of the model
            Transform scale = Transform.Scale(new Point3d(0.0, 0.0, 0.0), (1 / (Rhino.RhinoMath.UnitScale(Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem, Rhino.UnitSystem.Meters) / unitsToMeters)));


            ///if SRS is geographic (ie WGS84 or NAD27) use Rhino's internal projection, which takes degrees to the model and also turns
            ///things if the north of the EAP was turned
            if (!IsGrid(userSRS))
            {
                ///The same place can have slightly different degrees in another system: about 90 m in San Francisco between NAD27 and WGS84.
                ///Move by that difference first, so that the EAP lands on the EAP.  The difference is in degrees, like the coordinates it is
                ///added to.  It used to be worked out in the model and then added to degrees, so that even a rounding leftover of a
                ///millionth of a millimeter moved everything by about 10 cm.  With WGS84 the difference is zero.
                Point3d eapDegrees = new Point3d(EarthAnchorPoint.EarthBasepointLongitude, EarthAnchorPoint.EarthBasepointLatitude, EarthAnchorPoint.EarthBasepointElevation);
                return WGSToXYZTransform() * Transform.Translation(eapDegrees - userAnchorPointPT);
            }

            ///On a map grid, grid north follows the north of the EAP, which is World Y unless it was turned.  The EAP goes to 0,0, then everything
            ///is scaled to the units of the model and turned, and only then moved to the base point of the EAP, which already is in those units.
            ///The base point used to be scaled too, and a turned north used to be ignored.
            ///The elevation of the EAP is always in meters, and heights are in the units of the map, such as feet, until they are scaled.
            userAnchorPointPT.Z = EarthAnchorPoint.EarthBasepointElevation / unitsToMeters;
            double northTurn = NorthTurn();
            Transform turn = northTurn == 0 ? Transform.Identity : Transform.Rotation(northTurn, Vector3d.ZAxis, Point3d.Origin);
            return Transform.Translation(EarthAnchorPoint.ModelBasePoint - Point3d.Origin) * turn * scale * Transform.Translation(Point3d.Origin - userAnchorPointPT);
        }

        public static Transform GetHeronSRSToUserSRSTransform(OSGeo.OSR.SpatialReference userSRS)
        {
            var xyzToUserSRS = GetUserSRSToHeronSRSTransform(userSRS);
            if (xyzToUserSRS.TryGetInverse(out Transform transform))
            {
                return transform;
            }
            return Transform.Unset;
        }

        public static Point3d OSRTransformPoint3dToPoint3d(Point3d pt, OSGeo.OSR.CoordinateTransformation coordinateTransformation)
        {
            double[] ptArray = new double[3] { pt.X, pt.Y, pt.Z };
            coordinateTransformation.TransformPoint(ptArray);
            return new Point3d(ptArray[0], ptArray[1], ptArray[2]);
        }

        //////////////////////////////////////////////////////



        //////////////////////////////////////////////////////
        ///Converting GDAL geometry types to Rhino/GH geometry types
        ///Rhino transform for each method is required in order to scale points first, then mesh or make polyline or whatever.
        ///Without doing this, we get floating point distortions in the geometry, especially meshes.

        public static Point3d OgrPointToPoint3d(OSGeo.OGR.Geometry ogrPoint, Transform transform)
        {
            Point3d pt3d = new Point3d(ogrPoint.GetX(0), ogrPoint.GetY(0), ogrPoint.GetZ(0));
            pt3d.Transform(transform);

            return pt3d;
        }

        public static List<Point3d> OgrMultiPointToPoint3d(OSGeo.OGR.Geometry ogrMultiPoint, Transform transform)
        {
            List<Point3d> ptList = new List<Point3d>();
            OSGeo.OGR.Geometry sub_geom;
            for (int i = 0; i < ogrMultiPoint.GetGeometryCount(); i++)
            {
                sub_geom = ogrMultiPoint.GetGeometryRef(i);
                for (int ptnum = 0; ptnum < sub_geom.GetPointCount(); ptnum++)
                {
                    ptList.Add(Heron.Convert.OgrPointToPoint3d(sub_geom, transform));
                }
            }
            return ptList;

        }

        public static Curve OgrLinestringToCurve(OSGeo.OGR.Geometry linestring, Transform transform)
        {
            List<Point3d> ptList = new List<Point3d>();
            for (int i = 0; i < linestring.GetPointCount(); i++)
            {
                Point3d pt = new Point3d(linestring.GetX(i), linestring.GetY(i), linestring.GetZ(i));
                pt.Transform(transform);
                ptList.Add(pt);
            }
            Polyline pL = new Polyline(ptList);

            return pL.ToNurbsCurve();
        }

        public static Curve OgrRingToCurve(OSGeo.OGR.Geometry ring, Transform transform)
        {
            ///Set tol if in a headless environment ie Hops or Compute
            double tol = 0.001;
            if (Rhino.RhinoDoc.ActiveDoc != null) { tol = Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance; }
            List<Point3d> ptList = new List<Point3d>();
            for (int i = 0; i < ring.GetPointCount(); i++)
            {
                Point3d pt = new Point3d(ring.GetX(i), ring.GetY(i), ring.GetZ(i));
                pt.Transform(transform);
                ptList.Add(pt);
            }
            //ptList.Add(ptList[0]);
            Polyline pL = new Polyline(ptList);
            Curve crv = pL.ToNurbsCurve();
            //crv.MakeClosed(tol);
            return crv;
        }

        public static List<Curve> OgrMultiLinestringToCurves(OSGeo.OGR.Geometry multilinestring, Transform transform)
        {
            List<Curve> cList = new List<Curve>();
            OSGeo.OGR.Geometry sub_geom;

            for (int i = 0; i < multilinestring.GetGeometryCount(); i++)
            {
                sub_geom = multilinestring.GetGeometryRef(i);
                cList.Add(Heron.Convert.OgrLinestringToCurve(sub_geom, transform));
                sub_geom.Dispose();
            }
            return cList;
        }

        /// <param name="tolerance">Leave it out to use the tolerance of the Rhino file.</param>
        public static Mesh OgrPolygonToMesh(OSGeo.OGR.Geometry polygon, Transform transform, double? tolerance = null)
        {
            ///Set tol if in a headless environment ie Hops or Compute
            double tol = 0.001;
            if (tolerance != null) { tol = tolerance.Value; }
            else if (Rhino.RhinoDoc.ActiveDoc != null) { tol = Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance; }
            List<Curve> pList = new List<Curve>();
            OSGeo.OGR.Geometry sub_geom;

            for (int i = 0; i < polygon.GetGeometryCount(); i++)
            {
                sub_geom = polygon.GetGeometryRef(i);
                Curve crv = Heron.Convert.OgrRingToCurve(sub_geom, transform);
                //possible cause of viewport issue, try not forcing a close.  Other possibility would be trying to convert to (back to) polyline
                //crv.MakeClosed(tol);

                if (!crv.IsClosed && sub_geom.GetPointCount() > 2)
                {
                    Curve closingLine = new Line(crv.PointAtEnd, crv.PointAtStart).ToNurbsCurve();
                    Curve[] result = Curve.JoinCurves(new Curve[] { crv, closingLine });
                    crv = result[0];
                }

                pList.Add(crv);
                sub_geom.Dispose();
            }

            //need to catch if not closed polylines
            Mesh mPatch = new Mesh();

            if (pList[0] != null && pList[0].IsClosed)
            {
                Polyline pL = null;
                pList[0].TryGetPolyline(out pL);
                pList.RemoveAt(0);
                mPatch = Rhino.Geometry.Mesh.CreatePatch(pL, tol, null, pList, null, null, true, 1);
                //mPatch = CreatePatchWrapper(pL, tol, pList);

                if (mPatch != null)
                {
                    ///Adds ngon capability
                    ///https://discourse.mcneel.com/t/create-ngon-mesh-rhinocommon-c/51796/12
                    mPatch.Ngons.AddPlanarNgons(tol);
                    mPatch.FaceNormals.ComputeFaceNormals();
                    mPatch.Normals.ComputeNormals();
                    mPatch.Compact();
                    mPatch.UnifyNormals();
                }
            }

            return mPatch;
        }

        static object lockObject = new object();
        private static Mesh CreatePatchWrapper(Polyline pL, double tol, List<Curve> pList)
        {
            lock (lockObject)
            {
                return Rhino.Geometry.Mesh.CreatePatch(pL, tol, null, pList, null, null, true, 1);
            }
        }

        public static Extrusion OgrPolygonToExtrusion(OSGeo.OGR.Geometry polygon, Transform transform, double height, double min_height, bool underground)
        {
            List<Curve> pList = new List<Curve>();
            OSGeo.OGR.Geometry sub_geom;
            int direction = 1;
            if (underground) { direction = -1; }

            //pList = OgrMultiLinestringToCurves(polygon, transform);

            for (int i = 0; i < polygon.GetGeometryCount(); i++)
            {
                sub_geom = polygon.GetGeometryRef(i);
                Curve crv = Heron.Convert.OgrRingToCurve(sub_geom, transform);
                if (crv.ClosedCurveOrientation(Plane.WorldXY.ZAxis) == CurveOrientation.Clockwise) crv.Reverse();
                pList.Add(crv);
                sub_geom.Dispose();
            }

            pList[0].TryGetPlane(out var profilePlane);
            Transform profileTransform = Transform.PlaneToPlane(profilePlane, Plane.WorldXY);

            Extrusion extrusion = Extrusion.Create(pList[0], (height - min_height) * direction, true);

            if (extrusion == null) return null;

            if (pList.Count > 1)
            {
                pList.RemoveAt(0);
                foreach (Curve innerCurve in pList)
                {
                    Curve crv = innerCurve.DuplicateCurve();
                    crv.Transform(profileTransform);
                    extrusion.AddInnerProfile(crv);
                }
            }

            Vector3d moveDir = new Vector3d(0, 0, min_height);
            extrusion.Translate(moveDir);

            return extrusion;

        }

        public static Mesh OgrMultiPolyToMesh(OSGeo.OGR.Geometry multipoly, Transform transform)
        {
            ///Set tol if in a headless environment ie Hops or Compute
            double tol = 0.001;
            if (Rhino.RhinoDoc.ActiveDoc != null) { tol = Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance; }
            OSGeo.OGR.Geometry sub_geom;
            List<Mesh> mList = new List<Mesh>();

            for (int i = 0; i < multipoly.GetGeometryCount(); i++)
            {
                sub_geom = multipoly.GetGeometryRef(i);
                Mesh mP = Heron.Convert.OgrPolygonToMesh(sub_geom, transform);
                if (mP != null)
                {
                    mP.UnifyNormals();
                    mList.Add(mP);
                }
                sub_geom.Dispose();
            }
            return JoinPolygonMeshes(mList);
        }

        /// <summary>Joins the meshes of the polygons in a multipolygon.  Also used by VectorShapes.cs, which checks the meshes first.</summary>
        public static Mesh JoinPolygonMeshes(List<Mesh> mList)
        {
            Mesh m = new Mesh();
            m.Append(mList);

            //m.Ngons.AddPlanarNgons(tol);
            m.FaceNormals.ComputeFaceNormals();
            m.Normals.ComputeNormals();
            //m.RebuildNormals();
            m.Compact();
            m.UnifyNormals();


            if (m.DisjointMeshCount > 0)
            {
                Mesh[] mDis = m.SplitDisjointPieces();
                Mesh mm = new Mesh();
                foreach (Mesh mPiece in mDis)
                {
                    if (mPiece.SolidOrientation() < 0) mPiece.Flip(false, false, true);
                    mm.Append(mPiece);
                }
                //mm.Ngons.AddPlanarNgons(tol);
                mm.FaceNormals.ComputeFaceNormals();
                mm.Normals.ComputeNormals();
                //mm.RebuildNormals();
                mm.Compact();
                mm.UnifyNormals();

                return mm;

            }
            else
            {
                return m;
            }

        }

        public static List<Extrusion> OgrMultiPolyToExtrusions(OSGeo.OGR.Geometry multipoly, Transform transform, double height, double min_height, bool underground)
        {
            OSGeo.OGR.Geometry sub_geom;
            List<Extrusion> eList = new List<Extrusion>();

            for (int i = 0; i < multipoly.GetGeometryCount(); i++)
            {
                sub_geom = multipoly.GetGeometryRef(i);
                Extrusion mP = Heron.Convert.OgrPolygonToExtrusion(sub_geom, transform, height, min_height, underground);
                eList.Add(mP);
                sub_geom.Dispose();
            }

            return eList;
        }

        public static List<IGH_GeometricGoo> OgrGeomToGHGoo(OSGeo.OGR.Geometry geom, Transform transform)
        {
            List<IGH_GeometricGoo> gGoo = new List<IGH_GeometricGoo>();
            
            switch (geom.GetGeometryType())
            {
                case wkbGeometryType.wkbGeometryCollection:
                case wkbGeometryType.wkbGeometryCollection25D:
                case wkbGeometryType.wkbGeometryCollectionM:
                case wkbGeometryType.wkbGeometryCollectionZM:
                    OSGeo.OGR.Geometry sub_geom;
                    for (int gi = 0; gi < geom.GetGeometryCount(); gi++)
                    {
                        sub_geom = geom.GetGeometryRef(gi);
                        gGoo.AddRange(GetGoo(sub_geom, transform));
                        sub_geom.Dispose();
                    }
                    break;

                default:
                    gGoo = GetGoo(geom, transform);
                    break;
            }

            return gGoo;
        }

        public static List<IGH_GeometricGoo> GetGoo(OSGeo.OGR.Geometry geom, Transform transform)
        {
            List<IGH_GeometricGoo> gGoo = new List<IGH_GeometricGoo>();

            OSGeo.OGR.Geometry sub_geom;

            //find appropriate geometry type in feature and convert to Rhino geometry
            switch (geom.GetGeometryType())
            {
                case wkbGeometryType.wkbPoint25D:
                case wkbGeometryType.wkbPointM:
                case wkbGeometryType.wkbPointZM:
                case wkbGeometryType.wkbPoint:
                    gGoo.Add(new GH_Point(Heron.Convert.OgrPointToPoint3d(geom, transform)));
                    break;

                case wkbGeometryType.wkbMultiPoint25D:
                case wkbGeometryType.wkbMultiPointZM:
                case wkbGeometryType.wkbMultiPointM:
                case wkbGeometryType.wkbMultiPoint:
                    List<GH_Point> gH_Points = new List<GH_Point>();
                    foreach (Point3d p in Heron.Convert.OgrMultiPointToPoint3d(geom, transform)) gH_Points.Add(new GH_Point(p));
                    gGoo.AddRange(gH_Points);
                    break;

                case wkbGeometryType.wkbLinearRing:
                    gGoo.Add(new GH_Curve(Heron.Convert.OgrLinestringToCurve(geom, transform)));
                    break;

                case wkbGeometryType.wkbLineString25D:
                case wkbGeometryType.wkbLineStringM:
                case wkbGeometryType.wkbLineStringZM:
                case wkbGeometryType.wkbLineString:
                    gGoo.Add(new GH_Curve(Heron.Convert.OgrLinestringToCurve(geom, transform)));
                    break;

                case wkbGeometryType.wkbMultiLineString25D:
                case wkbGeometryType.wkbMultiLineStringZM:
                case wkbGeometryType.wkbMultiLineStringM:
                case wkbGeometryType.wkbMultiLineString:
                    List<GH_Curve> gH_Curves = new List<GH_Curve>();
                    foreach (Curve crv in Heron.Convert.OgrMultiLinestringToCurves(geom, transform)) gH_Curves.Add(new GH_Curve(crv));
                    gGoo.AddRange(gH_Curves);
                    break;

                case wkbGeometryType.wkbPolygonZM:
                case wkbGeometryType.wkbPolygonM:
                case wkbGeometryType.wkbPolygon25D:
                case wkbGeometryType.wkbPolygon:
                    gGoo.Add(new GH_Mesh(Heron.Convert.OgrPolygonToMesh(geom, transform)));
                    break;

                case wkbGeometryType.wkbMultiPolygonZM:
                case wkbGeometryType.wkbMultiPolygon25D:
                case wkbGeometryType.wkbMultiPolygonM:
                case wkbGeometryType.wkbMultiPolygon:
                case wkbGeometryType.wkbSurface:
                case wkbGeometryType.wkbSurfaceZ:
                case wkbGeometryType.wkbSurfaceZM:
                case wkbGeometryType.wkbSurfaceM:
                case wkbGeometryType.wkbPolyhedralSurface:
                case wkbGeometryType.wkbPolyhedralSurfaceM:
                case wkbGeometryType.wkbPolyhedralSurfaceZ:
                case wkbGeometryType.wkbPolyhedralSurfaceZM:
                case wkbGeometryType.wkbTINZ:
                case wkbGeometryType.wkbTINM:
                case wkbGeometryType.wkbTINZM:
                case wkbGeometryType.wkbTIN:
                    Mesh[] mDis = Heron.Convert.OgrMultiPolyToMesh(geom, transform).SplitDisjointPieces();
                    foreach (var mPiece in mDis)
                    {
                        gGoo.Add(new GH_Mesh(mPiece));
                    }
                    break;

                default:

                    ///If Feature is of an unrecognized geometry type
                    ///Loop through geometry points

                    for (int gpc = 0; gpc < geom.GetPointCount(); gpc++)
                    {
                        double[] ogrPt = new double[3];
                        geom.GetPoint(gpc, ogrPt);
                        Point3d pt3D = new Point3d(ogrPt[0], ogrPt[1], ogrPt[2]);
                        pt3D.Transform(transform);
                        gGoo.Add(new GH_Point(pt3D));
                    }


                    for (int gi = 0; gi < geom.GetGeometryCount(); gi++)
                    {
                        sub_geom = geom.GetGeometryRef(gi);
                        List<Point3d> geom_list = new List<Point3d>();

                        for (int ptnum = 0; ptnum < sub_geom.GetPointCount(); ptnum++)
                        {
                            double[] pT = new double[3];
                            pT[0] = sub_geom.GetX(ptnum);
                            pT[1] = sub_geom.GetY(ptnum);
                            pT[2] = sub_geom.GetZ(ptnum);

                            Point3d pt3D = new Point3d();
                            pt3D.X = pT[0];
                            pt3D.Y = pT[1];
                            pt3D.Z = pT[2];

                            pt3D.Transform(transform);
                            gGoo.Add(new GH_Point(pt3D));
                        }
                        sub_geom.Dispose();
                    }
                    break;

            }

            return gGoo;
        }
        //////////////////////////////////////////////////////


        //////////////////////////////////////////////////////
        ///TODO: Converting Rhino/GH geometry type to GDAL geometry types

        public static OSGeo.OGR.Geometry Point3dToOgrPoint(Point3d pt3d, Transform transform)
        {
            pt3d.Transform(transform);
            OSGeo.OGR.Geometry ogrPoint = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPoint25D);
            ogrPoint.AddPoint(pt3d.X, pt3d.Y, pt3d.Z);

            return ogrPoint;
        }

        public static OSGeo.OGR.Geometry Point3dsToOgrMultiPoint(List<Point3d> points, Transform transform)
        {
            OSGeo.OGR.Geometry ogrPoints = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPoint25D);
            foreach (Point3d point in points)
            {
                ogrPoints.AddGeometry(Heron.Convert.Point3dToOgrPoint(point, transform));
            }

            return ogrPoints;
        }

        public static OSGeo.OGR.Geometry CurveToOgrLinestring(Curve curve, Transform transform)
        {
            Polyline pL = new Polyline();
            curve.TryGetPolyline(out pL);
            OSGeo.OGR.Geometry linestring = new OSGeo.OGR.Geometry(wkbGeometryType.wkbLineString25D);

            foreach (Point3d pt in pL)
            {
                pt.Transform(transform);
                linestring.AddPoint(pt.X, pt.Y, pt.Z);
            }

            return linestring;
        }

        public static OSGeo.OGR.Geometry CurvesToOgrMultiLinestring(List<Curve> curves, Transform transform)
        {
            OSGeo.OGR.Geometry multilinestring = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiLineString25D);

            foreach (Curve curve in curves)
            {
                Polyline pL = new Polyline();
                curve.TryGetPolyline(out pL);
                multilinestring.AddGeometry(Heron.Convert.CurveToOgrLinestring(curve, transform));
            }

            return multilinestring;
        }

        public static OSGeo.OGR.Geometry CurveToOgrRing(Curve curve, Transform transform)
        {
            Polyline pL = new Polyline();
            curve.TryGetPolyline(out pL);
            OSGeo.OGR.Geometry ring = new OSGeo.OGR.Geometry(wkbGeometryType.wkbLinearRing);

            if (pL[0] != pL[pL.Count-1])
            {
                pL.Add(pL[0]);
            }

            foreach (Point3d pt in pL)
            {
                pt.Transform(transform);
                ring.AddPoint(pt.X, pt.Y, pt.Z);
            }

            return ring;
        }

        public static OSGeo.OGR.Geometry CurveToOgrPolygon(Curve curve, Transform transform)
        {
            OSGeo.OGR.Geometry polygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPolygon25D);
            Polyline pL = new Polyline();
            curve.TryGetPolyline(out pL);
            polygon.AddGeometry(Heron.Convert.CurveToOgrRing(curve, transform));

            return polygon;
        }

        public static OSGeo.OGR.Geometry CurvesToOgrPolygon(List<Curve> curves, Transform transform)
        {
            OSGeo.OGR.Geometry polygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbPolygon25D);
            foreach (Curve curve in curves)
            {
                Polyline pL = new Polyline();
                curve.TryGetPolyline(out pL);
                polygon.AddGeometry(Heron.Convert.CurveToOgrRing(curve, transform));
            }

            return polygon;
        }

        public static OSGeo.OGR.Geometry MeshToMultiPolygon(Mesh mesh, Transform transform)
        {
            OSGeo.OGR.Geometry ogrMultiPolygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPolygon25D);
            //OSGeo.OGR.Geometry ogrMultiPolygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiSurfaceZ); ///GeoJson and KML don't support wkbMultiSurfaceZ


            foreach (var face in mesh.GetNgonAndFacesEnumerable())
            {
                Polyline pL = new Polyline();
                foreach (var index in face.BoundaryVertexIndexList())
                {
                    pL.Add(mesh.Vertices.Point3dAt(System.Convert.ToInt32(index)));
                }

                ogrMultiPolygon.AddGeometry(Heron.Convert.CurveToOgrPolygon(pL.ToNurbsCurve(), transform));
            }

            return ogrMultiPolygon;
        }

        public static OSGeo.OGR.Geometry MeshesToMultiPolygon(List<Mesh> meshes, Transform transform)
        {
            OSGeo.OGR.Geometry ogrMultiPolygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPolygon25D);
            //OSGeo.OGR.Geometry ogrMultiPolygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiSurfaceZ); ///GeoJson and KML don't support wkbMultiSurfaceZ

            Mesh m = new Mesh();
            foreach (var mesh in meshes)
            {
                m.Append(mesh);
                //ogrMultiPolygon.AddGeometry(Heron.Convert.MeshToMultiPolygon(mesh, transform));
            }
            ogrMultiPolygon.AddGeometry(Heron.Convert.MeshToMultiPolygon(m, transform));

            return ogrMultiPolygon;
        }


        //////////////////////////////////////////////////////




        public static string HttpToJson(string URL)
        {
            return HeronHttp.GetString(URL);
        }

        ///Returns an empty string if the download worked, otherwise the reason it did not
        public static string DownloadHttpImage(string URL, string filename, Func<string, string> check = null)
        {
            try
            {
                HeronHttp.DownloadFile(URL, filename, check);
            }
            catch (Exception e)
            {
                return e.Message;
            }

            return "";
        }

        ////////////////////////////////////////
        ///For use with slippy maps
        ///from Download Slippy Tiles https://gist.github.com/devdattaT/dd218d1ecdf6100bcf15
        ///also https://wiki.openstreetmap.org/wiki/Slippy_map_tilenames#C.23


        //download all tiles within bbox
        public static List<int> DegToNum(double lat_deg, double lon_deg, int zoom)
        {
            double lat_rad = Rhino.RhinoMath.ToRadians(lat_deg);
            int n = (1 << zoom);
            int xtile = (int)Math.Floor((lon_deg + 180.0) / 360 * n);
            int ytile = (int)Math.Floor((1 - Math.Log(Math.Tan(lat_rad) + (1 / Math.Cos(lat_rad))) / Math.PI) / 2.0 * n);
            if (xtile<0) { xtile = 0; }
            if (ytile<0) { ytile = 0; }
            return new List<int> { xtile, ytile };
        }


        public static List<double> DegToNumPixel(double lat_deg, double lon_deg, int zoom)
        {
            double lat_rad = Rhino.RhinoMath.ToRadians(lat_deg);
            int n = (1 << zoom); //2^zoom
            double xtile = (lon_deg + 180.0) / 360 * n;
            double ytile = (1 - Math.Log(Math.Tan(lat_rad) + (1 / Math.Cos(lat_rad))) / Math.PI) / 2.0 * n;
            return new List<double> { xtile, ytile };
        }

        public static List<double> NumToDeg(int xtile, int ytile, int zoom)
        {
            double n = Math.Pow(2, zoom);
            double lon_deg = xtile / n * 360 - 180;
            double lat_rad = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * ytile / n)));
            double lat_deg = Rhino.RhinoMath.ToDegrees(lat_rad);
            return new List<double> { lat_deg, lon_deg };
        }

        public static List<double> NumToDegPixel(double xtile, double ytile, int zoom)
        {
            double n = Math.Pow(2, zoom);
            double lon_deg = xtile / n * 360 - 180;
            double lat_rad = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * ytile / n)));
            double lat_deg = Rhino.RhinoMath.ToDegrees(lat_rad);
            return new List<double> { lat_deg, lon_deg };
        }

        //get the range of tiles that intersect with the bounding box of the polygon
        public static (Interval XRange, Interval YRange) GetTileRange(BoundingBox bnds, int zoom)
        {
            Point3d bndsMin = Convert.XYZToWGS(bnds.Min);
            Point3d bndsMax = Convert.XYZToWGS(bnds.Max);
            BoundingBox worldBox = new BoundingBox(-180, -90, 0, 180, 90, 0);
            if (!worldBox.Contains(bndsMin)) { bndsMin = worldBox.ClosestPoint(bndsMin); }
            if (!worldBox.Contains(bndsMax)) { bndsMax = worldBox.ClosestPoint(bndsMax); }

            double xm = bndsMin.X;
            double xmx = bndsMax.X;
            double ym = bndsMin.Y;
            double ymx = bndsMax.Y;
            List<int> starting = Convert.DegToNum(ymx, xm, zoom);
            List<int> ending = Convert.DegToNum(ym, xmx, zoom);
            ///Don't allow range to invert at lat/lon greater than the world
            if (ending[0] < starting[0]) { ending[0] = starting[0]+1; }
            if (ending[1] < starting[1]) { ending[1] = starting[1]+1; }
            var x_range = new Interval(starting[0], ending[0]);
            var y_range = new Interval(starting[1], ending[1]);
            return (x_range, y_range);
        }

        //get the tile as a polyline object
        public static Polyline GetTileAsPolygon(int z, int y, int x)
        {
            List<double> nw = Convert.NumToDeg(x, y, z);
            List<double> se = Convert.NumToDeg(x + 1, y + 1, z);
            double xm = nw[1];
            double xmx = se[1];
            double ym = se[0];
            double ymx = nw[0];
            Polyline tile_bound = new Polyline();
            tile_bound.Add(Convert.WGSToXYZ(new Point3d(xm, ym, 0)));
            tile_bound.Add(Convert.WGSToXYZ(new Point3d(xmx, ym, 0)));
            tile_bound.Add(Convert.WGSToXYZ(new Point3d(xmx, ymx, 0)));
            tile_bound.Add(Convert.WGSToXYZ(new Point3d(xm, ymx, 0)));
            tile_bound.Add(Convert.WGSToXYZ(new Point3d(xm, ym, 0)));
            return tile_bound;
        }

        //tell if the tile intersects with the given polyline
        public static bool DoesTileIntersect(int z, int y, int x, Curve polygon)
        {
            if (z < 10)
            {
                return true;
            }
            else
            {
                //get the four corners
                Polyline tile = GetTileAsPolygon(x, y, z);
                return (Rhino.Geometry.Intersect.Intersection.CurveCurve(polygon, tile.ToNurbsCurve(), Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance, Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance).Count > 0);
            }
        }

        //convert the generic URL to get the specific URL of the tile
        public static string GetZoomURL(int x, int y, int z, string url)
        {
            string u = url.Replace("{x}", x.ToString());
            u = u.Replace("{y}", y.ToString());
            u = u.Replace("{z}", z.ToString());
            return u;
        }

        public static string GetOSMURL(int timeout, string searchTerm, string left, string bottom, string right, string top, string url)
        {
            string search = "(node" + searchTerm + "; way" + searchTerm + "; relation" + searchTerm + ";);(._;>;);";
            string u = url.Replace("{timeout}", timeout.ToString());
            if (searchTerm.Length > 0)
            {
                u = u.Replace("{searchTerm}", search);
            }
            else { u = u.Replace("{searchTerm}", "(node;way;relation;);(._;>;);"); }
            u = u.Replace("{left}", left);
            u = u.Replace("{bottom}", bottom);
            u = u.Replace("{right}", right);
            u = u.Replace("{top}", top);
            return u;
        }


        private static readonly object _endpointsLock = new object();
        private static string _endpoints;
        private static DateTime _nextEndpointsTry = DateTime.MinValue;

        ///Get list of mapping service Endpoints
        ///Every map and REST component asks for this several times when it is created, so it is only downloaded once per Rhino session
        public static string GetEnpoints()
        {
            lock (_endpointsLock)
            {
                if (_endpoints == null && DateTime.UtcNow >= _nextEndpointsTry)
                {
                    try
                    {
                        string json = HeronHttp.GetString("https://raw.githubusercontent.com/blueherongis/Heron/master/HeronServiceEndpoints.json", 5);
                        Newtonsoft.Json.Linq.JObject.Parse(json); ///Only keep it if it is readable, a sign-in page for example is not
                        _endpoints = json;
                    }
                    catch (Exception)
                    {
                        ///Wait a minute before trying again, otherwise every new component would be slow when there is no internet
                        _nextEndpointsTry = DateTime.UtcNow.AddMinutes(1);
                    }
                }

                ///Use the embedded endpoints if there are issues loading from the web
                return _endpoints ?? System.Text.Encoding.Default.GetString(Properties.Resources.HeronServiceEndpoints);
            }
        }


        ///Check if cached images exist in cache folder
        public static bool CheckCacheImagesExist(List<string> filePaths)
        {
            foreach (string filePath in filePaths)
            {
                if (!File.Exists(filePath))
                    return false;
            }
            return true;
        }

        //////////////////////////////////////////////////////
        ///Convert Degree Minute Second (DMS) format to Decimal Degree (DD)
        ///Relies on regular expressions
        ///Escape double quotes by adding another double quote
        ///https://stackoverflow.com/questions/2148587/finding-quoted-strings-with-escaped-quotes-in-c-sharp-using-a-regular-expression
        ///Regex pattern from here
        ///https://www.regexlib.com/(A(01GR39szfGm1gLcdC4FCoPEJDFXu6LgRzwFx-1isNi69fZ3psu9BCC6xQRLCI08-mp4YPR2aya9kigMOk--fo1CP9WhvURrgSaKBoq5nBO0FZx4UYdIDOmf6CVWTvL5-0CMYvve2eO0C7V8jmxo4zhmwBNlD3k4IEHtggeP5JWiqxCVLAgvXn0aTRUgVXKmZ0))/Search.aspx?k=longitude&c=-1&m=-1&ps=20&AspxAutoDetectCookieSupport=1
        ///https://stackoverflow.com/questions/4123455/how-do-i-match-an-entire-string-with-a-regex
        ///https://stackoverflow.com/questions/5970961/regular-expression-javascript-convert-degrees-minutes-seconds-to-decimal-degree/5971628
        ///https://stackoverflow.com/questions/48534863/splitting-a-string-containing-a-longitude-or-latitude-expression-in-perl
        ///Latitude and Longitude in Degrees Minutes Seconds (DMS) zero padded, separated by spaces or : or (d, m, s) or (°, ', ") 
        ///or run together and followed by cardinal direction initial (N,S,E,W) Longitude Degree range: -180 to 180 Latitude Degree range: -90 to 90 
        ///Minute range: 0 to 60 Second range: 0.00 to 60.00 Note: Only seconds can have decimals places. A decimal point with no trailing digits is invalid.
        ///Examples of valid formats
        ///40:26:46N,079:56:55W | 40°26′47″N 079°58′36″W | 40d 26m 47s N 079d 58′ 36″ W | 90 00 00.0, 180 00 00.0 | 89 59 50.4141 S c | 00 00 00.0, 000 00 00.0

        public static double DMStoDDLon(string dms)
        {
            ///Regex pattern for verifying DMS Longitude is with -180 to 180
            var lonDMSPattern = @"[ ,]*(-?(180[ :°d]*00[ :\'\'m]*00(\.0+)?|(1[0-7][0-9]|0[0-9][0-9]|[0-9][0-9])[ :°d]*[0-5][0-9][ :\'\'m]*[0-5][0-9](\.\d+)?)[ :\?\""s]*(E|e|W|w)?)";
            
            ///Regex pattern DD Longitude is with -180 to 180
            var lonDDPattern = @"^(\+|-)?(?:180(?:(?:\.0{1,40})?)|(?:[0-9]|[1-9][0-9]|1[0-7][0-9])(?:(?:\.[0-9]{1,40})?))$";

            ///Get rid of any white spaces
            dms = dms.Trim();

            double coordinate = Double.NaN;

            ///Test if the Lon is DD format and return as double if valid
            if (Regex.Match(dms, lonDDPattern).Success)
            {
                return Double.Parse(dms, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
            }

            ///Else test if the Lon is DMS format and convert to double DD and return if valid
            else if (Regex.Match(dms, lonDMSPattern).Success && Regex.Match(dms, lonDMSPattern).Value.Length == dms.Length)
            {
                bool sw = dms.ToLower().EndsWith("w");
                int f = sw ? -1 : 1;
                var bits = Regex.Matches(dms, @"[\d.]+", RegexOptions.IgnoreCase);
                coordinate = 0;
                double result;
                for (int i = 0; i < bits.Count; i++)
                {
                    if (Double.TryParse(bits[i].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result))
                    {
                        coordinate += result / f;
                        f *= 60;
                    }
                }

                return coordinate;
            }

            ///If DD or DMS format is invalid, return NaN
            else
            {
                return coordinate;
            }
        }

        public static double DMStoDDLat(string dms)
        {
            ///Regex pattern for verifying DMS Latitude is with -90 to 90
            var latDMSPattern = @"(-?(90[ :°d]*00[ :\'\'m]*00(\.0+)?|[0-8][0-9][ :°d]*[0-5][0-9][ :\'\'m]*[0-5][0-9](\.\d+)?)[ :\?\""s]*(N|n|S|s)?)";
            
            ///Regex pattern DD Latitude is with -90 to 90
            var latDDPattern = @"^(\+|-)?(?:90(?:(?:\.0{1,40})?)|(?:[0-9]|[1-8][0-9])(?:(?:\.[0-9]{1,40})?))$";

            ///Get rid of any white spaces
            dms = dms.Trim();

            double coordinate = Double.NaN;

            ///Test if the Lat is DD format and return as double if valid
            if (Regex.Match(dms, latDDPattern).Success)
            {
                return Double.Parse(dms, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
            }
            
            ///Else test if the Lat is DMS format and convert to double DD and return if valid
            else if (Regex.Match(dms, latDMSPattern).Success && Regex.Match(dms, latDMSPattern).Value.Length == dms.Length)
            {
                bool sw = dms.ToLower().EndsWith("s");
                int f = sw ? -1 : 1;
                var bits = Regex.Matches(dms, @"[\d.]+", RegexOptions.IgnoreCase);
                coordinate = 0;
                double result;
                for (int i = 0; i < bits.Count; i++)
                {
                    if (Double.TryParse(bits[i].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result))
                    {
                        coordinate += result / f;
                        f *= 60;
                    }
                }
                return coordinate;
            }

            ///If DD or DMS format is invalid, return NaN
            else
            {
                return coordinate;
            }
        }

    }

    //////////////////////////////////////////////////////

    public static class BitmapExtension
    {
        public static void AddCommentsToJPG(this Bitmap bitmap, string comment)
        {
            //add tile range meta data to image comments
            //doesn't work for png, need to find a common ID between jpg and png
            //https://stackoverflow.com/questions/18820525/how-to-get-and-set-propertyitems-for-an-image/25162782#25162782
            var newItem = (System.Drawing.Imaging.PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(System.Drawing.Imaging.PropertyItem));
            newItem.Id = 40092;
            newItem.Type = 1;
            newItem.Value = Encoding.Unicode.GetBytes(comment);
            newItem.Len = newItem.Value.Length;
            bitmap.SetPropertyItem(newItem);
        }

        public static string GetCommentsFromJPG(this Bitmap bitmap)
        {
            //doesn't work for png
            System.Drawing.Imaging.PropertyItem prop = bitmap.GetPropertyItem(40092);
            string comment = Encoding.Unicode.GetString(prop.Value);
            return comment;
        }

        public static void AddCommentsToPNG(this Bitmap bitmap, string comment)
        {
            //add tile range meta data to image comments
            //ID:40094 doesn't seem to work for png and 40092 only works for JPG
            //https://stackoverflow.com/questions/18820525/how-to-get-and-set-propertyitems-for-an-image/25162782#25162782
            var newItem = (System.Drawing.Imaging.PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(System.Drawing.Imaging.PropertyItem));
            newItem.Id = 40094;
            newItem.Type = 1;
            newItem.Value = Encoding.Unicode.GetBytes(comment);
            newItem.Len = newItem.Value.Length;
            bitmap.SetPropertyItem(newItem);
        }

        public static string GetCommentsFromPNG(this Bitmap bitmap)
        {
            //doesn't work for png
            System.Drawing.Imaging.PropertyItem prop = bitmap.GetPropertyItem(40094);
            string comment = Encoding.Unicode.GetString(prop.Value);
            return comment;
        }
    }

    //////////////////////////////////////////////////////
    public static class ConvertSize
    {
        ///Convert bytes to other sizes.  Used in progress OSM download when total bytes is unknown and e is unable to determine download percent
        ///https://stackoverflow.com/questions/14488796/does-net-provide-an-easy-way-convert-bytes-to-kb-mb-gb-etc
        public enum SizeUnits
        {
            Byte, KB, MB, GB, TB, PB, EB, ZB, YB
        }

        public static string ToSize(this Int64 value, SizeUnits unit)
        {
            return (value / (double)Math.Pow(1024, (Int64)unit)).ToString("0.0");
        }
    }

}
