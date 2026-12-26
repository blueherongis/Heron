// Google 3D Tiles, step 5 (continued): two helpers used while importing tiles.
// (See TilesetModels.cs for how the files fit together.)
//   - TileImportSession  reads a tile with Rhino's importer when GlbReader can't, and creates the materials.
//   - TileOrienter       moves meshes from Google's Earth coordinates to their place in the Rhino model.
//
// Two rules explain most of the structure here:
//   - Rhino documents and materials must be used on the UI thread (the one that runs Rhino's interface).
//   - GDAL objects (the library that converts coordinates) must not be shared between threads.

using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Rhino.Render.ChildSlotNames;
using System;
using System.Collections.Generic;
using System.IO;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>
    /// Imports tiles one at a time, so loading can be spread out. Used by all the Google 3D Tiles components
    /// (the regular ones through TileImporter.ImportMeshesFast). Most tiles are read by GlbReader and only need
    /// MaterialsFor from this class; ImportRaw is for the ones GlbReader cannot read.
    ///
    /// - ImportRaw (UI thread): imports ONE GLB into a headless (invisible) doc that lives for the whole session,
    ///   bakes texture coordinates and extracts materials. Meshes stay in ECEF. Cheap per call: no new
    ///   headless doc per tile and no forced garbage collection.
    /// - TileOrienter.Orient (background thread): ECEF -> model conversion of all vertices in one batched
    ///   GDAL call per mesh, then unweld / normals / compact. Uses its own GDAL transform objects so it does
    ///   not share state with components running on the UI thread.
    /// </summary>
    public sealed class TileImportSession : IDisposable
    {
        private RhinoDoc _temp;
        private readonly FileReadOptions _readOpts = new FileReadOptions { BatchMode = true, ImportMode = true, UseScaleGeometry = false };

        /// <summary>A tile that has been read but not yet moved into the model: its meshes are still in ECEF.</summary>
        public sealed class RawTile
        {
            public string File;
            public List<Mesh> EcefMeshes = new List<Mesh>();
            public List<GH_Material> Materials = new List<GH_Material>();
            public string Copyright;
            public List<string> Notes = new List<string>();
            public List<string> TexturePaths; // GlbReader: base colour texture per mesh (materials made on the UI thread)
            public bool Managed;               // read by GlbReader (not Rhino's importer)
            public string Group;     // caller's tag (coarse group)
            public bool IsCoarse;    // caller's tag
        }

        /// <summary>Reads one tile with Rhino's importer. UI thread only. Problems are listed in Notes instead of thrown.</summary>
        public RawTile ImportRaw(string fp)
        {
            var raw = new RawTile { File = fp };
            if (string.IsNullOrWhiteSpace(fp) || !File.Exists(fp))
            {
                raw.Notes.Add($"Invalid path or file not found: {fp}");
                return raw;
            }

            try { raw.Copyright = TileImporter.ExtractCopyrightFromGlb(fp); }
            catch (Exception ex) { raw.Notes.Add($"Failed to extract copyright from {Path.GetFileName(fp)}: {ex.Message}"); }

            if (_temp == null)
            {
                // Created on first use: often every tile is read by GlbReader and this is never needed.
                _temp = RhinoDoc.CreateHeadless(null);
                _temp.ModelUnitSystem = UnitSystem.Meters;
            }

            bool imported;
            string err = null;
            try { imported = _temp.Import(fp, _readOpts.OptionsDictionary); }
            catch (Exception ex) { imported = false; err = ex.Message; }
            if (!imported)
            {
                raw.Notes.Add($"Import failed: {Path.GetFileName(fp)}" + (err != null ? " (" + err + ")" : ""));
                _temp.Objects.Clear();
                return raw;
            }

            string baseName = Path.GetFileNameWithoutExtension(fp);
            int incrementMaterialName = 0;
            var roList = new List<RhinoObject>();
            foreach (var ro in _temp.Objects.GetObjectList(ObjectType.Mesh)) roList.Add(ro);

            foreach (var ro in roList)
            {
                if (!(ro?.Geometry is Mesh m)) continue;
                var dup = m.DuplicateMesh();
                if (dup == null) continue;

                // Bake texture mapping to vertices before transformation (same as TileImporter)
                var tm = ro.GetTextureMapping(1);
                if (tm != null) dup.SetTextureCoordinates(tm, Transform.Identity, false);
                raw.EcefMeshes.Add(dup);

                try
                {
                    var rmat = ro.RenderMaterial;
                    if (rmat != null)
                    {
                        string regTex = null;
                        try
                        {
                            rmat.Name = "G3DTile-" + baseName + "_" + incrementMaterialName;
                            var diffuseTexture = rmat.GetTextureFromUsage(Rhino.Render.RenderMaterial.StandardChildSlots.Diffuse);
                            if (diffuseTexture != null)
                            {
                                diffuseTexture.Name = rmat.Name;
                                incrementMaterialName++;
                                rmat.SetParameter(PhysicallyBased.Metallic, 0.0);

                                // Rhino unpacks the texture into a temporary folder that is deleted later (see Dispose), so copy it
                                // next to the GLB and point the material there.
                                var unpacked = diffuseTexture.Filename;
                                if (!string.IsNullOrWhiteSpace(unpacked) && File.Exists(unpacked))
                                {
                                    try
                                    {
                                        var destDir = Path.GetDirectoryName(fp) ?? System.Environment.CurrentDirectory;
                                        var newName = Path.GetFileNameWithoutExtension(fp) + "_" + incrementMaterialName + Path.GetExtension(unpacked);
                                        var destPath = Path.Combine(destDir, newName);
                                        File.Copy(unpacked, destPath, true);
                                        try { diffuseTexture.Filename = destPath; regTex = destPath; } catch { }
                                    }
                                    catch (Exception ex) { raw.Notes.Add($"Failed to copy texture {unpacked}: {ex.Message}"); }
                                }
                            }
                        }
                        catch { }
                        var ghmat = new GH_Material(rmat);
                        TilePreview.RegisterTexture(ghmat, regTex);
                        raw.Materials.Add(ghmat);
                        rmat.Dispose();
                    }
                }
                catch { }
            }

            _temp.Objects.Clear();
            return raw;
        }

        // Materials already made in this session, by texture file
        private readonly Dictionary<string, GH_Material> _materialByTexture = new Dictionary<string, GH_Material>(StringComparer.OrdinalIgnoreCase);

        /// <summary>UI thread: materials for a tile read by GlbReader (one per mesh; shared per texture file).</summary>
        public List<GH_Material> MaterialsFor(RawTile raw) => MaterialsFor(raw?.TexturePaths, raw?.File);

        /// <summary>UI thread: one material per mesh, in the same order. Plain white where a mesh has no texture.</summary>
        public List<GH_Material> MaterialsFor(List<string> texturePaths, string glbPath)
        {
            var list = new List<GH_Material>();
            if (texturePaths == null) return list;
            foreach (var tex in texturePaths)
            {
                if (string.IsNullOrEmpty(tex)) { list.Add(new GH_Material(System.Drawing.Color.White)); continue; }
                if (!_materialByTexture.TryGetValue(tex, out var ghm))
                {
                    // A display material (the kind Grasshopper's Create Material makes) with the texture. Making a render
                    // material here instead took about 65 ms per tile on the UI thread; this takes under 1 ms. Baking
                    // still gives each object a render material with the texture (TilePreview.Bake).
                    var dm = new Rhino.Display.DisplayMaterial(System.Drawing.Color.White);
                    try { dm.SetBitmapTexture(tex, true); } catch { }
                    ghm = new GH_Material(dm);
                    TilePreview.RegisterTexture(ghm, tex);
                    _materialByTexture[tex] = ghm;
                }
                list.Add(ghm);
            }
            return list;
        }

        public void Dispose()
        {
            if (_temp == null) return;
            // Ask for the folder before the doc is closed; afterwards it can no longer be looked up.
            string unpack = null;
            try { unpack = Rhino.Render.Utilities.GetUnpackedFilesCacheFolder(_temp, false); } catch { }
            try { _temp.Objects.Clear(); _temp.Dispose(); } catch { }
            _temp = null;
            try { if (!string.IsNullOrEmpty(unpack) && Directory.Exists(unpack)) Directory.Delete(unpack, true); } catch { }
        }
    }

    /// <summary>
    /// ECEF -> model orientation for imported tile meshes, safe to run on ONE background thread.
    /// Create it on the UI thread (after GeoUtils.SetSpatialReferences) so it copies the current SRS setup.
    /// </summary>
    public sealed class TileOrienter : IDisposable
    {
        // SRS copies taken on the UI thread; the transforms are created lazily on the thread that orients,
        // so no GDAL object is ever shared with GeoUtils' statics (replaced on every solve) or another thread.
        private readonly OSGeo.OSR.SpatialReference _ecefSrs, _geoidSrs, _heronSrs;
        private OSGeo.OSR.CoordinateTransformation _ecefToGeoid;
        private OSGeo.OSR.CoordinateTransformation _geoidToHeron;
        // Last step: from the Heron SRS to model units and position, using the EarthAnchorPoint.
        private readonly Transform _heronToModel;
        // With NAVD88 or ellipsoid heights set in Set SRS: the difference from EGM2008 at each place (see VerticalDatums.cs);
        // null for EGM2008.
        private readonly HeightOffset _navd;
        // With a Heron SRS on a continent's own datum (such as NAD83): the drift from WGS84 at each place (see VerticalDatums.cs);
        // null for WGS84.
        private readonly FrameShift _frame;
        // Meters in one unit of the Heron SRS: heights are put in the SRS's units (feet for state plane) before the model step.
        private readonly double _heightUnits = 1;

        /// <summary>The heights given back (EPSG code), from Set SRS when this was made.</summary>
        public int VerticalDatum { get; }

        /// <summary>True if some points were outside the NAVD88 grids, so their heights are EGM2008.</summary>
        public bool OutsideGrids => _navd != null && _navd.OutsideGrids;

        public TileOrienter()
        {
            _ecefSrs = GeoUtils._wgsEcefSrs.Clone();
            _geoidSrs = GeoUtils._wgsGeoidSrs.Clone();
            _heronSrs = GeoUtils._heronSrs.Clone();
            _heronToModel = GeoUtils._heronSrsToModelTransform;
            VerticalDatum = HeronSRS.Instance.VerticalDatum;
            if (VerticalDatum != VerticalDatums.Egm2008) _navd = new HeightOffset(VerticalDatum);
            _frame = FrameShift.For(_heronSrs);
            _heightUnits = GeoUtils.HeightUnitsOf(_heronSrs);
        }

        /// <summary>
        /// Changes the mesh from ECEF to model coordinates and returns the same mesh. In order:
        ///   1. ECEF -> longitude, latitude and height above sea level (EGM2008, a worldwide sea level model, or NAVD88
        ///      if Set SRS says so, see VerticalDatums.cs)
        ///   2. -> the Heron SRS (the coordinate system set in Heron)
        ///   3. -> model coordinates
        /// </summary>
        public Mesh Orient(Mesh ecefMesh)
        {
            var verts = ecefMesh.Vertices;
            int n = verts.Count;
            var x = new double[n]; var y = new double[n]; var z = new double[n];
            for (int i = 0; i < n; i++) { var p = verts.Point3dAt(i); x[i] = p.X; y[i] = p.Y; z[i] = p.Z; }

            var model = EcefToModel(x, y, z);
            for (int i = 0; i < n; i++) verts.SetVertex(i, model[i]);

            // Drop faces with no area (two corners at the same place): some photogrammetry tiles have them, and
            // Rhino won't bake a mesh that does.
            ecefMesh.Faces.CullDegenerateFaces();
            // Split sharp edges (over 10 degrees) so buildings don't look smoothed, then drop unused vertices.
            ecefMesh.Unweld(RhinoMath.ToRadians(10), false);
            ecefMesh.Normals.ComputeNormals();
            ecefMesh.Compact();
            return ecefMesh;
        }

        /// <summary>
        /// Earth-centered (ECEF) points, given as three lists of coordinates, to model points: the same steps as
        /// Orient. The lists are changed. Used directly by Cesium Topography, which builds its meshes in model coordinates.
        /// </summary>
        public Point3d[] EcefToModel(double[] x, double[] y, double[] z)
        {
            int n = x.Length;
            if (_ecefToGeoid == null)
            {
                _ecefToGeoid = new OSGeo.OSR.CoordinateTransformation(_ecefSrs, _geoidSrs);
                _geoidToHeron = new OSGeo.OSR.CoordinateTransformation(_geoidSrs, _heronSrs);
            }
            // One native call per mesh instead of one per vertex.
            _ecefToGeoid.TransformPoints(n, x, y, z);
            // Now x and y are longitude and latitude and z is the EGM2008 height.  For NAVD88 or ellipsoid heights, add the
            // difference here.
            if (_navd != null) for (int i = 0; i < n; i++) z[i] += _navd.At(x[i], y[i]);
            // Into the horizontal datum of the Heron SRS (NAD83 in the US, for example), which GDAL alone treats as WGS84.  The
            // height part only matters for heights above the ellipsoid; sea level heights don't depend on the datum.
            if (_frame != null)
                for (int i = 0; i < n; i++)
                {
                    var s = _frame.At(x[i], y[i]);
                    x[i] += s.lon; y[i] += s.lat;
                    if (VerticalDatum == VerticalDatums.Ellipsoid) z[i] += s.h;
                }
            _geoidToHeron.TransformPoints(n, x, y, z);
            if (_heightUnits != 1) for (int i = 0; i < n; i++) z[i] /= _heightUnits;

            var result = new Point3d[n];
            for (int i = 0; i < n; i++)
            {
                var mp = new Point3d(x[i], y[i], z[i]);
                mp.Transform(_heronToModel);
                result[i] = mp;
            }
            return result;
        }

        /// <summary>
        /// Height above sea level (EGM2008) of one Earth-centered point, in meters: the first step of EcefToModel only.
        /// Used by Cesium Point Cloud to find how far sea level is above the ellipsoid at a tile.
        /// </summary>
        public double SeaLevelHeight(Point3d ecef)
        {
            if (_ecefToGeoid == null)
            {
                _ecefToGeoid = new OSGeo.OSR.CoordinateTransformation(_ecefSrs, _geoidSrs);
                _geoidToHeron = new OSGeo.OSR.CoordinateTransformation(_geoidSrs, _heronSrs);
            }
            var p = new[] { ecef.X, ecef.Y, ecef.Z };
            _ecefToGeoid.TransformPoint(p);
            return p[2];
        }

        public void Dispose()
        {
            try { _ecefToGeoid?.Dispose(); } catch { }
            try { _geoidToHeron?.Dispose(); } catch { }
            try { _navd?.Dispose(); } catch { }
            try { _frame?.Dispose(); } catch { }
            try { _ecefSrs?.Dispose(); _geoidSrs?.Dispose(); _heronSrs?.Dispose(); } catch { }
        }
    }
}
