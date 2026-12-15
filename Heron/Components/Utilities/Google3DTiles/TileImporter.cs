// Google 3D Tiles, step 5 (continued): imports a whole list of tile files at once.
// (See TilesetModels.cs for how the files fit together.)
// ImportMeshesFast is the one in use. It combines GlbReader, TileOrienter, TileImportSession and TileMemoryCache.
// The async components do the same steps bit by bit instead, so that Rhino stays responsive.

using Grasshopper.Kernel.Types;
using Newtonsoft.Json.Linq;
using OSGeo.OSR;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Rhino.Render.ChildSlotNames;
using Rhino.UI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>Turns a list of GLB files into meshes and materials placed in the model.</summary>
    public static class TileImporter
    {
        /// <summary>
        /// Short form of ImportMeshesFast for callers that don't know the LOD. Returns meshes in model coordinates,
        /// their materials, notes for the Info output and the copyright texts found in the files.
        /// </summary>
        public static List<Mesh> ImportMeshesOriented(
            List<string> glbFiles,
            out List<GH_Material> ghMaterials,
            out List<string> notes,
            out HashSet<string> copyrights)
        {
            return ImportMeshesFast(glbFiles, out ghMaterials, out notes, out copyrights, -1);
        }

        /// <summary>
        /// Import used by the regular AOI and POI components (UI thread; returns when done):
        /// tiles already in TileMemoryCache are re-used; the rest are read with GlbReader (SharpGLTF) and
        /// converted to model coordinates on worker threads, each with its own GDAL transforms. Tiles GlbReader
        /// cannot read (Draco, unknown required extensions, parse errors) fall back to Rhino's importer.
        /// Output order follows glbFiles. lod is only remembered with the cached tiles (-1 = unknown).
        /// </summary>
        public static List<Mesh> ImportMeshesFast(
            List<string> glbFiles,
            out List<GH_Material> ghMaterials,
            out List<string> notes,
            out HashSet<string> copyrights,
            int lod)
        {
            notes = new List<string>();
            ghMaterials = new List<GH_Material>();
            copyrights = new HashSet<string>();
            var outMeshes = new List<Mesh>();
            if (glbFiles == null || glbFiles.Count == 0) { notes.Add("No files to import."); return outMeshes; }

            Heron.GdalConfiguration.ConfigureOgr();
            if (GeoUtils._heronSrs == null || GeoUtils._wgsEcefSrs == null) GeoUtils.SetSpatialReferences();
            if (TileMemoryCache.EnsureSignature())
                notes.Add("Memory tile cache cleared: the geolocation (EarthAnchorPoint/units/SRS) changed.");

            var swAll = System.Diagnostics.Stopwatch.StartNew();
            var missing = glbFiles.Where(f => !string.IsNullOrWhiteSpace(f) && !TileMemoryCache.Tiles.ContainsKey(f))
                                  .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var f in missing.Where(f => !File.Exists(f)).ToList()) { notes.Add("Invalid path or file not found: " + f); missing.Remove(f); }
            int reused = glbFiles.Count(f => f != null && TileMemoryCache.Tiles.ContainsKey(f));

            // 1. Read GLBs in parallel (SharpGLTF)
            var parsed = new TileImportSession.RawTile[missing.Count];
            var reasons = new string[missing.Count];
            System.Threading.Tasks.Parallel.For(0, missing.Count, i =>
            {
                if (GlbReader.TryRead(missing[i], out var r, out var why)) parsed[i] = r; else reasons[i] = why;
            });
            long parseMs = swAll.ElapsedMilliseconds;

            // 2. ECEF -> model in parallel; each worker borrows an orienter (own GDAL objects, created here on the UI thread)
            int workers = Math.Max(1, Math.Min(System.Environment.ProcessorCount, 8));
            var pool = new System.Collections.Concurrent.ConcurrentBag<TileOrienter>();
            for (int i = 0; i < workers; i++) pool.Add(new TileOrienter());
            var oriented = new List<Mesh>[missing.Count];
            var swOrient = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                System.Threading.Tasks.Parallel.For(0, missing.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
                {
                    if (parsed[i] == null) return;
                    // Borrow an orienter, use it, put it back ("finally"), so no two threads use the same one at once.
                    if (!pool.TryTake(out var o)) o = null;
                    try
                    {
                        var list = new List<Mesh>();
                        foreach (var m in parsed[i].EcefMeshes) list.Add(o.Orient(m));
                        oriented[i] = list;
                    }
                    catch (Exception ex) { reasons[i] = "orient failed: " + ex.Message; parsed[i] = null; }
                    finally { if (o != null) pool.Add(o); }
                });
                long orientMs = swOrient.ElapsedMilliseconds;

                // 3. UI thread: materials, Rhino-importer fallback, cache
                int managed = 0, fallback = 0; string firstReason = null;
                using (var session = new TileImportSession())
                {
                    TileOrienter uiOrienter = null;
                    pool.TryTake(out uiOrienter);
                    for (int i = 0; i < missing.Count; i++)
                    {
                        var raw = parsed[i];
                        List<Mesh> meshes = oriented[i];
                        if (raw != null)
                        {
                            raw.Materials = session.MaterialsFor(raw);
                            managed++;
                        }
                        else
                        {
                            fallback++;
                            if (firstReason == null) firstReason = Path.GetFileName(missing[i]) + ": " + reasons[i];
                            raw = session.ImportRaw(missing[i]);
                            notes.AddRange(raw.Notes);
                            meshes = new List<Mesh>();
                            foreach (var m in raw.EcefMeshes)
                            {
                                try { meshes.Add(uiOrienter.Orient(m)); }
                                catch (Exception ex) { notes.Add("Orient failed for " + Path.GetFileName(missing[i]) + ": " + ex.Message); }
                            }
                        }
                        if (meshes != null && meshes.Count > 0)
                            TileMemoryCache.Put(missing[i], new CachedTile { Meshes = meshes, Materials = raw.Materials, Copyright = raw.Copyright, Box = CachedTile.BoxOf(meshes), Lod = lod });
                    }
                    if (uiOrienter != null) pool.Add(uiOrienter);
                }
                notes.Add(string.Format("GLB reader: SharpGLTF {0} tiles, Rhino importer fallback: {1}{2}; reused from memory: {3}",
                    managed, fallback, firstReason != null ? " (first: " + firstReason + ")" : "", reused));
                notes.Add(string.Format("Import time: {0} ms (parallel read {1} ms, parallel orient {2} ms, {3} worker threads)",
                    swAll.ElapsedMilliseconds, parseMs, orientMs, workers));
            }
            finally
            {
                while (pool.TryTake(out var o)) o.Dispose();
            }

            // 4. Outputs in the order given
            foreach (var f in glbFiles)
            {
                if (!TileMemoryCache.TryGet(f, out var t)) continue;
                outMeshes.AddRange(t.Meshes);
                ghMaterials.AddRange(t.Materials);
                if (!string.IsNullOrWhiteSpace(t.Copyright)) copyrights.Add(t.Copyright);
            }
            TileMemoryCache.Trim(glbFiles);
            return outMeshes;
        }

        /// <summary>
        /// Previous implementation (Rhino's importer, per-vertex conversion). Kept for comparison; not used.
        /// Skip this when reading the code for the first time.
        /// </summary>
        public static List<Mesh> ImportMeshesOrientedWithRhino(
            List<string> glbFiles,
            out List<GH_Material> ghMaterials,
            out List<string> notes,
            out HashSet<string> copyrights)
        {
            notes = new List<string>();
            ghMaterials = new List<GH_Material>();
            copyrights = new HashSet<string>();
            var outMeshes = new List<Mesh>();

            ///GDAL setup
            Heron.GdalConfiguration.ConfigureOgr();

            if (glbFiles == null || glbFiles.Count == 0)
            {
                notes.Add("No files to import.");
                return outMeshes;
            }

            // Rhino 8+ recommended (glTF import + code-driven IO)
            if (RhinoApp.ExeVersion < 8)
                throw new Exception("glTF/GLB code-driven import requires Rhino 8 or newer.");

            var activeDoc = RhinoDoc.ActiveDoc;
            if (activeDoc == null)
                throw new Exception("Active Rhino document required for EarthAnchorPoint conversion.");

            // Precompute transforms and scales once.
            var wgsToModel = Heron.Convert.WGSToXYZTransform(); // Inverse of Model->WGS transform.
            double unitScaleModelToMeters = Rhino.RhinoMath.UnitScale(activeDoc.ModelUnitSystem, UnitSystem.Meters);
            double metersToModel = unitScaleModelToMeters == 0 ? 1.0 : 1.0 / unitScaleModelToMeters;

            RhinoDoc temp = null;
            try
            {
                temp = RhinoDoc.CreateHeadless(null);
                temp.ModelUnitSystem = UnitSystem.Meters; // Imported GLBs assumed in meters (ECEF meters)
                
                foreach (var fp in glbFiles)
                {
                    if (string.IsNullOrWhiteSpace(fp) || !File.Exists(fp))
                    {
                        notes.Add($"Invalid path or file not found: {fp}");
                        continue;
                    }

                    // Extract copyright from GLB file before importing
                    try
                    {
                        var copyright = ExtractCopyrightFromGlb(fp);
                        if (!string.IsNullOrWhiteSpace(copyright))
                        {
                            copyrights.Add(copyright);
                        }
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"Failed to extract copyright from {Path.GetFileName(fp)}: {ex.Message}");
                    }

                    // Try the batch-mode import first: the plain Import(fp) overload throws on some setups
                    // (caught, but it raises an exception popup when a debugger or Rhino's exception
                    // reporting is attached). Keep the plain overload only as a fallback.
                    bool imported = false;
                    string importError = null;
                    try
                    {
                        var readOpts = new FileReadOptions
                        {
                            BatchMode = true,
                            ImportMode = true,
                            UseScaleGeometry = false
                        };
                        imported = temp.Import(fp, readOpts.OptionsDictionary);
                    }
                    catch (Exception ex) { imported = false; importError = ex.GetType().Name + ": " + ex.Message; }

                    if (!imported)
                    {
                        try
                        {
                            imported = temp.Import(fp);
                        }
                        catch (Exception ex) { imported = false; importError = (importError == null ? "" : importError + " / ") + ex.GetType().Name + ": " + ex.Message; }
                    }

                    if (!imported)
                    {
                        notes.Add($"Import failed: {Path.GetFileName(fp)}" + (importError != null ? " (" + importError + ")" : ""));
                        continue;
                    }

                    var roList = new List<RhinoObject>();
                    foreach (var ro in temp.Objects.GetObjectList(ObjectType.Mesh))
                        roList.Add(ro);

                    if (roList.Count == 0)
                    {
                        notes.Add($"No mesh objects imported from: {Path.GetFileName(fp)}");
                        continue;
                    }

                    string baseName = Path.GetFileNameWithoutExtension(fp);
                    int incrementMaterialName = 0; // Avoid duplicate material and bitmap names to avoid known issue in Rhino

                    foreach (var ro in roList)
                    {
                        if (!(ro?.Geometry is Mesh m))
                        {
                            if (ro != null) temp.Objects.Delete(ro, true);
                            continue;
                        }

                        var dup = m.DuplicateMesh();

                        if (dup == null)
                        {
                            if (ro != null) temp.Objects.Delete(ro, true);
                            continue;
                        }

                        // Bake texture mapping to vertexes before transformation
                        var tm = ro.GetTextureMapping(1);
                        if (tm != null) dup.SetTextureCoordinates(tm, Transform.Identity, false);

                        // Per-vertex ECEF -> WGS84 -> Model conversion.
                        // Assumptions: Source vertices are in ECEF meters (standard for Google Photorealistic 3D Tiles after glTF import).
                        var verts = dup.Vertices;
                        for (int i = 0; i < verts.Count; i++)
                        {
                            var ecef = verts.Point3dAt(i);
                            var modelPoint = GeoUtils.EcefToModelPoint(ecef);
                            verts.SetVertex(i, modelPoint);
                        }

                        dup.Unweld(Rhino.RhinoMath.ToRadians(10), false); // Unweld for cleaner looking meshes
                        dup.Normals.ComputeNormals();
                        dup.Compact();
                        outMeshes.Add(dup);

                        // Extract render material if available
                        try
                        {
                            var rmat = ro.RenderMaterial;
                            //var mat = ro.GetMaterial(true);
                            
                            if (rmat != null)
                            {
                                try
                                {
                                    // Rename material to indicate Google 3D Tile source and group them together in the material list
                                    rmat.Name = "G3DTile-" + baseName + "_" + incrementMaterialName;

                                    // Rename diffuse texture to match material name
                                    var diffuseTexture = rmat.GetTextureFromUsage(Rhino.Render.RenderMaterial.StandardChildSlots.Diffuse);
                                    diffuseTexture.Name = rmat.Name;

                                    incrementMaterialName++;

                                    // Ensure metallic is zero for typical photorealistic textures
                                    rmat.SetParameter(PhysicallyBased.Metallic, 0.0);

                                    // Copy the unpacked diffuse bitmap into the same directory as the GLB file,
                                    // renaming it to match the GLB base name while preserving the image extension.

                                    var diffuseBitmapUnpacked = diffuseTexture.Filename;
                                    if (!string.IsNullOrWhiteSpace(diffuseBitmapUnpacked) && File.Exists(diffuseBitmapUnpacked))
                                    {
                                        try
                                        {
                                            var destDir = Path.GetDirectoryName(fp) ?? System.Environment.CurrentDirectory;
                                            var newName = Path.GetFileNameWithoutExtension(fp) + "_" + incrementMaterialName + Path.GetExtension(diffuseBitmapUnpacked);
                                            var destPath = Path.Combine(destDir, newName);
                                            File.Copy(diffuseBitmapUnpacked, destPath, true);
                                            // Update the texture filename to the new copied path if desired
                                            try { diffuseTexture.Filename = destPath; } catch { }
                                            //notes.Add($"Copied texture to {destPath}");
                                        }
                                        catch (Exception ex)
                                        {
                                            notes.Add($"Failed to copy texture {diffuseBitmapUnpacked} to {fp}: {ex.Message}");
                                        }
                                    }
                                }
                                catch { }
                                ghMaterials.Add(new GH_Material(rmat));
                            }
                            // Material cleanup, may not be necessary
                            rmat.Dispose();
                        }
                        catch { }

                        if (ro != null)
                        {
                            temp.Objects.Delete(ro, true);
                        }
                    }

                    // Clear objects after processing each file
                    temp.Objects.Clear();
                }
            }
            finally
            {
                // Explicit cleanup and disposal
                if (temp != null)
                {
                    // Rhino creates a subfolder in \AppData\Local\McNeel\Rhinoceros\8.0\UnpackedFiles
                    // with texture maps when importing the glb files into the temp Rhino file.
                    // Delete this folder so unpacked files don't accumulate.
                    var tempUnpackFolder = Rhino.Render.Utilities.GetUnpackedFilesCacheFolder(temp, false);

                    try
                    {
                        temp.Objects.Clear();
                        temp.Dispose();
                    }
                    catch { }
                    temp = null;

                    if (Directory.Exists(tempUnpackFolder)) Directory.Delete(tempUnpackFolder, true);
                }

                // Force garbage collection to free memory
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            notes.Add($"Imported meshes: {outMeshes.Count}, materials: {ghMaterials.Count}");
            if (copyrights.Count > 0)
            {
                notes.Add($"Collected {copyrights.Count} unique copyright(s) from GLB files");
            }
            return outMeshes;
        }

        /// <summary>
        /// Extracts copyright information from a GLB file's asset metadata.
        /// GLB format: 12-byte header + JSON chunk + BIN chunk
        /// </summary>
        internal static string ExtractCopyrightFromGlb(string glbPath)
        {
            using (var fs = new FileStream(glbPath, FileMode.Open, FileAccess.Read))
            using (var br = new BinaryReader(fs))
            {
                // Read GLB header (12 bytes)
                var magic = br.ReadUInt32(); // 0x46546C67 = "glTF"
                if (magic != 0x46546C67)
                    return null;

                var version = br.ReadUInt32(); // Should be 2
                var length = br.ReadUInt32();  // Total file length

                // Read first chunk (JSON)
                var chunkLength = br.ReadUInt32();
                var chunkType = br.ReadUInt32(); // 0x4E4F534A = "JSON"

                if (chunkType != 0x4E4F534A)
                    return null;

                // Read JSON data
                var jsonBytes = br.ReadBytes((int)chunkLength);
                var jsonString = Encoding.UTF8.GetString(jsonBytes);

                // Parse JSON to extract copyright
                try
                {
                    var json = JObject.Parse(jsonString);
                    var copyright = json["asset"]?["copyright"]?.ToString();
                    return copyright;
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}