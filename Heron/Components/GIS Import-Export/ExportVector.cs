using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using GH_IO;
using GH_IO.Serialization;

using Rhino;
using Rhino.Geometry;

using OSGeo.OSR;
using OSGeo.OGR;
using OSGeo.GDAL;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Linq;

namespace Heron
{
    public class ExportVector : HeronComponent
    {
        /// <summary>
        /// Initializes a new instance of the ExportVector class.
        /// </summary>
        public ExportVector()
          : base("Export Vector", "ExportVector",
              "Export Grasshopper geometry to Shapefile, GeoJSON, KML and GML file formats in the spatial reference system from Set SRS. KML is always in WGS84 (EPSG:4326), with heights above the ground, or above sea level if you choose that in the right-click menu. " +
                "Inputs should adhere to the Simple Features Data Model where each feature, containing point(s), polyline(s), mesh(es) or a combination of these " +
                "has data values for each field. Note a shapefile can only hold one type of geometry, so a mix of points, polylines and meshes is saved as several shapefiles.",
              "GIS Import | Export")
        {
        }
        public override Grasshopper.Kernel.GH_Exposure Exposure
        {
            get { return GH_Exposure.secondary; }
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Vector Data Filename", "filename", "File name to give the vector data ouput.  Do not include file extension.", GH_ParamAccess.item);
            pManager.AddTextParameter("Vector Data Folder", "folder", "Folder location to save the vector data ouput", GH_ParamAccess.item);
            pManager.AddTextParameter("Fields", "fields", "Fields of data associated with the vector data features.  " +
                "A field type can be appended to each field name by adding a semicolon and field type where: " + Environment.NewLine +
                "0 = String " + Environment.NewLine +
                "1 = Integer " + Environment.NewLine +
                "2 = Double (real double-precision floating point number) " + Environment.NewLine +
                "3 = Date (YYYY-MM-DD hh:mm:ss) " + Environment.NewLine +
                ///Shapfiles are limited to just date fields, see https://desktop.arcgis.com/en/arcmap/latest/map/time/supported-field-formats.htm
                //"4 = Time (hour, minute, second) " + Environment.NewLine +
                //"5 = DateTime (date and time) " + Environment.NewLine +
                "For example 'Street; 0' would be a field named Street whose values are strings. And 'Address Number; 1' would be a field named Address Number whose values are integers.  " +
                "If no type is specified the field type will default to a string.  " + Environment.NewLine + Environment.NewLine +
                "For KML exports, consider adding an 'altitudeMode' field with possible values of 'relativeToGround' or 'absolute' and " +
                "an 'OGR_STYLE' field to control color and transparency via hexidicemal values (see ColorToHex component).", GH_ParamAccess.list);
            pManager.AddTextParameter("Values", "values", "Field values for each feature", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeomery", "Geometry contained in the feature.  Geometry can be point(s), polyline(s), mesh(es) or a combination of these.", GH_ParamAccess.tree);
            pManager.AddBooleanParameter("Export", "export", "Go ahead and export feature geometry with associated fields and values to the specified location.  Existing files will be overwritten.", GH_ParamAccess.item, false);
            pManager[3].Optional = true; ///Feature ID set internally, so no extra values required
        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Vector Data Location", "filePath", "File path location of saved vector data", GH_ParamAccess.list);
        }

        /// <summary>
        /// This is the method that actually does the work.
        /// </summary>
        /// <param name="DA">The DA object is used to retrieve from inputs and store in outputs.</param>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///TODO:    fix mesh/polygon face creation issue on sphere, dropping faces or flipped faces

            ///Gather GHA inputs
            string filename = string.Empty;
            DA.GetData<string>("Vector Data Filename", ref filename);

            string folder = string.Empty;
            DA.GetData<string>("Vector Data Folder", ref folder);
            folder = Path.GetFullPath(folder);
            if (!folder.EndsWith(Path.DirectorySeparatorChar.ToString())) { folder += Path.DirectorySeparatorChar; }
            if (!Directory.Exists(folder))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, folder + " does not exist. Please create this folder location before exporting.");
                return;
            }

            string shpPath = Path.Combine(folder, filename + drvExtension);
            ///for more than one geometry type, a list of files for shapefile output needs to be established
            List<string> shpPathList = new List<string>();
            List<string> shpTypeList = new List<string>();

            List<string> fields = new List<string>();
            DA.GetDataList<string>("Fields", fields);

            GH_Structure<GH_String> values = new GH_Structure<GH_String>();
            DA.GetDataTree<GH_String>("Values", out values);

            GH_Structure<IGH_GeometricGoo> gGoo = new GH_Structure<IGH_GeometricGoo>();
            DA.GetDataTree<IGH_GeometricGoo>("Feature Geometry", out gGoo);

            bool export = false;
            DA.GetData<bool>("Export", ref export);

            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;
            OSGeo.GDAL.Gdal.SetConfigOption("OGR_SKIP", "KML");

            string driverType = drvType;
            //OSGeo.OGR.Driver drv = Ogr.GetDriverByName("LIBKML");// driverType);
            OSGeo.OGR.Driver drv = Ogr.GetDriverByName("GeoJSON");



            if (export == true)
            {
                ///File setup for save
                FileInfo file = new FileInfo(folder);
                file.Directory.Create();

                if (File.Exists(shpPath))
                {
                    drv.DeleteDataSource(shpPath);
                }

                ///Create virtual datasource to be converted later
                ///Look into using geopackage (geojson can't handle wkbMultiSurfaceZ) as a flexiblle base file type which can be converted later with ogr2ogr
                ///An export that failed halfway can leave these behind, and GDAL doesn't overwrite them
                Gdal.Unlink("/vsimem/out.geojson");
                Gdal.Unlink("/vsimem/out_split.geojson");
                DataSource ds = drv.CreateDataSource("/vsimem/out.geojson", null);

                ///Get HeronSRS
                OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
                heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
                Message = SrsText.Label(heronSRS);

                ///Use WGS84 spatial reference
                OSGeo.OSR.SpatialReference dst = new OSGeo.OSR.SpatialReference("");
                dst.SetFromUserInput(HeronSRS.Instance.SRS);
                
                ///Apply EAP to HeronSRS
                Transform heronToUserSRSTransform = new Transform(1);
                Transform userSRSToHeronTransform = new Transform(1);
                Transform transform = new Transform(1);
                ///Allow no transform for a straight export of coordinates if EAP is not set or ModelIsInHeronSRS is selected
                if (!ModelIsInHeronSRS && RhinoDoc.ActiveDoc.EarthAnchorPoint.EarthLocationIsSet())
                {
                    ///Apply EAP to HeronSRS
                    heronToUserSRSTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
                    userSRSToHeronTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);
                    transform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);
                }

                ///Heights are in the units of Set SRS, for example feet.  Files with longitude and latitude need them in meters: KML always, and the
                ///other formats when Set SRS has no number (see extraOptions below)
                bool isKml = drvExtension == ".kml";
                bool toLonLat = isKml || (drvType != "ESRI Shapefile" && string.IsNullOrEmpty(heronSRS.GetAuthorityCode(null)));
                if (toLonLat && heronSRS.IsGeographic() == 0)
                {
                    transform = Transform.Scale(Plane.WorldXY, 1, 1, heronSRS.GetLinearUnits()) * transform;
                }


                ///Use OGR catch-all for geometry types
                var gtype = wkbGeometryType.wkbGeometryCollection;

                ///Create layer
                //string[] layerOptions = new string[] { "LIBKML_USE_SCHEMADATA=NO", "LIBKML_USE_SIMPLEFIELD=NO", "LIBKML_ALTITUDEMODE_FIELD=relativeToGround" };
                //string[] layerOptions = new string[] { "LIBKML_STRICT_COMPLIANCE=FALSE" };
                OSGeo.OGR.Layer layer = ds.CreateLayer(filename, dst, gtype, null);
                FeatureDefn def = layer.GetLayerDefn();

                ///A shapefile can only hold one kind of geometry.  Branches that mix points, curves and meshes are taken apart
                ///into this second file in memory, so that each kind can go to its own shapefile
                bool isShapefile = drvType == "ESRI Shapefile";
                DataSource splitDs = isShapefile ? drv.CreateDataSource("/vsimem/out_split.geojson", null) : null;
                OSGeo.OGR.Layer splitLayer = isShapefile ? splitDs.CreateLayer(filename, dst, gtype, null) : null;
                var splitKinds = new HashSet<string>(); ///the kinds of geometry in the second file
                List<string> missingValues = new List<string>();
                List<string> notNumbers = new List<string>();
                var blankFields = new Dictionary<string, string>(); ///number fields without a single number so far, with their type
                var splitBlankFields = new Dictionary<string, string>(); ///the same for the second file

                ///Add fields to layer
                for (int f = 0; f < fields.Count; f++)
                {
                    var fType = OSGeo.OGR.FieldType.OFTString;
                    string fieldName = String.Empty;
                    string fieldAndType = fields[f];
                    int lastCommaIndex = fieldAndType.LastIndexOf(';');
                    if (lastCommaIndex != -1)
                    {
                        string fieldTypeNum = fieldAndType.Substring(lastCommaIndex + 1);
                        fieldTypeNum = fieldTypeNum.Trim();
                        switch (fieldTypeNum)
                        {
                            case "0":
                                fType = FieldType.OFTString;
                                break;
                            case "1":
                                ///Has room for numbers above 2,147,483,647.  Smaller numbers still end up in an ordinary integer field
                                fType = FieldType.OFTInteger64;
                                break;
                            case "2":
                                fType = FieldType.OFTReal; 
                                break;
                            case "3":
                                fType = FieldType.OFTDateTime;
                                break;
                            ///Shapefile can only use date 
                            //case "4":
                            //    fType = FieldType.OFTTime;
                            //    break;
                            //case "5":
                            //    fType = FieldType.OFTDateTime;
                            //    break;
                            default:
                                fType = FieldType.OFTString;
                                break;
                        }

                        fieldName = fieldAndType.Substring(0, lastCommaIndex);
                        fields[f] = fieldName;
                    }
                    else
                    {
                        fieldName = fieldAndType;
                    }
                    OSGeo.OGR.FieldDefn fname = new OSGeo.OGR.FieldDefn(fieldName, fType);
                    layer.CreateField(fname, f);
                    if (isShapefile) splitLayer.CreateField(fname, f);
                    if (fType == FieldType.OFTInteger64 || fType == FieldType.OFTReal)
                    {
                        blankFields[fieldName] = splitBlankFields[fieldName] = fType == FieldType.OFTReal ? "Real" : "Integer";
                    }
                }

                ///Specific fields for LIBKML for use in Google Earth
                ///See LIBMKL driver for more info https://gdal.org/drivers/vector/libkml.html
                bool HasField(string wanted) => fields.Any(name => name.Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase));
                bool addAltitudeMode = isKml && !HasField("altitudeMode");
                if (addAltitudeMode)
                {
                    OSGeo.OGR.FieldDefn kmlFieldAltitudeMode = new OSGeo.OGR.FieldDefn("altitudeMode", OSGeo.OGR.FieldType.OFTString);
                    layer.CreateField(kmlFieldAltitudeMode, fields.Count());
                    if (KmlAboveSeaLevel) transform = SeaLevelShift() * transform;
                    //OSGeo.OGR.FieldDefn kmlFieldExtrude = new OSGeo.OGR.FieldDefn("tessellate", OSGeo.OGR.FieldType.OFTInteger);
                    //layer.CreateField(kmlFieldExtrude, fields.Count()+1);
                }


                ///Without a color in the file, Google Earth picks its own, which can be see-through.  An OGR_STYLE field from the user is left as it is
                bool addStyle = isKml && !HasField("OGR_STYLE");
                if (addStyle) layer.CreateField(new OSGeo.OGR.FieldDefn("OGR_STYLE", OSGeo.OGR.FieldType.OFTString), 1);

                for (int a = 0; a < gGoo.Branches.Count; a++)
                {
                    ///create feature
                    OSGeo.OGR.Feature feature = new OSGeo.OGR.Feature(def);

                    ///Set LIBKML specific fields for use in Google Earth, defaulting to 'relativeToGround'.  Consider setting to 'absolute'.
                    ///Without it, Google Earth ignores the heights and puts everything on the ground
                    if (addAltitudeMode)
                    {
                        ///Google Earth measures "relativeToGround" from the ground under each point, so a flat roof follows a slope.
                        ///"absolute" is above sea level, which keeps a roof flat but needs a model at its real elevation
                        feature.SetField("altitudeMode", KmlAboveSeaLevel ? "absolute" : "relativeToGround");
                        //feature.SetField("tessellate", 0);
                    }

                    ///TODO: Build style table
                    OSGeo.OGR.StyleTable styleTable = new StyleTable();
                    //feature.SetStyleString("BRUSH(fc:#0000FF);PEN(c:#000000)");

                    ///Get geometry type(s) in branch
                    ///Lines and rectangles become curves, and anything that can't be exported is left out with a warning
                    var geomList = UsableGeometry(gGoo.Branches[a], gGoo.get_Path(a));
                    string geomType = string.Empty;
                    List<string> geomTypeList = geomList.Select(o => o.TypeName).ToList();
                    ///Test if geometry in the branch is of the same type.  
                    ///If there is more than one element of a type, tag as multi, if there is more than one type, tag as mixed
                    if (geomTypeList.Count == 1)
                    {
                        geomType = geomTypeList.First();
                    }
                    else if (geomTypeList.Count > 1 && geomTypeList.All(gt => gt == geomTypeList.First()))
                    {
                        geomType = "Multi" + geomTypeList.First();
                    }

                    else if (geomTypeList.Count > 1) { geomType = "Mixed"; }

                    ///For testing
                    //AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, geomType);

                    ///Add geomtery to feature
                    ///Create containers for translating from GH Goo
                    Point3d pt = new Point3d();
                    List<Point3d> pts = new List<Point3d>();

                    Curve crv = null;
                    List<Curve> crvs = new List<Curve>();

                    Mesh mesh = new Mesh();
                    Mesh multiMesh = new Mesh();

                    switch (geomType)
                    {
                        case "Point":
                            geomList.First().CastTo<Point3d>(out pt);
                            feature.SetGeometry(Heron.Convert.Point3dToOgrPoint(pt, transform));
                            if (!shpTypeList.Contains("POINT")) { shpTypeList.Add("POINT"); }
                            break;

                        case "MultiPoint":
                            foreach (var point in geomList)
                            {
                                point.CastTo<Point3d>(out pt);
                                pts.Add(pt);
                            }
                            feature.SetGeometry(Heron.Convert.Point3dsToOgrMultiPoint(pts, transform));
                            if (!shpTypeList.Contains("MULTIPOINT")) { shpTypeList.Add("MULTIPOINT"); }
                            break;

                        case "Curve":
                            geomList.First().CastTo<Curve>(out crv);
                            if (exportCurvesAsPolygon && crv.IsClosed)
                            {
                                feature.SetGeometry(Heron.Convert.CurveToOgrPolygon(crv, transform));
                                if (!shpTypeList.Contains("POLYGON")) { shpTypeList.Add("POLYGON"); }
                            }
                            else
                            {
                                feature.SetGeometry(Heron.Convert.CurveToOgrLinestring(crv, transform));
                                if (!shpTypeList.Contains("LINESTRING")) { shpTypeList.Add("LINESTRING"); }
                            }

                            break;

                        case "MultiCurve":
                            bool allClosed = true;
                            foreach (var curve in geomList)
                            {
                                curve.CastTo<Curve>(out crv);
                                if (crv.IsClosed == false) allClosed = false;
                                crvs.Add(crv);
                            }
                            if (exportCurvesAsPolygon && allClosed)
                            {
                                feature.SetGeometry(Heron.Convert.CurvesToOgrPolygon(crvs, transform));
                                if (!shpTypeList.Contains("MULTIPOLYGON")) { shpTypeList.Add("MULTIPOLYGON"); }
                            }
                            else
                            {
                                feature.SetGeometry(Heron.Convert.CurvesToOgrMultiLinestring(crvs, transform));
                                if (!shpTypeList.Contains("MULTILINESTRING")) { shpTypeList.Add("MULTILINESTRING"); }
                            }

                            break;

                        case "Mesh":
                            geomList.First().CastTo<Mesh>(out mesh);
                            var meshPolygons = Heron.Convert.MeshToMultiPolygon(mesh, transform);
                            ///In KML, a mesh with one face is a plain polygon
                            bool oneFace = isKml && meshPolygons.GetGeometryCount() == 1;
                            feature.SetGeometry(oneFace ? meshPolygons.GetGeometryRef(0) : meshPolygons);
                            if (!shpTypeList.Contains("MULTIPOLYGON")) { shpTypeList.Add("MULTIPOLYGON"); }
                            break;

                        case "MultiMesh":
                            foreach (var m in geomList)
                            {
                                Mesh meshPart = new Mesh();
                                m.CastTo<Mesh>(out meshPart);
                                multiMesh.Append(meshPart);
                            }
                            feature.SetGeometry(Heron.Convert.MeshToMultiPolygon(multiMesh, transform));
                            if (!shpTypeList.Contains("MULTIPOLYGON")) { shpTypeList.Add("MULTIPOLYGON"); }
                            break;

                        case "Mixed":
                            OSGeo.OGR.Geometry geoCollection = new OSGeo.OGR.Geometry(wkbGeometryType.wkbGeometryCollection);
                            for (int gInt = 0; gInt < geomList.Count; gInt++)
                            {
                                string geomTypeMixed = geomTypeList[gInt];
                                switch (geomTypeMixed)
                                {
                                    case "Point":
                                        geomList[gInt].CastTo<Point3d>(out pt);
                                        geoCollection.AddGeometry(Heron.Convert.Point3dToOgrPoint(pt, transform));
                                        break;

                                    case "Curve":
                                        geomList[gInt].CastTo<Curve>(out crv);
                                        geoCollection.AddGeometry(Heron.Convert.CurveToOgrLinestring(crv, transform));
                                        break;

                                    case "Mesh":
                                        geomList[gInt].CastTo<Mesh>(out mesh);
                                        geoCollection.AddGeometry(Ogr.ForceToMultiPolygon(Heron.Convert.MeshToMultiPolygon(mesh, transform)));
                                        break;
                                }

                            }
                            feature.SetGeometry(geoCollection);
                            if (!shpTypeList.Contains("GEOMETRYCOLLECTION")) { shpTypeList.Add("GEOMETRYCOLLECTION"); }
                            break;

                        default:
                            ///Nothing usable in this branch.  Its values are still exported, without geometry
                            if (gGoo.Branches[a].Count == 0) feature.SetGeometry(new OSGeo.OGR.Geometry(wkbGeometryType.wkbGeometryCollection));
                            break;
                    }



                    ///Solid white faces with gray edges.  Colors are red, green, blue and opacity
                    if (addStyle && (geomType == "Mesh" || geomType == "MultiMesh" || Ogr.GT_Flatten(feature.GetGeometryRef()?.GetGeometryType() ?? wkbGeometryType.wkbNone) == wkbGeometryType.wkbPolygon))
                    {
                        feature.SetField("OGR_STYLE", "BRUSH(fc:#FFFFFFFF);PEN(c:#808080FF,w:1px)");
                    }
                    else if (addStyle && geomType == "Mixed") feature.SetField("OGR_STYLE", "BRUSH(fc:#FFFFFFFF)");

                    ///Give the feature a unique ID
                    feature.SetFID(a);


                    ///Add values to fields
                    GH_Path path = gGoo.get_Path(a);

                    var branchValues = values.get_Branch(path);
                    for (int vInt = 0; vInt < fields.Count; vInt++)
                    {
                        string val = string.Empty;
                        if (branchValues != null)
                        {
                            ///Leave the field empty if the branch has fewer values than there are fields, or if the value is null
                            var item = vInt < branchValues.Count ? branchValues[vInt] as GH_String : null;
                            if (item == null || item.Value == null)
                            {
                                feature.SetFieldNull(feature.GetFieldIndex(fields[vInt]));
                                if (!missingValues.Contains(path.ToString())) missingValues.Add(path.ToString());
                                continue;
                            }
                            val = item.Value;
                        }
                        
                        SetFieldValue(feature, fields[vInt], val, notNumbers);
                        if (feature.IsFieldSetAndNotNull(feature.GetFieldIndex(fields[vInt])))
                        {
                            blankFields.Remove(fields[vInt]);
                            if (geomType == "Mixed") splitBlankFields.Remove(fields[vInt]);
                        }
                    }

                    ///Save feature to layer
                    layer.CreateFeature(feature);
                    if (isShapefile && geomType == "Mixed") AddSplitFeatures(splitLayer, feature, splitKinds);

                    ///Cleanup
                    feature.Dispose();
                }

                layer.Dispose();
                ds.Dispose();
                splitLayer?.Dispose();
                splitDs?.Dispose();
                drv.Dispose();

                if (missingValues.Count > 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Some fields were left empty, because these branches have fewer values than there are fields, or null values: " +
                        ShortList(missingValues));
                }
                if (notNumbers.Count > 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Some values in number fields aren't plain numbers. The field is left empty, or only has the number at the start: " +
                        ShortList(notNumbers));
                }
                if (isShapefile && shpTypeList.Count == 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "There is no geometry to export. Geometry must be points, polylines or meshes.");
                    Gdal.Unlink("/vsimem/out.geojson");
                    Gdal.Unlink("/vsimem/out_split.geojson");
                    return;
                }

                ///Convert in memory dataset to file using ogr2ogr
                ///For KML set 'altitudeMode' to 'relativeToGround' or 'absolute'

                ///Set base options for all export types
                ///GDAL's better KML writer is called LIBKML
                string gdalDriver = isKml ? "LIBKML" : drvType;
                List<string> ogr2ogrOptions = new List<string> {
                    "-overwrite",
                    "-f", gdalDriver,
                    "-dim", "XYZ",
                    "-skipfailures",

                    //"-lco", "LIBKML_STRICT_COMPLIANCE=FALSE",
                    //"-lco", "AltitudeMode=absolute",

                    //"-dsco", "SHAPE_REWIND_ON_WRITE=YES"
                    };

                ///The GeoJSON in memory can only name a system by its number.  Without one GDAL would take the coordinates for longitude and
                ///latitude, so say what they are.  A shapefile can describe any system.  The other formats get longitude and latitude
                var extraOptions = new List<string>();
                if (string.IsNullOrEmpty(heronSRS.GetAuthorityCode(null)))
                {
                    heronSRS.ExportToWkt(out string heronWkt, null);
                    if (drvType == "ESRI Shapefile") extraOptions.AddRange(new[] { "-a_srs", heronWkt });
                    else extraOptions.AddRange(new[] { "-s_srs", heronWkt, "-t_srs", "EPSG:4326" });
                }

                Dataset src = OpenInMemory("/vsimem/out.geojson", blankFields);

                if (drvType != "ESRI Shapefile")
                {
                    ///Seen from above, an upright wall is only a line.  By default GDAL calls that an invalid polygon and leaves the whole mesh
                    ///out of the KML file.  Google Earth shows walls fine, so ask GDAL to write them, just for this export
                    ///The color Heron adds is only for drawing, so keep it out of the data Google Earth lists for each feature
                    if (addStyle)
                    {
                        var layerDefn = src.GetLayer(0).GetLayerDefn();
                        var shown = Enumerable.Range(0, layerDefn.GetFieldCount()).Select(n => layerDefn.GetFieldDefn(n).GetName()).Where(name => name != "OGR_STYLE");
                        extraOptions.AddRange(new[] { "-select", string.Join(",", shown.Select(name => "\"" + name.Replace("\"", "\"\"") + "\"")) });
                    }

                    Gdal.SetConfigOption("LIBKML_STRICT_COMPLIANCE", "FALSE");
                    try
                    {
                        Dataset destDataset = Gdal.wrapper_GDALVectorTranslateDestName(shpPath, src, new GDALVectorTranslateOptions(ogr2ogrOptions.Concat(extraOptions).ToArray()), null, null);
                        destDataset.Dispose();
                    }
                    finally { Gdal.SetConfigOption("LIBKML_STRICT_COMPLIANCE", null); }
                    shpPathList.Add(shpPath);
                }

                ///Export multiple layers for shapefile
                ///https://trac.osgeo.org/gdal/wiki/FAQVector#HowdoItranslateamixedgeometryfiletoshapefileformat
                else
                {

                    ///UTF-8 can hold the letters of any language.  The .cpg file next to the shapefile tells other programs about it
                    extraOptions.AddRange(new[] { "-lco", "ENCODING=UTF-8" });

                    if (shpTypeList.Count <= 1 && shpTypeList.First() != "GEOMETRYCOLLECTION")
                    {
                        if (shpTypeList.First() == "POLYGON" || shpTypeList.First() == "MULTIPOLYGON")
                        {
                            ogr2ogrOptions.AddRange(new List<string> { "-lco", "SHPT=MULTIPATCH" });
                        }
                        if (shpTypeList.First() == "MULTILINESTRING")
                        {
                            ogr2ogrOptions.AddRange(new List<string> { "-lco", "SHPT=ARCZ" });
                        }
                        Dataset destDataset = Gdal.wrapper_GDALVectorTranslateDestName(shpPath, src, new GDALVectorTranslateOptions(ogr2ogrOptions.Concat(extraOptions).ToArray()), null, null);
                        destDataset.Dispose();
                        shpPathList.Add(shpPath);
                    }

                    else
                    {
                        ///One shapefile for each kind of geometry.  "-where" picks the features of that kind.  It doesn't need the name of the
                        ///layer, so file names with dashes, spaces or a number in front work too
                        void WriteShapefile(Dataset from, string ending, string kind, string shapeType)
                        {
                            string shpFileName = folder + filename + ending;
                            var options = new List<string> {
                                "-overwrite",
                                "-f", drvType,
                                "-dim", "XYZ",
                                "-skipfailures",
                                "-where", "OGR_GEOMETRY='" + kind + "' OR OGR_GEOMETRY='MULTI" + kind + "'",
                                "-lco", "SHPT=" + shapeType,
                                "-nlt", "PROMOTE_TO_MULTI"
                                };
                            Dataset destDataset = Gdal.wrapper_GDALVectorTranslateDestName(shpFileName, from, new GDALVectorTranslateOptions(options.Concat(extraOptions).ToArray()), null, null);
                            destDataset.Dispose();
                            shpPathList.Add(shpFileName);
                        }

                        ///Polygons are written as multipatch, like when there are only polygons, because it can hold the upright walls of a mesh
                        if (shpTypeList.Contains("POINT") || shpTypeList.Contains("MULTIPOINT")) WriteShapefile(src, "_points.shp", "POINT", "MULTIPOINTZ");
                        if (shpTypeList.Contains("LINESTRING") || shpTypeList.Contains("MULTILINESTRING")) WriteShapefile(src, "_lines.shp", "LINESTRING", "ARCZ");
                        if (shpTypeList.Contains("POLYGON") || shpTypeList.Contains("MULTIPOLYGON")) WriteShapefile(src, "_polygons.shp", "POLYGON", "MULTIPATCH");

                        ///Branches with a mix of points, curves and meshes, already taken apart by kind
                        if (shpTypeList.Contains("GEOMETRYCOLLECTION"))
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "One or more branches contain a mix of geometry types.");
                            using Dataset split = OpenInMemory("/vsimem/out_split.geojson", splitBlankFields);
                            if (splitKinds.Contains("POINT")) WriteShapefile(split, "_gc-points.shp", "POINT", "MULTIPOINTZ");
                            if (splitKinds.Contains("LINESTRING")) WriteShapefile(split, "_gc-lines.shp", "LINESTRING", "ARCZ");
                            if (splitKinds.Contains("POLYGON")) WriteShapefile(split, "_gc-polygons.shp", "POLYGON", "MULTIPATCH");
                        }

                    }

                }

                ///Clean up
                Gdal.Unlink("/vsimem/out.geojson");
                Gdal.Unlink("/vsimem/out_split.geojson");

            }

            DA.SetDataList(0, shpPathList);
        }

        /// <summary>
        /// Picks out the geometry of a branch that can be exported.  Lines and rectangles become curves.  Everything else gets a warning.
        /// </summary>
        private List<IGH_GeometricGoo> UsableGeometry(List<IGH_GeometricGoo> branch, GH_Path path)
        {
            var usable = new List<IGH_GeometricGoo>();
            var leftOut = new List<string>();
            bool smoothCurve = false;
            foreach (var goo in branch)
            {
                IGH_GeometricGoo item = goo;
                if (goo is GH_Line line) item = new GH_Curve(new Polyline { line.Value.From, line.Value.To }.ToNurbsCurve());
                else if (goo is GH_Rectangle rectangle) item = new GH_Curve(rectangle.Value.ToPolyline().ToNurbsCurve());

                if (item is GH_Point || (item is GH_Mesh mesh && mesh.Value != null)) usable.Add(item);
                ///These file formats only know straight segments, so a curve has to be a polyline
                else if (item is GH_Curve curve && curve.Value != null && curve.Value.TryGetPolyline(out Polyline pL) && pL.Count > 1) usable.Add(item);
                else
                {
                    string name = goo == null ? "null" : goo.TypeName;
                    if (!leftOut.Contains(name)) leftOut.Add(name);
                    if (goo is GH_Curve || goo is GH_Circle || goo is GH_Arc) smoothCurve = true;
                }
            }

            if (leftOut.Count > 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Left out at branch " + path.ToString() + ": " + string.Join(", ", leftOut) +
                    ". Geometry must be points, polylines or meshes." + (smoothCurve ? " Use Curve To Polyline for curves that aren't made of straight segments." : ""));
            }
            return usable;
        }

        /// <summary>
        /// Takes a feature with a mix of geometry apart into at most three features with the same values: its points, its lines and its polygons.
        /// </summary>
        private static void AddSplitFeatures(OSGeo.OGR.Layer splitLayer, OSGeo.OGR.Feature mixed, HashSet<string> kinds)
        {
            var points = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPoint25D);
            var lines = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiLineString25D);
            var polygons = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPolygon25D);
            var collection = mixed.GetGeometryRef();
            for (int i = 0; i < collection.GetGeometryCount(); i++)
            {
                var part = collection.GetGeometryRef(i);
                switch (Ogr.GT_Flatten(part.GetGeometryType()))
                {
                    case wkbGeometryType.wkbPoint: points.AddGeometry(part); break;
                    case wkbGeometryType.wkbLineString: lines.AddGeometry(part); break;
                    case wkbGeometryType.wkbMultiPolygon: ///a mesh, with one polygon for each face
                        for (int j = 0; j < part.GetGeometryCount(); j++) polygons.AddGeometry(part.GetGeometryRef(j));
                        break;
                }
            }

            foreach (var (kind, geometry) in new[] { ("POINT", points), ("LINESTRING", lines), ("POLYGON", polygons) })
            {
                if (geometry.GetGeometryCount() > 0)
                {
                    using var feature = new OSGeo.OGR.Feature(splitLayer.GetLayerDefn());
                    feature.SetFrom(mixed, 1); ///copies the values
                    feature.SetGeometry(geometry);
                    splitLayer.CreateFeature(feature);
                    kinds.Add(kind);
                }
                geometry.Dispose();
            }
        }

        /// <summary>
        /// Google Earth's sea level is the EGM96 model.  This moves heights, in meters, from the vertical datum in Set SRS to that one.
        /// The difference changes so slowly that the one at the EarthAnchorPoint is good for the whole model.
        /// </summary>
        private Transform SeaLevelShift()
        {
            var eap = RhinoDoc.ActiveDoc.EarthAnchorPoint;
            int datum = HeronSRS.Instance.VerticalDatum;
            double shift = 0;
            using (var egm96 = new HeightOffset(VerticalDatums.Egm96))
            using (var heron = new HeightOffset(datum))
            {
                double fromDatum = 0;
                bool found = egm96.TryAt(eap.EarthBasepointLongitude, eap.EarthBasepointLatitude, out double toEgm96) &&
                    (datum == VerticalDatums.Egm2008 || heron.TryAt(eap.EarthBasepointLongitude, eap.EarthBasepointLatitude, out fromDatum));
                if (found) shift = toEgm96 - fromDatum;
                else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Heights are exported as " + VerticalDatums.Name(datum) +
                    ", because the difference with Google Earth's sea level (EGM96) isn't available here." + VerticalDatums.ProjSaid);
            }
            return Transform.Translation(0, 0, shift);
        }

        /// <summary>
        /// Opens one of the GeoJSON files in memory.  GeoJSON doesn't list the types of its fields, so GDAL works them out from the values.
        /// A number field with only blanks would become text, so GDAL gets the types of those fields in a small extra file.
        /// </summary>
        private static Dataset OpenInMemory(string path, Dictionary<string, string> blankFields)
        {
            if (blankFields.Count == 0) return Gdal.OpenEx(path, 0, null, null, null);

            const string schemaPath = "/vsimem/out_schema.json";
            var schemaFields = blankFields.Select(f => new { name = f.Key, type = f.Value });
            string schema = System.Text.Json.JsonSerializer.Serialize(new { layers = new[] { new { name = "*", fields = schemaFields } } });
            Gdal.FileFromMemBuffer(schemaPath, System.Text.Encoding.UTF8.GetBytes(schema));
            try { return Gdal.OpenEx(path, 0, null, new[] { "OGR_SCHEMA=" + schemaPath }, null); }
            finally { Gdal.Unlink(schemaPath); }
        }

        /// <summary>
        /// Puts one value in a field.  In a number field, a blank value leaves the field empty instead of making it 0.
        /// </summary>
        private static void SetFieldValue(OSGeo.OGR.Feature feature, string field, string val, List<string> notNumbers)
        {
            int index = feature.GetFieldIndex(field);
            FieldType type = feature.GetFieldType(index);
            if (type != FieldType.OFTInteger64 && type != FieldType.OFTReal)
            {
                feature.SetField(index, val);
                return;
            }

            string text = val.Trim();
            bool plain = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number);
            if (!plain)
            {
                ///"5 m" still gives 5
                Match start = Regex.Match(text, @"^[+-]?(\d+\.?\d*|\.\d+)");
                number = start.Success ? double.Parse(start.Value, CultureInfo.InvariantCulture) : double.NaN;
            }
            ///Whole numbers are read a second time as whole numbers, because a double rounds the very large ones
            bool whole = long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long wholeNumber);
            bool usable = double.IsFinite(number) && (type == FieldType.OFTReal || whole || Math.Abs(number) < long.MaxValue);

            if (!usable) feature.SetFieldNull(index);
            else if (type == FieldType.OFTReal) feature.SetField(index, number);
            else feature.SetFieldInteger64(index, whole ? wholeNumber : (long)number);

            if (text.Length > 0 && (!plain || !usable) && !notNumbers.Contains("\"" + text + "\"")) notNumbers.Add("\"" + text + "\"");
        }

        /// <summary>
        /// Puts the first few names in one line, so that a message about many branches stays readable.
        /// </summary>
        private static string ShortList(List<string> names)
        {
            return string.Join(", ", names.Take(5)) + (names.Count > 5 ? " and " + (names.Count - 5) + " more" : "") + ".";
        }




        ////////////////////////////
        //Menu Items

        private bool IsServiceSelected(string serviceString)
        {
            return serviceString.Equals(drvType);
        }

        private bool exportCurvesAsPolygon = true;

        public bool ExportCurveAsPolygon
        {
            get { return exportCurvesAsPolygon; }
            set
            {
                exportCurvesAsPolygon = value;
            }
        }

        public bool ModelIsInHeronSRS { get; set; } = false;

        ///Whether KML heights are above sea level ("absolute") instead of above the ground
        public bool KmlAboveSeaLevel { get; set; } = false;

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            if (drvDict.Count == 0)
            {
                drvDict = new Dictionary<string, string>()
                {
                    {"ESRI Shapefile", ".shp"},
                    {"GeoJSON", ".geojson" },
                    {"KML", ".kml" },
                    {"GML", ".gml" }
                };

            }

            ToolStripMenuItem root = new ToolStripMenuItem("Pick file type for export");

            foreach (var fileType in drvDict.Keys)
            {
                ToolStripMenuItem serviceName = new ToolStripMenuItem(fileType);
                serviceName.Tag = fileType;
                serviceName.Checked = IsServiceSelected(fileType);
                //serviceName.ToolTipText = service["description"].ToString();
                serviceName.Click += ServiceItemOnClick;

                root.DropDownItems.Add(serviceName);
            }

            menu.Items.Add(root);

            base.AppendAdditionalComponentMenuItems(menu);

            ToolStripMenuItem item = Menu_AppendItem(menu, "Export closed polylines as polygons", Menu_ExportCurveAsPolygonClicked, true, ExportCurveAsPolygon);
            item.ToolTipText = "Select this option to export closed polylines as polygons.  If more than one polyline exists in the branch, " +
                "the first one is considered the outer linestring of the polygon and the rest are considered holes." +
                "If unchecked, closed polyline(s) will be exported as (MULTI)LINESTRING.";

            ToolStripMenuItem srsItem = Menu_AppendItem(menu, "Model is drawn in Heron SRS (no EAP transform)", 
                Menu_ModelIsInHeronSRSClicked, true, ModelIsInHeronSRS);

            ToolStripMenuItem kmlItem = Menu_AppendItem(menu, "KML heights are above sea level (absolute)",
                Menu_KmlAboveSeaLevelClicked, true, KmlAboveSeaLevel);
            kmlItem.ToolTipText = "Select this option if your model is at its real elevation.  Flat roofs then stay flat on sloping ground.  " +
                "If unchecked, Google Earth measures every point from the ground below it, which suits a model drawn at 0.  " +
                "An 'altitudeMode' field in your data is used instead of this option.";

        }

        private void Menu_KmlAboveSeaLevelClicked(object sender, EventArgs e)
        {
            RecordUndoEvent("KmlAboveSeaLevel");
            KmlAboveSeaLevel = !KmlAboveSeaLevel;
            ExpireSolution(true);
        }

        private void Menu_ModelIsInHeronSRSClicked(object sender, EventArgs e)
        {
            RecordUndoEvent("ModelIsInHeronSRS");
            ModelIsInHeronSRS = !ModelIsInHeronSRS;
            ExpireSolution(true);
        }

        private void ServiceItemOnClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null)
                return;

            string code = (string)item.Tag;
            if (IsServiceSelected(code))
                return;

            RecordUndoEvent("DriverType");
            RecordUndoEvent("DriverExtension");

            drvType = code;
            drvExtension = drvDict[drvType];
            Message = drvType;

            ExpireSolution(true);
        }

        private void Menu_ExportCurveAsPolygonClicked(object sender, EventArgs e)
        {
            RecordUndoEvent("ExportCurveAsPolygon");
            ExportCurveAsPolygon = !ExportCurveAsPolygon;
            ExpireSolution(true);
        }


        ///////////////////////////

        ///////////////////////////
        //Sticky Parameters

        private Dictionary<string, string> drvDict = new Dictionary<string, string>()
            {
                {"ESRI Shapefile", ".shp"},
                {"GeoJSON", ".geojson" },
                {"KML", ".kml" },
                {"GML", ".gml" }
            };

        private string drvType = "ESRI Shapefile";
        private string drvExtension = ".shp";
        private bool modelInSrs = false;


        public Dictionary<string, string> DriverDictionary
        {
            get { return drvDict; }
            set
            {
                drvDict = value;
            }
        }

        public string DriverType
        {
            get { return drvType; }
            set
            {
                drvType = value;
                Message = drvType;
            }
        }

        public string DriverExtension
        {
            get { return drvExtension; }
            set { drvExtension = value; }
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetString("DriverType", DriverType);
            writer.SetString("DriverExtension", DriverExtension);
            writer.SetBoolean("ExportCurveAsPolygon", ExportCurveAsPolygon);
            writer.SetBoolean("ModelIsInHeronSRS", ModelIsInHeronSRS);
            writer.SetBoolean("KmlAboveSeaLevel", KmlAboveSeaLevel);
            return base.Write(writer);
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            DriverType = reader.GetString("DriverType");
            if (DriverType == "LIBKML") DriverType = "KML"; ///saved this way before v0.6.1, once a KML had been exported
            DriverExtension = reader.GetString("DriverExtension");
            ExportCurveAsPolygon = reader.GetBoolean("ExportCurveAsPolygon");
            //ModelIsInHeronSRS = reader.GetBoolean("ModelIsInHeronSRS");
            if (reader.TryGetBoolean("ModelIsInHeronSRS", ref modelInSrs)) ModelIsInHeronSRS = modelInSrs;
            bool aboveSeaLevel = false; ///files saved before v0.6.1 don't have this
            KmlAboveSeaLevel = reader.TryGetBoolean("KmlAboveSeaLevel", ref aboveSeaLevel) && aboveSeaLevel;
            return base.Read(reader);
        }


        /// <summary>
        /// Provides an Icon for the component.
        /// </summary>
        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_export_vector;
            }
        }

        /// <summary>
        /// Gets the unique ID for this component. Do not change this ID after release.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("{2A19F1F7-7630-4DD8-A58C-A45C8F22377C}"); }
        }
    }
}