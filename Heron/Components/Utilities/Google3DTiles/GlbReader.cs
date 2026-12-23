// Google 3D Tiles, step 5: turns a tile file into Rhino meshes.
// (See TilesetModels.cs for how the files fit together.)
//
// A GLB is the binary form of glTF, a common 3D file format: a header, a block of JSON describing the
// scene, then the raw numbers (vertices, faces) and images. The open source SharpGLTF library does most of the reading.
// "Nodes" are the objects in the scene. Each has a matrix that places it relative to its parent.
//
// Why not just use Rhino's importer? It has to run on the UI thread, one file at a time, which freezes
// Rhino while it works. It also rounds coordinates (see the note on double precision below).

using Newtonsoft.Json.Linq;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>
    /// Reads a Google 3D Tiles GLB without Rhino's importer, so it can run on any background thread
    /// (several at once). Produces the same thing TileImportSession.ImportRaw does: meshes in ECEF
    /// (glTF node transforms applied in double precision, then glTF Y-up -> Z-up like Rhino's importer),
    /// texture coordinates (V flipped to Rhino's convention) and the base colour texture written next
    /// to the GLB. Materials are NOT created here (Rhino render content belongs on the UI thread);
    /// the caller makes them from RawTile.TexturePaths.
    ///
    /// Returns false (with a reason) for anything it does not handle, e.g. a required extension other
    /// than KHR_materials_unlit (Draco compression...), non-triangle primitives or a parse error; the
    /// caller then falls back to Rhino's importer for that tile.
    /// </summary>
    public static class GlbReader
    {
        private static readonly HashSet<string> SupportedRequired =
            new HashSet<string>(StringComparer.Ordinal) { "KHR_materials_unlit" };

        /// <summary>
        /// Reads one GLB. Returns true with the meshes in raw, or false with the reason; it never throws.
        /// The meshes are still in ECEF: TileOrienter moves them to their place in the model.
        /// </summary>
        public static bool TryRead(string fp, out TileImportSession.RawTile raw, out string reason)
        {
            raw = null; reason = null;
            try
            {
                if (string.IsNullOrWhiteSpace(fp) || !File.Exists(fp)) { reason = "file not found"; return false; }
                var bytes = File.ReadAllBytes(fp);

                // ---- GLB header + JSON chunk (read here too, to get node matrices in double precision) ----
                // Why double precision matters: ECEF coordinates are ~6,400,000 m. A "float" has about 7 digits, so
                // at that size it can only step in half meters. A "double" has about 15 digits. SharpGLTF hands out
                // the matrices as floats, so they are read from the JSON text instead.
                if (bytes.Length < 20 || BitConverter.ToUInt32(bytes, 0) != 0x46546C67) { reason = "not a GLB"; return false; }
                int jsonLen = (int)BitConverter.ToUInt32(bytes, 12);
                if (BitConverter.ToUInt32(bytes, 16) != 0x4E4F534A || 20 + jsonLen > bytes.Length) { reason = "no JSON chunk"; return false; }
                var json = JObject.Parse(Encoding.UTF8.GetString(bytes, 20, jsonLen));

                if (json["extensionsRequired"] is JArray req)
                {
                    var unsupported = req.Select(t => t.ToString()).Where(e => !SupportedRequired.Contains(e)).ToList();
                    if (unsupported.Count > 0) { reason = "requires " + string.Join(", ", unsupported); return false; }
                }

                var model = SharpGLTF.Schema2.ModelRoot.ReadGLB(new MemoryStream(bytes, false),
                    new SharpGLTF.Schema2.ReadSettings { Validation = SharpGLTF.Validation.ValidationMode.Skip });

                var result = new TileImportSession.RawTile { File = fp, TexturePaths = new List<string>(), Managed = true };
                result.Copyright = json["asset"]?["copyright"]?.ToString();

                // Properties of each feature (e.g. each building), saved next to the GLB when a Cesium ion tile was downloaded.
                // With them, a mesh holding many features is split into one mesh per feature, each carrying its properties.
                var featureProps = FeatureProperties.Read(fp);

                var jsonNodes = json["nodes"] as JArray;
                var scene = model.DefaultScene ?? model.LogicalScenes.FirstOrDefault();
                if (scene == null) { reason = "no scene"; return false; }

                // glTF is Y-up; Rhino's importer converts to Z-up: (x, y, z) -> (x, -z, y).
                var yUpToZUp = Transform.Identity;
                yUpToZUp.M11 = 0; yUpToZUp.M12 = -1;
                yUpToZUp.M21 = 1; yUpToZUp.M22 = 0;

                string baseName = Path.GetFileNameWithoutExtension(fp);
                string dir = Path.GetDirectoryName(fp) ?? ".";
                var texByImage = new Dictionary<int, string>();
                int texCounter = 0;

                // Handles one node, then its children. A node's final position = parent matrix * its own matrix.
                void Visit(SharpGLTF.Schema2.Node node, Transform parent)
                {
                    var world = parent * LocalMatrix(jsonNodes, node.LogicalIndex);
                    if (node.Mesh != null)
                    {
                        var xf = yUpToZUp * world;
                        // A "primitive" is one piece of a mesh with a single material.
                        foreach (var prim in node.Mesh.Primitives)
                        {
                            if (prim.DrawPrimitiveType != SharpGLTF.Schema2.PrimitiveType.TRIANGLES)
                                throw new NotSupportedException("primitive mode " + prim.DrawPrimitiveType);
                            var posAcc = prim.GetVertexAccessor("POSITION") ?? throw new NotSupportedException("no POSITION");
                            var pos = posAcc.AsVector3Array();
                            var uvAcc = prim.GetVertexAccessor("TEXCOORD_0");
                            var uv = uvAcc?.AsVector2Array();

                            var mesh = new Mesh();
                            mesh.Vertices.UseDoublePrecisionVertices = true; // ECEF values are ~6.4e6 m
                            mesh.Vertices.Capacity = pos.Count;
                            for (int i = 0; i < pos.Count; i++)
                            {
                                var p = new Point3d(pos[i].X, pos[i].Y, pos[i].Z);
                                p.Transform(xf);
                                mesh.Vertices.Add(p);
                            }
                            // UV = where each vertex sits on the texture image. glTF counts V from the top, Rhino from the bottom.
                            if (uv != null && uv.Count == pos.Count)
                            {
                                mesh.TextureCoordinates.Capacity = uv.Count;
                                for (int i = 0; i < uv.Count; i++) mesh.TextureCoordinates.Add(uv[i].X, 1.0 - uv[i].Y);
                            }

                            // Faces: every three numbers are the vertices of one triangle.
                            var idxAcc = prim.IndexAccessor;
                            if (idxAcc != null)
                            {
                                var idx = idxAcc.AsIndicesArray();
                                for (int i = 0; i + 2 < idx.Count; i += 3)
                                    mesh.Faces.AddFace((int)idx[i], (int)idx[i + 1], (int)idx[i + 2]);
                            }
                            else
                            {
                                for (int i = 0; i + 2 < pos.Count; i += 3) mesh.Faces.AddFace(i, i + 1, i + 2);
                            }
                            if (mesh.Faces.Count == 0) continue;

                            // Which feature each vertex belongs to (3D Tiles "_BATCHID")
                            var batchAcc = featureProps != null ? prim.GetVertexAccessor("_BATCHID") : null;
                            var batchIds = batchAcc?.AsScalarArray();
                            List<Mesh> parts = (batchIds != null && batchIds.Count == pos.Count)
                                ? FeatureProperties.SplitByFeature(mesh, i => (int)Math.Round(batchIds[i]), featureProps)
                                : new List<Mesh> { mesh };

                            // Base colour texture -> file next to the GLB (re-used if the same image is already there)
                            string texPath = null;
                            var image = prim.Material?.FindChannel("BaseColor")?.Texture?.PrimaryImage;
                            if (image != null)
                            {
                                if (!texByImage.TryGetValue(image.LogicalIndex, out texPath))
                                {
                                    var content = image.Content;
                                    var ext = string.IsNullOrEmpty(content.FileExtension) ? "jpg" : content.FileExtension;
                                    var imageBytes = content.Content.ToArray();
                                    texPath = Path.Combine(dir, baseName + "_" + (++texCounter) + "." + ext);
                                    // The tile was downloaded again with a different image: give it a new name. The old file
                                    // stays, as baked objects may use it, and Rhino would keep showing it under the same name.
                                    if (File.Exists(texPath) && !GoogleTilesApi.SameContent(texPath, imageBytes))
                                        texPath = Path.Combine(dir, baseName + "_" + texCounter + "_" + ShortHash(imageBytes) + "." + ext);
                                    if (!File.Exists(texPath))
                                    {
                                        // Write under a temporary name first, so another thread never sees a half-written image.
                                        var tmp = texPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                        File.WriteAllBytes(tmp, imageBytes);
                                        try { File.Move(tmp, texPath, true); } catch { try { File.Delete(tmp); } catch { } }
                                    }
                                    texByImage[image.LogicalIndex] = texPath;
                                }
                            }
                            foreach (var part in parts)
                            {
                                result.EcefMeshes.Add(part);
                                result.TexturePaths.Add(texPath);
                            }
                        }
                    }
                    foreach (var child in node.VisualChildren) Visit(child, world);
                }

                foreach (var n in scene.VisualChildren) Visit(n, Transform.Identity);

                if (result.EcefMeshes.Count == 0)
                {
                    // A tile with no meshes at all is empty (Cesium OSM Buildings has some): nothing to show, and no error.
                    if (!(json["meshes"] is JArray jm) || jm.Count == 0) { raw = result; return true; }
                    reason = "no triangle meshes"; return false;
                }
                raw = result;
                return true;
            }
            catch (Exception ex)
            {
                raw = null;
                reason = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>Short fingerprint of an image, to tell versions apart in the file name.</summary>
        private static string ShortHash(byte[] data)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(data), 0, 4).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Node local matrix from the glTF JSON, in double precision (matrix or TRS).</summary>
        private static Transform LocalMatrix(JArray nodes, int index)
        {
            var t = Transform.Identity;
            if (nodes == null || index < 0 || index >= nodes.Count) return t;
            var n = nodes[index];
            if (n["matrix"] is JArray m && m.Count == 16)
            {
                // glTF lists the 16 numbers column by column
                for (int c = 0; c < 4; c++)
                    for (int r = 0; r < 4; r++)
                        t[r, c] = (double)m[c * 4 + r];
                return t;
            }
            // Otherwise the node has separate translation, rotation and scale: scale first, then rotate, then move.
            var T = Transform.Identity; var R = Transform.Identity; var S = Transform.Identity;
            if (n["translation"] is JArray tr && tr.Count == 3)
                T = Transform.Translation((double)tr[0], (double)tr[1], (double)tr[2]);
            if (n["rotation"] is JArray q && q.Count == 4)
            {
                double x = (double)q[0], y = (double)q[1], z = (double)q[2], w = (double)q[3];
                R = new Quaternion(w, x, y, z).GetRotation(out Transform rot) ? rot : Transform.Identity;
            }
            if (n["scale"] is JArray s && s.Count == 3)
                S = Transform.Scale(Plane.WorldXY, (double)s[0], (double)s[1], (double)s[2]);
            return T * R * S;
        }
    }
}
