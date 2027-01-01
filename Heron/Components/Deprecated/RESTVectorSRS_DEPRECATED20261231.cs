// Get REST Vector as it was after v0.6.1. Retired on 2026-12-31 for the new Get REST Vector (Components/GIS REST/RESTVectorSRS.cs), which has an
// Output Type input in place of "Points Only" in the right-click menu. A new input would have broken the wires and settings of saved definitions, so this
// one is kept, hidden from the menu, and definitions saved with it open and work as before. Both use Web/RestFeatures.cs for the download.
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace Heron
{
    public class RESTVectorSRS_DEPRECATED20261231_OBSOLETE : HeronComponent
    {
        //Class Constructor
        public RESTVectorSRS_DEPRECATED20261231_OBSOLETE() : base("Get REST Vector", "RESTVector", "Get vector data from ArcGIS REST Services", "GIS REST")
        {

        }


        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for vector data", GH_ParamAccess.list);
            pManager.AddTextParameter("REST URL", "URL", "ArcGIS REST Service website to query", GH_ParamAccess.item);
            pManager.AddBooleanParameter("run", "get", "Go ahead to download vector data from the Service", GH_ParamAccess.item, false);

        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Field Names", "fieldNames", "List of data fields associated with vectors", GH_ParamAccess.list);
            pManager.AddTextParameter("Field Values", "fieldValues", "Data values associated with vectors", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeometry", "Feature geometry from REST vector data.  To output points only, select Points Only from component menu.", GH_ParamAccess.tree);
            pManager.AddTextParameter("RESTQuery", "RESTQuery", "Full text of REST query", GH_ParamAccess.tree);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>(0, boundary);

            string URL = string.Empty;
            DA.GetData<string>("REST URL", ref URL);
            if (!URL.EndsWith("/")) { URL = URL + "/"; }

            bool run = false;
            DA.GetData<bool>("run", ref run);

            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;

            ///Set transform from input spatial reference to Heron spatial reference
            ///TODO: verify the userSRS is valid
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            Message = SrsText.Label(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform userSRSToModelTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform heronToUserSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            ///Declare trees
            GH_Structure<GH_String> mapquery = new GH_Structure<GH_String>();
            GH_Structure<GH_Point> gsetUser = new GH_Structure<GH_Point>();
            GH_Structure<IGH_GeometricGoo> gGoo = new GH_Structure<IGH_GeometricGoo>();
            GH_Structure<GH_String> fset = new GH_Structure<GH_String>();
            GH_Structure<GH_String> fieldnames = new GH_Structure<GH_String>();


            for (int i = 0; i < boundary.Count; i++)
            {

                GH_Path cpath = new GH_Path(i);
                BoundingBox bbox = boundary[i].GetBoundingBox(false);
                bbox.Transform(heronToUserSRSTransform);

                ///Ask in the Heron SRS.  If it has no number, not every service knows it.  Then ask in longitude and latitude (4326), which
                ///they all know.  The features are moved to the Heron SRS below either way
                string askIn = "4326";
                if (SrsText.HasArcGisNumber(heronSRS)) askIn = SrsText.ForArcGis(heronSRS);
                else
                {
                    using var placement = new HeronPlacement();
                    BoundingBox model = boundary[i].GetBoundingBox(false);
                    var area = placement.AreaToWgs(new Rectangle3d(Plane.WorldXY, model.Min, model.Max).ToPolyline());
                    bbox = new BoundingBox(area.minLon, area.minLat, 0, area.maxLon, area.maxLat, 0);
                }

                ///The query in two parts, because the features that don't fit in one answer are asked for by ID instead of by area
                string where = "geometry=" + bbox.Min.X + "%2C" + bbox.Min.Y + "%2C" + bbox.Max.X + "%2C" + bbox.Max.Y +
                  "&geometryType=esriGeometryEnvelope&inSR=" + askIn +
                  "&spatialRel=esriSpatialRelIntersects";
                string answer = "relationParam=&outFields=*" +
                  "&returnGeometry=true" +
                  "&maxAllowableOffset=" +
                  "&geometryPrecision=" +
                  "&outSR=" + askIn +
                  "&returnIdsOnly=false" +
                  "&returnCountOnly=false" +
                  "&orderByFields=" +
                  "&groupByFieldsForStatistics=&outStatistics=" +
                  "&returnZ=true" +
                  "&returnM=false" +
                  "&gdbVersion=" +
                  "&returnDistinctValues=false" +
                  "&f=json";
                string restquery = URL + "query?where=&text=&objectIds=&time=&" + where + "&" + answer;

                mapquery.Append(new GH_String(restquery), cpath);

                if (run)
                {
                    //string result = Heron.Convert.HttpToJson(restquery);

                    ///Heron downloads the features itself, so that it can check that each one came exactly once (issue #100).  See Web/RestFeatures.cs
                    RestFeatures download;
                    try { download = RestFeatures.Download(URL, where, answer, restquery); }
                    catch (System.Net.Http.HttpRequestException e)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary " + i + ": the features couldn't be downloaded.  " + e.Message);
                        continue;
                    }
                    catch (Exception e) when (e is UriFormatException || e is InvalidOperationException || e is NotSupportedException)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary " + i + ": the features couldn't be downloaded.  This isn't a complete web address: " + WebErrors.HideKeys(URL));
                        continue;
                    }

                    if (download.Missing > 0)
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Boundary {i}: {download.Missing} of the {download.InArea} features didn't come, even after asking again.  " +
                            "Try again later, or use a smaller boundary.");
                    else if (download.SentAtOnce > 0)
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Boundary {i}: the service sends {download.SentAtOnce} features at once, so the {download.InArea} features were downloaded in parts, in order of their ID.");
                    if (download.NoIds)
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Boundary {i} has more features than the service sends at once, and this layer has no IDs to check them with.  " +
                            "Some features may be missing or there twice.  Use smaller boundaries to be sure.");

                    ///GDAL reads the features from memory.  Only for a layer without IDs does it ask the service for the next pages itself.  Without a
                    ///limit it would wait forever for a service that has gone quiet.  "using" keeps the limit until the end of this block
                    const int quietSeconds = 100;
                    using var limit = new GdalTimeLimit(quietSeconds);
                    using var memory = new GdalMemoryFile(download.NoIds ? "" : download.Json, ".json");

                    OSGeo.OGR.DataSource dataSource = null;
                    string gdalSays = "";
                    try { dataSource = OSGeo.OGR.Ogr.Open("ESRIJSON:" + (download.NoIds ? restquery : memory.Path), 0); }
                    catch (ApplicationException e) { gdalSays = e.Message; }

                    if (dataSource == null)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary " + i + ": the service's answer couldn't be read as features.  " +
                            "Check that the address is that of one layer, and ends in its number.  " + WebErrors.HideKeys(gdalSays));
                        continue;
                    }


                    ///Loop through each layer. Likely not any layers in a REST service
                    for (int iLayer = 0; iLayer < dataSource.GetLayerCount(); iLayer++)
                    {
                        OSGeo.OGR.Layer ogrLayer = dataSource.GetLayerByIndex(iLayer);

                        if (ogrLayer == null)
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Boundary {i}: layer {iLayer} of the service's answer couldn't be read.");
                            continue;
                        }

                        long count = ogrLayer.GetFeatureCount(1);
                        int featureCount = System.Convert.ToInt32(count);
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Layer #{iLayer} {ogrLayer.GetName()} has {featureCount} features");

                        OSGeo.OGR.FeatureDefn def = ogrLayer.GetLayerDefn();

                        ///Get the field names
                        for (int iAttr = 0; iAttr < def.GetFieldCount(); iAttr++)
                        {
                            ///TODO: Look into GetAlternativeNameRef() for field aliases (more readable) available in GDAL 3.2
                            OSGeo.OGR.FieldDefn fdef = def.GetFieldDefn(iAttr);
                            fieldnames.Append(new GH_String(fdef.GetNameRef()), new GH_Path(i, iLayer));
                        }

                        ///Loop through geometry
                        OSGeo.OGR.Feature feat;
                        def = ogrLayer.GetLayerDefn();

                        int m = 0;
                        int noGeometry = 0;
                        while ((feat = ogrLayer.GetNextFeature()) != null)
                        {
                            ///A feature can have attributes but no geometry (issue #52).  Keep its attributes,
                            ///leave its branch in Feature Geometry empty so the branches still line up, and count it
                            if (feat.GetGeometryRef() == null)
                            {
                                var emptyPath = new GH_Path(i, iLayer, m);
                                gGoo.EnsurePath(emptyPath);
                                for (int iField = 0; iField < feat.GetFieldCount(); iField++)
                                {
                                    if (feat.IsFieldSet(iField)) fset.Append(new GH_String(feat.GetFieldAsString(iField)), emptyPath);
                                    else fset.Append(new GH_String("null"), emptyPath);
                                }
                                noGeometry++;
                                m++;
                                feat.Dispose();
                                continue;
                            }

                            OSGeo.OGR.Geometry geomUser = feat.GetGeometryRef().Clone();
                            OSGeo.OGR.Geometry sub_geomUser;

                            ///Assign geometry to heronSRS if not set in source
                            if (geomUser.GetSpatialReference() == null) { geomUser.AssignSpatialReference(heronSRS); }

                            geomUser.TransformTo(heronSRS);

                            if (feat.GetGeometryRef() != null)
                            {
                                if (!pointsOnly)
                                {
                                    ///Convert GDAL geometries to IGH_GeometricGoo
                                    gGoo.AppendRange(Heron.Convert.OgrGeomToGHGoo(geomUser, userSRSToModelTransform), new GH_Path(i, iLayer, m));

                                    /// Get Feature Values
                                    if (fset.PathExists(new GH_Path(i, iLayer, m)))
                                    {
                                        fset.get_Branch(new GH_Path(i, iLayer, m)).Clear();
                                    }
                                    for (int iField = 0; iField < feat.GetFieldCount(); iField++)
                                    {
                                        OSGeo.OGR.FieldDefn fdef = def.GetFieldDefn(iField);
                                        if (feat.IsFieldSet(iField))
                                        {
                                            fset.Append(new GH_String(feat.GetFieldAsString(iField)), new GH_Path(i, iLayer, m));
                                        }
                                        else
                                        {
                                            fset.Append(new GH_String("null"), new GH_Path(i, iLayer, m));
                                        }
                                    }
                                    ///End get Feature Values
                                }

                                else
                                {
                                    ///Start get points if open polylines and points
                                    for (int gpc = 0; gpc < geomUser.GetPointCount(); gpc++)
                                    {
                                        ///Loop through geometry points for User SRS
                                        double[] ogrPtUser = new double[3];
                                        geomUser.GetPoint(gpc, ogrPtUser);
                                        Point3d pt3DUser = new Point3d(ogrPtUser[0], ogrPtUser[1], ogrPtUser[2]);
                                        pt3DUser.Transform(userSRSToModelTransform);

                                        gGoo.Append(new GH_Point(pt3DUser), new GH_Path(i, iLayer, m));
                                        ///End loop through geometry points


                                        /// Get Feature Values
                                        if (fset.PathExists(new GH_Path(i, iLayer, m)))
                                        {
                                            fset.get_Branch(new GH_Path(i, iLayer, m)).Clear();
                                        }
                                        for (int iField = 0; iField < feat.GetFieldCount(); iField++)
                                        {
                                            OSGeo.OGR.FieldDefn fdef = def.GetFieldDefn(iField);
                                            if (feat.IsFieldSet(iField))
                                            {
                                                fset.Append(new GH_String(feat.GetFieldAsString(iField)), new GH_Path(i, iLayer, m));
                                            }
                                            else
                                            {
                                                fset.Append(new GH_String("null"), new GH_Path(i, iLayer, m));
                                            }
                                        }
                                        ///End Get Feature Values
                                    }
                                    ///End getting points if open polylines or points


                                    ///Start getting points if closed polylines and multipolygons
                                    for (int gi = 0; gi < geomUser.GetGeometryCount(); gi++)
                                    {
                                        sub_geomUser = geomUser.GetGeometryRef(gi);
                                        OSGeo.OGR.Geometry subsub_geomUser;

                                        if (sub_geomUser.GetGeometryCount() > 0)
                                        {
                                            for (int n = 0; n < sub_geomUser.GetGeometryCount(); n++)
                                            {
                                                subsub_geomUser = sub_geomUser.GetGeometryRef(n);

                                                for (int ptnum = 0; ptnum < subsub_geomUser.GetPointCount(); ptnum++)
                                                {
                                                    ///Loop through geometry points for User SRS
                                                    double[] ogrPtUser = new double[3];
                                                    subsub_geomUser.GetPoint(ptnum, ogrPtUser);
                                                    Point3d pt3DUser = new Point3d(ogrPtUser[0], ogrPtUser[1], ogrPtUser[2]);
                                                    pt3DUser.Transform(userSRSToModelTransform);

                                                    gGoo.Append(new GH_Point(pt3DUser), new GH_Path(i, iLayer, m, gi, n));
                                                    ///End loop through geometry points
                                                }
                                                subsub_geomUser.Dispose();
                                            }
                                        }

                                        else
                                        {
                                            for (int ptnum = 0; ptnum < sub_geomUser.GetPointCount(); ptnum++)
                                            {
                                                ///Loop through geometry points for User SRS
                                                double[] ogrPtUser = new double[3];
                                                sub_geomUser.GetPoint(ptnum, ogrPtUser);
                                                Point3d pt3DUser = new Point3d(ogrPtUser[0], ogrPtUser[1], ogrPtUser[2]);
                                                pt3DUser.Transform(userSRSToModelTransform);

                                                gGoo.Append(new GH_Point(pt3DUser), new GH_Path(i, iLayer, m, gi));

                                                ///End loop through geometry points
                                            }
                                        }

                                        sub_geomUser.Dispose();

                                        /// Get Feature Values
                                        if (fset.PathExists(new GH_Path(i, iLayer, m)))
                                        {
                                            fset.get_Branch(new GH_Path(i, iLayer, m)).Clear();
                                        }
                                        for (int iField = 0; iField < feat.GetFieldCount(); iField++)
                                        {
                                            OSGeo.OGR.FieldDefn fdef = def.GetFieldDefn(iField);
                                            if (feat.IsFieldSet(iField))
                                            {
                                                fset.Append(new GH_String(feat.GetFieldAsString(iField)), new GH_Path(i, iLayer, m));
                                            }
                                            else
                                            {
                                                fset.Append(new GH_String("null"), new GH_Path(i, iLayer, m));
                                            }
                                        }
                                        ///End Get Feature Values
                                    }///End closed polygons and multipolygons
                                }///End points only
                            }
                            m++;
                            geomUser.Dispose();
                            feat.Dispose();
                        }///end while loop through features

                        if (noGeometry > 0)
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Layer #{iLayer} has {noGeometry} feature" + (noGeometry == 1 ? "" : "s") +
                                " with no geometry. Their attributes are in Field Values, and their branches in Feature Geometry are empty.");
                        }

                    }
                    dataSource.Dispose();
                }
            }

            ///Not the most elegant way of setting outputs only on run
            if (run)
            {
                if (fieldnames.PathCount > 0) DA.SetDataList(0, fieldnames.get_Branch(0)); // none if nothing could be downloaded
                DA.SetDataTree(1, fset);
                DA.SetDataTree(2, gGoo);
            }
            DA.SetDataTree(3, mapquery);

        }

        private bool pointsOnly = false;
        public bool PointsOnly
        {
            get { return pointsOnly; }
            set
            {
                pointsOnly = value;
                if ((!pointsOnly))
                {
                    Message = string.Empty;
                }
                else
                {
                    Message = "Points Only";
                }
            }
        }
        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            ToolStripMenuItem item = Menu_AppendItem(menu, "Points Only", Menu_PointsOnlyChecked, true, PointsOnly);
            item.ToolTipText = "Output only the points which make up the feature geometry.  If unchecked, the feature geometry will be output.";
        }

        private void Menu_PointsOnlyChecked(object sender, EventArgs e)
        {
            RecordUndoEvent("PointsOnly");
            PointsOnly = !PointsOnly;
            ExpireSolution(true);
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetBoolean("PointsOnly", PointsOnly);
            return base.Write(writer);
        }
        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            PointsOnly = reader.GetBoolean("PointsOnly");
            return base.Read(reader);
        }

        public override GH_Exposure Exposure => GH_Exposure.hidden;

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_get_rest_vector;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{A4568BD9-BE40-46B9-B7C8-8890764F947D}"); }
        }
    }
}
