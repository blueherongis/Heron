using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using OSGeo.OSR;
using OSGeo.OGR;
using OSGeo.GDAL;
using Rhino.Geometry;
using Rhino.DocObjects;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Heron
{
    ///IUsesHeronSrs: Set SRS recomputes it when the SRS or the vertical datum changes.
    ///The shapes are made in VectorShapes.cs, and FeatureGeometryParam.cs bakes them with their data.
    public class ImportVectorSRS : HeronComponent, IUsesHeronSrs
    {
        //Class Constructor
        public ImportVectorSRS() : base("Import Vector", "IV", "Import vector GIS data clipped to a boundary, including SHP, GeoJSON, OSM, KML, MVT and GDB folders.  " +
            "Use it for building footprints, roads, parcels and other map data from a city or GIS department.  " +
            "Use the SetSRS component to set the spatial reference system used by this component.  " +
            "If the Rhino file has no Earth Anchor Point, it is set to the center of the data, so that the data comes in around 0,0.  " +
            "If the file names its vertical datum, 3D heights are converted to the vertical datum set in Set SRS (EGM2008 by default).", "GIS Import | Export")
        {

        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Closed curve(s) around the area to import.  Features that touch the inside come in whole.  " +
                "Curves on the same branch will be considered as one polygon for clipping.", GH_ParamAccess.tree);
            pManager.AddTextParameter("File Path", "filepath", "File path(s) for the vector data source(s).  Branches of File Path are matched one to one with branches of Boundary; " +
                "a single branch of either is used with every branch of the other.  Several files on one branch each get their own sub-branch.", GH_ParamAccess.tree);
            pManager.AddBooleanParameter("Clipped", "clipped", "True (the default) imports only the features that touch the boundary.  Without a boundary, only Data Extents and Fields come in, and the Info output gives " +
                "the number of features.  Use that to look at a large file first, because importing many features takes time and Grasshopper is locked until it is done.  " +
                "False imports every feature in the file, and the boundary isn't used.", GH_ParamAccess.item, true);
            pManager.AddParameter(VectorShapes.NewInput(), VectorShapes.InputName, "outputType", VectorShapes.InputHover, GH_ParamAccess.item);
            pManager[0].Optional = true;
            Message = HeronSRS.Instance.SRS;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "What was imported from each file, one branch {input path;file} for each: the number of features, the layers with their coordinate system and heights, and notes such as features without a shape.", GH_ParamAccess.tree);
            pManager.AddCurveParameter("Data Extents", "extents", "Bounding box of all vector data source features.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Fields", "fields", "Names of the data fields, one branch {input path;file;layer} for each layer.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Values", "values", "Values of the fields, in the same order, one branch {input path;file;layer;feature} for each feature.  A field without a value, which the feature doesn't have or which is empty in the database, is null, shown as <null> in a Panel, and keeps its place in the list.  An empty text stays empty.", GH_ParamAccess.tree);
            ///A geometry output that bakes the values along with the shapes
            pManager.AddParameter(new FeatureGeometryParam(), "Feature Geometry", "featureGeometry", "The shapes of each feature, on the same branches as Values: points, curves for lines, and for polygons what Output Type says.  " +
                "With Points Only, the points of polygons and of features with several parts are on sub-branches of the feature.  " +
                "Baked from here or from the component, each object gets its fields and values as attribute user text.  If there is a field called name, in any capitals, it becomes the object's name.", GH_ParamAccess.tree);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {

            ///Gather GHA inputs
            GH_Structure<GH_Curve> boundaryTree = new GH_Structure<GH_Curve>();
            DA.GetDataTree<GH_Curve>("Boundary", out boundaryTree);

            GH_Structure<GH_String> shpFilePathTree = new GH_Structure<GH_String>();
            DA.GetDataTree<GH_String>("File Path", out shpFilePathTree);

            bool clipIt = true;
            DA.GetData("Clipped", ref clipIt);
            if (!VectorShapes.ReadInput(this, DA, out VectorOutput outputType)) return;

            ///Declare trees
            GH_Structure<GH_Curve> featureExtents = new GH_Structure<GH_Curve>();
            GH_Structure<GH_String> fieldNames = new GH_Structure<GH_String>();
            GH_Structure<GH_String> fieldValues = new GH_Structure<GH_String>();
            GH_Structure<IGH_GeometricGoo> featureGoo = new GH_Structure<IGH_GeometricGoo>();

            var info = new VectorInfo(this);
            ///The features that were read, with the branch each one goes to
            var toConvert = new List<(GH_Path Path, OSGeo.OGR.Geometry Shape)>();
            ///How many features were counted but not read, because Clipped is True and there is no boundary.  -1 if that didn't happen
            long notRead = -1;

            ///GDAL setup
            ///Some preliminary testing has been done to read SHP, GeoJSON, OSM, KML, MVT, GML and GDB
            ///It can be spotty with KML, MVT and GML and doesn't throw informative errors.  Likely has to do with getting a valid CRS and 
            ///TODO: resolve errors with reading KML, MVT, GML.
            if (!Heron.GdalConfiguration.Configure(this)) return;
            string userSRStext = HeronSRS.Instance.SRS;


            ///Set transform from input spatial reference to Heron spatial reference
            ///TODO: verify the userSRS is valid
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            Message = SrsText.Label(heronSRS);

            ///Without an EAP, set it from the data first, before anything is placed.  All files and layers then use the same one
            string eapFile = null, eapNote = null;
            if (!ModelLocation.IsSet && !SetEarthAnchorPoint(shpFilePathTree, out VectorInfo problems, out eapFile, out eapNote))
            {
                DA.SetDataTree(0, problems.ToTree());
                return;
            }

            ///Apply EAP to HeronSRS
            Transform userSRSToHeronSRSTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform heronSRSToUserSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            ///Pair the branches of Boundary and File Path the way Grasshopper components usually do: branch 1 with branch 1,
            ///branch 2 with branch 2 and so on.  A tree with fewer branches (such as a single boundary for many files, or no
            ///boundary at all) repeats its last branch for the rest.  Outputs follow the paths of the tree with more branches.
            int boundaryCount = boundaryTree.Branches.Count;
            int fileBranchCount = shpFilePathTree.Branches.Count;
            int pairCount = Math.Max(Math.Max(boundaryCount, 1), fileBranchCount);

            for (int pair = 0; pair < pairCount; pair++)
            {
                int boundaryBranch = Math.Min(pair, boundaryCount - 1);   // -1 when there is no boundary
                int fileBranch = Math.Min(pair, fileBranchCount - 1);
                var files = fileBranch >= 0 ? shpFilePathTree.get_Branch(fileBranch) : new List<GH_String>();
                GH_Path pairPath = fileBranchCount >= boundaryCount
                    ? (fileBranch >= 0 ? shpFilePathTree.get_Path(fileBranch) : new GH_Path(pair))
                    : boundaryTree.get_Path(boundaryBranch);

                ///Cast a list GH_Curves to Curves
                List<Curve> boundaryList = new List<Curve>();

                ///Setup for clipping polygon
                Mesh boundaryMesh = new Mesh();
                bool boundaryNotNull = true, boundaryValid = true, boundaryClosed = true;
                ///What is wrong with the boundary, for the Info of each file on this branch
                string boundaryProblem = null;

                if (boundaryBranch >= 0)
                {
                    foreach (var boundary in boundaryTree.get_Branch(boundaryBranch))
                    {
                        Curve crv = null;
                        GH_Convert.ToCurve(boundary, ref crv, GH_Conversion.Primary);
                        boundaryList.Add(crv);
                    }

                    ///Create polygon for clipping geometry
                    if (boundaryList.Count > 0 && clipIt)
                    {
                        ///Check if boundaries are closed and valid 
                        foreach (var b in boundaryList)
                        {
                            if (b == null)
                            {
                                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, boundaryProblem = "One or more clipping boundaries is null. Make sure all boundaries are closed and valid.");
                                boundaryNotNull = false;
                            }
                            else if (!b.IsValid)
                            {
                                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, boundaryProblem = "Clipping boundary is not valid.");
                                boundaryValid = false;
                            }
                            else if (!b.IsClosed)
                            {
                                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, boundaryProblem = "Clipping boundaries must be closed curves.");
                                boundaryClosed = false;
                            }
                        }
                        if (boundaryNotNull && boundaryValid && boundaryClosed)
                        {
                            Brep[] boundarySurface = Brep.CreatePlanarBreps(boundaryList, DocumentTolerance());
                            foreach (var srf in boundarySurface)
                            {
                                boundaryMesh.Append(Mesh.CreateFromBrep(srf, MeshingParameters.Default));
                            }
                        }
                        else
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Unable to create clipping boundary from input curves.");
                        }
                    }
                }

                ///Loop through the files on this pair's File Path branch, each in its own sub-branch of the pair's path
                for (int index = 0; index < files.Count; index++)
                {
                    var path = pairPath.AppendElement(index);
                    string dataSourceString = (files[index] as GH_String)?.Value;
                    info.StartFile(path, dataSourceString);
                    if (string.IsNullOrWhiteSpace(dataSourceString)) continue;


                    ///TODO: Look into translating data to HeronSRS first with Ogr2Ogr
                    ///Create virtual datasource to be converted later
                    ///Using geojson as a flexible base file type which can be converted later with ogr2ogr
                    //OSGeo.OGR.Driver memDriver = Ogr.GetDriverByName("GeoJSON");
                    //DataSource ds = memDriver.CreateDataSource("/vsimem/out.geojson", null);
                    //string options = "-overwrite -t_srs " + HeronSRS.Instance.SRS;
                    //var re = new System.Text.RegularExpressions.Regex("(?<=\")[^\"]*(?=\")|[^\" ]+");
                    //string[] ogr2ogrOptions = re.Matches(options).Cast<Match>().Select(m => m.Value).ToArray();


                    ///Load the datasource
                    DataSource dataSource = CreateDataSourceSRS(dataSourceString, info);
                    ///The message is already on the component.  The other files can still be read
                    if (dataSource == null) continue;
                    info.Say("Coordinates: " + Message + ", from Set SRS");
                    if (eapNote != null && dataSourceString == eapFile) { info.Warn(eapNote); eapNote = null; }   ///once, with the file it came from
                    if (boundaryProblem != null) info.Say(boundaryProblem);
                    if (!clipIt) info.Say((boundaryList.Count > 0 ? "There is a boundary, but Clipped is False" : "Clipped is False") + ", so everything in the file is imported.");
                    else if (boundaryList.Count == 0) info.Say("Only the extents and fields are shown, because Clipped is True and there is no boundary.");
                    if (dataSource.GetLayerCount() == 0) info.Say("There are no layers in this file.");

                    ///Loop through each layer. Layers usually occur in Geodatabase GDB format. SHP usually has only one layer.
                    for (int iLayer = 0; iLayer < dataSource.GetLayerCount(); iLayer++)
                    {
                        OSGeo.OGR.Layer ogrLayer = dataSource.GetLayerByIndex(iLayer);
                        
                        var layerPath = path.AppendElement(iLayer);

                        info.StartLayer(layerPath);
                        if (ogrLayer == null)
                        {
                            info.Warn("Layer " + iLayer + " of this file couldn't be read.", GH_RuntimeMessageLevel.Error);
                            continue;
                        }

                        long count = ogrLayer.GetFeatureCount(1);
                        info.Count(0, count);

                        ///Get the spatial reference of the input vector file and set to WGS84 if not known
                        OSGeo.OSR.SpatialReference sourceSRS = new SpatialReference(Osr.SRS_WKT_WGS84_LAT_LONG);
                        string spatialReference = GetSpatialReferenceSRS(ogrLayer, iLayer, dataSource, sourceSRS, out string aboutSrs);
                        info.Say($"Layer #{iLayer} {ogrLayer.GetName()}: {count:N0} " + (count == 1 ? "feature" : "features") + ", " + aboutSrs);
                        sourceSRS.SetFromUserInput(spatialReference);
                        ///Kept for the "Set Heron SRS to this data's SRS" menu item: the first layer's
                        if (iLayer == 0) sourceSRS.ExportToWkt(out _dataSrs, null);

                        ///Heights: from the file's vertical datum, if it names one, to the one set in Set SRS (see VerticalDatums.cs)
                        var heights = new HeightConverter(sourceSRS, HeronSRS.Instance.VerticalDatum);

                        ///Get OGR envelope of the data in the layer in the sourceSRS
                        OSGeo.OGR.Envelope envelopeOgr = new OSGeo.OGR.Envelope();
                        ogrLayer.GetExtent(envelopeOgr, 1);

                        ///These transforms move and scale in order to go from heronSRS to XYZ and vice versa
                        Transform heronSRSToSourceSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(sourceSRS);

                        ///Get bounding box based on OGR envelope.  When using a different SRS from the source, the envelope will be skewed, so 
                        OSGeo.OGR.Geometry envelopeRing = new OSGeo.OGR.Geometry(wkbGeometryType.wkbLinearRing);
                        envelopeRing.AddPoint(envelopeOgr.MinX, envelopeOgr.MinY, 0.0);
                        envelopeRing.AddPoint(envelopeOgr.MaxX, envelopeOgr.MinY, 0.0);
                        envelopeRing.AddPoint(envelopeOgr.MaxX, envelopeOgr.MaxY, 0.0);
                        envelopeRing.AddPoint(envelopeOgr.MinX, envelopeOgr.MaxY, 0.0);
                        envelopeRing.AddPoint(envelopeOgr.MinX, envelopeOgr.MinY, 0.0);
                        envelopeRing.AssignSpatialReference(sourceSRS);
                        envelopeRing.TransformTo(heronSRS);

                        Curve envelopePolyline = Heron.Convert.OgrRingToCurve(envelopeRing, userSRSToHeronSRSTransform);

                        var envelopeBox = envelopePolyline.GetBoundingBox(false);
                        Rectangle3d recUser = new Rectangle3d(Plane.WorldXY, envelopeBox.Corner(true, true, true), envelopeBox.Corner(false, false, false));

                        featureExtents.Append(new GH_Curve(recUser.ToNurbsCurve()), layerPath);
                        ///Add skewed envelope in sourceSRS if preferred
                        //featureExtents.Append(new GH_Curve(envelopePolyline), new GH_Path(iLayer));


                        ///Get the field names
                        OSGeo.OGR.FeatureDefn def = ogrLayer.GetLayerDefn();
                        for (int iAttr = 0; iAttr < def.GetFieldCount(); iAttr++)
                        {
                            OSGeo.OGR.FieldDefn fdef = def.GetFieldDefn(iAttr);
                            fieldNames.Append(new GH_String(fdef.GetNameRef()), layerPath);
                        }

                        ///Check if boundary is inside extents
                        bool isOutside = false;
                        if (boundaryList.Count > 0 && clipIt)
                        {
                            foreach (var b in boundaryList)
                            {
                                if (boundaryNotNull && boundaryValid && boundaryClosed)
                                {
                                    if (VectorShapes.IsOutside(b, recUser, Rhino.RhinoDoc.ActiveDoc.ModelAbsoluteTolerance))
                                    {
                                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "One or more clipping boundaries may be outside the bounds of the vector datasource.");
                                        isOutside = true;
                                    }
                                }
                            }
                        }

                        ///A layer without any shapes, such as a table, has no extents to compare with the boundary.  Its values still come in.
                        ///A layer with a single point has extents without a size too, but that point can be clipped like any other
                        if (!recUser.IsValid || (recUser.Height == 0 && recUser.Width == 0 && clipIt && !VectorShapes.HasShapes(ogrLayer)))
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "One or more vector datasource bounds are not valid.");
                            info.Say($"Layer #{iLayer} has no extents to compare with the boundary, so only its values came in.");
                            OSGeo.OGR.Feature feat;
                            int m = 0;

                            while ((feat = ogrLayer.GetNextFeature()) != null)
                            {
                                var values = VectorShapes.ReadValues(feat);
                                if (values.Count > 0) fieldValues.AppendRange(values, layerPath.AppendElement(m));
                                m++;
                                feat.Dispose();
                            }
                            info.Count(m, count);
                        }

                        ///Nothing to clip with: the features are only counted, so that even a very large file shows its extents quickly
                        else if (boundaryList.Count == 0 && clipIt) notRead = Math.Max(0, notRead) + count;

                        else
                        {

                            if (isOutside) info.Say($"Layer #{iLayer} may be outside the boundary.");

                            ///From here on GDAL only gives the features that touch the boundary
                            ///http://pcjericks.github.io/py-gdalogr-cookbook/vector_layers.html
                            if (clipIt)
                            {
                                OSGeo.OGR.Geometry clippingPolygon = Heron.Convert.MeshToMultiPolygon(boundaryMesh, heronSRSToUserSRSTransform);
                                clippingPolygon.AssignSpatialReference(heronSRS);
                                clippingPolygon.TransformTo(sourceSRS);
                                ogrLayer.SetSpatialFilter(clippingPolygon);
                            }

                            ///Loop through geometry
                            OSGeo.OGR.Feature feat;

                            using var toHeronSRS = new SharedTransform(heronSRS);

                            int m = 0;
                            int noGeometry = 0;
                            bool anyHeights = false;
                            while ((feat = ogrLayer.GetNextFeature()) != null)
                            {
                                var featurePath = layerPath.AppendElement(m);
                                m++;

                                ///Get Feature Values, once for each feature
                                var values = VectorShapes.ReadValues(feat);
                                if (values.Count > 0) fieldValues.AppendRange(values, featurePath);

                                ///A feature can have attributes but no geometry (issue #52).  Keep its attributes,
                                ///leave its branch in Feature Geometry empty so the branches still line up, and count it
                                var ownShape = feat.GetGeometryRef();
                                if (ownShape == null || ownShape.IsEmpty())
                                {
                                    featureGoo.EnsurePath(featurePath);
                                    noGeometry++;
                                    feat.Dispose();
                                    continue;
                                }

                                ///A copy to work with.  Arcs, as in some geodatabases, become short straight lines
                                OSGeo.OGR.Geometry geomUser = ownShape.GetLinearGeometry(0, null);

                                if (geomUser.GetSpatialReference() == null) { geomUser.AssignSpatialReference(sourceSRS); }

                                anyHeights |= geomUser.Is3D() != 0;
                                ///Heights first, while the points are still in the file's coordinate system
                                heights.Convert(geomUser);

                                ///From the file's coordinate system to the one in Set SRS.  The conversion is set up once and
                                ///used again for every feature: setting it up is the slow part (see SharedTransform.cs)
                                toHeronSRS.Convert(geomUser);

                                toConvert.Add((featurePath, geomUser));
                                feat.Dispose();
                            } ///End while loop through features

                            info.Count(m, count);
                            ///A file with heights that names no vertical datum: say that they weren't changed
                            if (anyHeights && heights.Source == 0) info.Say($"Layer #{iLayer}: the heights are as in the file, because it doesn't name a vertical datum.");
                            if (noGeometry > 0)
                            {
                                info.SayNoGeometry($"Layer #{iLayer} has ", noGeometry, "Values");
                            }

                        } ///End clipped layer else statement

                        ///Say what the heights are once, after the features, so it can say if some couldn't be converted
                        if (heights.Source != 0)
                        {
                            info.Say($"Layer #{iLayer} " + Lower(heights.Describe(out string heightWarning)));
                            if (heightWarning != null) info.Warn(heightWarning);
                        }
                        heights.Dispose();
                        ogrLayer.Dispose();

                    } ///End loop through layers

                    dataSource.Dispose();

                } ///End loop through datasource

            } ///End loop through boundary tree

            ///Conversion of ogr geometry to gh geometry, on several threads at once
            var shapes = new VectorShapes(outputType, userSRSToHeronSRSTransform, DocumentTolerance());
            shapes.ConvertAll(toConvert, featureGoo);
            VectorShapes.AddWarnings(this, shapes);

            if (notRead >= 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Only the extents and fields are shown, because Clipped is True and there is no boundary.  There " +
                    (notRead == 1 ? "is 1 feature" : "are " + notRead.ToString("N0") + " features") + ".  Add a boundary, or set Clipped to False to import " + (notRead == 1 ? "it." : "them all."));
            }

            DA.SetDataTree(0, info.ToTree(shapes));
            DA.SetDataTree(1, featureExtents);
            DA.SetDataTree(2, fieldNames);
            DA.SetDataTree(3, fieldValues);
            DA.SetDataTree(4, featureGoo);
            Params.Output.OfType<FeatureGeometryParam>().First().RememberFeatures(featureGoo, fieldNames, fieldValues, "name");
        }

        /// <summary>
        /// Sets Rhino's EarthAnchorPoint to the center of the first layer that has shapes, so that the data lands around Rhino's origin.  Import LAZ does the same.
        /// False, with an error, if that isn't possible.
        /// </summary>
        /// <param name="info">What was wrong, for the Info output if this gives false.</param>
        /// <param name="usedFile">The file that decided, and the message about it.</param>
        private bool SetEarthAnchorPoint(GH_Structure<GH_String> files, out VectorInfo info, out string usedFile, out string note)
        {
            usedFile = note = null;
            info = new VectorInfo(this);
            string problem = "there are no shapes in the data";
            foreach (var path in files.Paths)
            {
                var branch = files.get_Branch(path);
                for (int i = 0; i < branch.Count; i++)
                {
                    string file = (branch[i] as GH_String)?.Value;
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    info.StartFile(path.AppendElement(i), file);
                    using var data = CreateDataSourceSRS(file, info);
                    if (data == null) { problem = "no file with shapes could be read"; continue; }
                    for (int iLayer = 0; iLayer < data.GetLayerCount(); iLayer++)
                    {
                        using var layer = data.GetLayerByIndex(iLayer);
                        ///Empty layers and tables have no center
                        if (layer == null || !VectorShapes.HasShapes(layer)) continue;
                        try
                        {
                            using var srs = new SpatialReference(Osr.SRS_WKT_WGS84_LAT_LONG);
                            srs.SetFromUserInput(GetSpatialReferenceSRS(layer, iLayer, data, srs, out _));
                            var extent = new OSGeo.OGR.Envelope();
                            layer.GetExtent(extent, 1);
                            string place = ModelLocation.SetToCenter(srs, (extent.MinX + extent.MaxX) / 2, (extent.MinY + extent.MaxY) / 2);
                            usedFile = file;
                            note = "The earth anchor point was not previously set and has now been set to the center of the data" +
                                (data.GetLayerCount() > 1 ? ", layer #" + iLayer + " " + layer.GetName() : "") + ": " + place + ".";
                            return true;
                        }
                        catch (Exception e)
                        {
                            info.Warn(CannotSet + e.Message + UseSetEap, GH_RuntimeMessageLevel.Error);
                            return false;
                        }
                    }
                    info.Say("There are no shapes in this file to set the earth anchor point from.");
                }
            }
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, CannotSet + problem + UseSetEap);
            return false;
        }

        private const string CannotSet = "Rhino's EarthAnchorPoint is not set, and could not be set from the data: ", UseSetEap = ".  Set it with the Set EarthAnchorPoint component.";

        ///For a sentence that continues after the number of the layer
        private static string Lower(string text) => char.ToLowerInvariant(text[0]) + text.Substring(1);

        ///about says which coordinate system is used, for the Info output
        private string GetSpatialReferenceSRS(OSGeo.OGR.Layer layer, int iLayer, DataSource dataSource, SpatialReference sourceSRS, out string about)
        {
            string spatialReference;
            if (layer.GetSpatialRef() == null)
            {
                OSGeo.OGR.Driver driver = dataSource.GetDriver();
                if (driver.GetName() == "MVT") { sourceSRS.SetFromUserInput("EPSG:3857"); }
                else { sourceSRS.SetFromUserInput("WGS84"); } ///this seems to work where SetWellKnownGeogCS doesn't
                about = "in " + SrsText.Label(sourceSRS) + ", because the file doesn't name a coordinate system";
                return spatialReference = "Spatial Reference System (SRS) is missing.  SRS set automatically set to WGS84.";
            }
            else
            {
                if (layer.GetSpatialRef().Validate() != 0)
                {
                    about = "in WGS84, because the coordinate system of the file is unknown or unsupported";
                    sourceSRS.SetWellKnownGeogCS("WGS84");
                    return spatialReference = "Spatial Reference System (SRS) is unknown or unsupported.  SRS set automatically set to WGS84.";
                }
                else
                {
                    sourceSRS = layer.GetSpatialRef();
                    sourceSRS.ExportToWkt(out spatialReference, null);
                    about = "in " + SrsText.Label(sourceSRS);
                }

            }
            return spatialReference;
        }

        private DataSource CreateDataSourceSRS(string shpFilePath, VectorInfo info)
        {
            //Heron.GdalConfiguration.ConfigureOgr();
            //OSGeo.OGR.Ogr.RegisterAll();
            OSGeo.OGR.DataSource dataSource = null;
            ///GDAL says why it can't read a file.  That goes to Info, and the other files still come in
            string gdalSays = null;
            try { dataSource = OSGeo.OGR.Ogr.Open(shpFilePath, 0); }
            catch (ApplicationException e) { gdalSays = e.Message; }

            if (dataSource == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The vector datasource was unreadable by this component. It may not a valid file type for this component or otherwise null/empty.");
                info.SayUnreadable(shpFilePath, gdalSays);
            }

            return dataSource;
        }


        /// <summary>
        /// Menu Items
        /// </summary>

        protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            ToolStripMenuItem srsItem = Menu_AppendItem(menu, "Set Heron SRS to this data's SRS", (s, e) => SetSRS.SetFromData(this, _dataSrs, 0, false), !string.IsNullOrEmpty(_dataSrs));
            srsItem.ToolTipText = "Sets the Heron SRS, and its vertical datum if the data names one, to those of this component's data, so the other Heron components match it.  " +
                "Any Set SRS component on the canvas is updated too.";
        }

        ///The coordinate system of the first layer last read, as WKT
        private string _dataSrs;

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_import_vector;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{C0A77AF0-0B00-489B-9ED8-8F41DE4C8DC4}"); }
        }
    }
}
