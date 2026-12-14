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
    /// Split GLB import for incremental (async) loading. The regular components keep using
    /// TileImporter.ImportMeshesOriented, which is unchanged.
    ///
    /// - ImportRaw (UI thread): imports ONE GLB into a headless doc that lives for the whole session,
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

        /// <summary>UI thread only.</summary>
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

        private readonly Dictionary<string, GH_Material> _materialByTexture = new Dictionary<string, GH_Material>(StringComparer.OrdinalIgnoreCase);

        /// <summary>UI thread: materials for a tile read by GlbReader (one per mesh; shared per texture file).</summary>
        public List<GH_Material> MaterialsFor(RawTile raw) => MaterialsFor(raw?.TexturePaths, raw?.File);

        public List<GH_Material> MaterialsFor(List<string> texturePaths, string glbPath)
        {
            var list = new List<GH_Material>();
            if (texturePaths == null) return list;
            foreach (var tex in texturePaths)
            {
                if (string.IsNullOrEmpty(tex)) { list.Add(new GH_Material(System.Drawing.Color.White)); continue; }
                if (!_materialByTexture.TryGetValue(tex, out var ghm))
                {
                    var name = "G3DTile-" + Path.GetFileNameWithoutExtension(tex);
                    var m = new Material { Name = name, DiffuseColor = System.Drawing.Color.White };
                    m.SetBitmapTexture(tex);
                    var rmat = Rhino.Render.RenderMaterial.CreateBasicMaterial(m);
                    if (rmat != null)
                    {
                        rmat.Name = name;
                        ghm = new GH_Material(rmat);
                        rmat.Dispose();
                    }
                    else ghm = new GH_Material(System.Drawing.Color.White);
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
        private readonly Transform _heronToModel;

        public TileOrienter()
        {
            _ecefSrs = GeoUtils._wgsEcefSrs.Clone();
            _geoidSrs = GeoUtils._wgsGeoidSrs.Clone();
            _heronSrs = GeoUtils._heronSrs.Clone();
            _heronToModel = GeoUtils._heronSrsToModelTransform;
        }

        public Mesh Orient(Mesh ecefMesh)
        {
            var verts = ecefMesh.Vertices;
            int n = verts.Count;
            var x = new double[n]; var y = new double[n]; var z = new double[n];
            for (int i = 0; i < n; i++) { var p = verts.Point3dAt(i); x[i] = p.X; y[i] = p.Y; z[i] = p.Z; }

            if (_ecefToGeoid == null)
            {
                _ecefToGeoid = new OSGeo.OSR.CoordinateTransformation(_ecefSrs, _geoidSrs);
                _geoidToHeron = new OSGeo.OSR.CoordinateTransformation(_geoidSrs, _heronSrs);
            }
            // One native call per mesh instead of one per vertex.
            _ecefToGeoid.TransformPoints(n, x, y, z);
            _geoidToHeron.TransformPoints(n, x, y, z);

            for (int i = 0; i < n; i++)
            {
                var mp = new Point3d(x[i], y[i], z[i]);
                mp.Transform(_heronToModel);
                verts.SetVertex(i, mp);
            }

            ecefMesh.Unweld(RhinoMath.ToRadians(10), false);
            ecefMesh.Normals.ComputeNormals();
            ecefMesh.Compact();
            return ecefMesh;
        }

        public void Dispose()
        {
            try { _ecefToGeoid?.Dispose(); } catch { }
            try { _geoidToHeron?.Dispose(); } catch { }
            try { _ecefSrs?.Dispose(); _geoidSrs?.Dispose(); _heronSrs?.Dispose(); } catch { }
        }
    }
}
