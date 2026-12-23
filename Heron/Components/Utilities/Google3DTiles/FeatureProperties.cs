// 3D Tiles feature properties: the information that comes with each feature in a tile, for example the name,
// height and address of each building in Cesium OSM Buildings. Google's tiles have none.
// (See TilesetModels.cs for how the files fit together.)
//
// A tile can hold many features in one mesh. Each vertex then has a feature number (the "_BATCHID"), and the
// tile's "batch table" lists the properties for each number. Heron reads the batch table when a tile is
// downloaded (CesiumTilesApi), saves it next to the GLB as "<tile>.glb.props.json", and GlbReader uses it
// to split the mesh into one mesh per feature. The properties are stored on each mesh as user text, so they
// stay with the mesh through the memory cache, and baking copies them to the object's attribute user text.

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Heron.Utilities.Google3DTiles
{
    public static class FeatureProperties
    {
        /// <summary>The file holding the properties of the tile saved at glbPath.</summary>
        public static string PathFor(string glbPath) => glbPath + ".props.json";

        /// <summary>The properties of each feature in a tile (index = feature number), or null if the tile has none.</summary>
        public static List<Dictionary<string, string>> Read(string glbPath)
        {
            try
            {
                var path = PathFor(glbPath);
                if (!File.Exists(path)) return null;
                return JsonConvert.DeserializeObject<List<Dictionary<string, string>>>(File.ReadAllText(path));
            }
            catch { return null; }
        }

        /// <summary>Saves the properties next to the tile, or removes an old file when there are none.</summary>
        public static void Write(string glbPath, List<Dictionary<string, string>> props)
        {
            var path = PathFor(glbPath);
            try
            {
                if (props == null || props.Count == 0 || props.All(p => p.Count == 0)) { if (File.Exists(path)) File.Delete(path); return; }
                File.WriteAllText(path, JsonConvert.SerializeObject(props));
            }
            catch { /* the meshes still load, without properties */ }
        }

        /// <summary>
        /// Splits a mesh into one mesh per feature, using the feature number of each vertex, and stores each
        /// feature's properties on its mesh as user text. Faces go with the feature of their first vertex.
        /// </summary>
        public static List<Mesh> SplitByFeature(Mesh mesh, Func<int, int> featureOfVertex, List<Dictionary<string, string>> props)
        {
            var facesByFeature = new Dictionary<int, List<int>>();
            for (int f = 0; f < mesh.Faces.Count; f++)
            {
                int id = featureOfVertex(mesh.Faces[f].A);
                if (!facesByFeature.TryGetValue(id, out var list)) facesByFeature[id] = list = new List<int>();
                list.Add(f);
            }

            bool hasUv = mesh.TextureCoordinates.Count == mesh.Vertices.Count;
            var parts = new List<Mesh>();
            foreach (var kv in facesByFeature.OrderBy(k => k.Key))
            {
                var part = new Mesh();
                part.Vertices.UseDoublePrecisionVertices = true;
                var newIndex = new Dictionary<int, int>();
                int Map(int v)
                {
                    if (newIndex.TryGetValue(v, out int n)) return n;
                    n = part.Vertices.Add(mesh.Vertices.Point3dAt(v));
                    if (hasUv) part.TextureCoordinates.Add(mesh.TextureCoordinates[v]);
                    newIndex[v] = n;
                    return n;
                }
                foreach (int f in kv.Value)
                {
                    var face = mesh.Faces[f];
                    if (face.IsQuad) part.Faces.AddFace(Map(face.A), Map(face.B), Map(face.C), Map(face.D));
                    else part.Faces.AddFace(Map(face.A), Map(face.B), Map(face.C));
                }
                if (props != null && kv.Key >= 0 && kv.Key < props.Count && props[kv.Key] != null)
                    foreach (var p in props[kv.Key]) part.SetUserString(p.Key, p.Value);
                parts.Add(part);
            }
            return parts;
        }

        /// <summary>
        /// Reads a batch table: plain properties (one list per property) and the 3DTILES_batch_table_hierarchy
        /// extension, where a feature also takes the properties of its parents (Cesium OSM Buildings: a piece of
        /// geometry belongs to a building, which has the name, address and height). Values are kept as text.
        /// </summary>
        /// <param name="table">The batch table JSON.</param>
        /// <param name="binary">The batch table's binary part, for properties stored as numbers there.</param>
        /// <param name="count">Number of features (BATCH_LENGTH).</param>
        public static List<Dictionary<string, string>> FromBatchTable(JObject table, byte[] binary, int count)
        {
            var result = new List<Dictionary<string, string>>();
            for (int i = 0; i < count; i++) result.Add(new Dictionary<string, string>());
            if (table == null || count <= 0) return result;

            // Plain properties
            foreach (var prop in table.Properties())
            {
                if (prop.Name == "extensions" || prop.Name == "extras") continue;
                var values = Values(prop.Value, count, binary);
                if (values == null) continue;
                for (int i = 0; i < count; i++) AddValue(result[i], prop.Name, values[i]);
            }

            // Hierarchy
            if (table["extensions"]?["3DTILES_batch_table_hierarchy"] is JObject h && h["classes"] is JArray classes)
            {
                int instances = (int?)h["instancesLength"] ?? count;
                var classIds = Values(h["classIds"], instances, binary);
                if (classIds == null) return result;
                var parentCounts = h["parentCounts"] != null ? Values(h["parentCounts"], instances, binary) : null;
                int totalParents = parentCounts != null ? parentCounts.Sum(t => (int?)ToLong(t) ?? 0) : instances;
                var parentIds = h["parentIds"] != null ? Values(h["parentIds"], totalParents, binary) : null;

                // Position of each instance within its class, and where its parents start in parentIds
                var classIndex = new int[instances];
                var parentStart = new int[instances];
                var perClass = new int[classes.Count];
                int start = 0;
                var classValues = new Dictionary<string, List<JToken>>[classes.Count];
                for (int c = 0; c < classes.Count; c++)
                {
                    classValues[c] = new Dictionary<string, List<JToken>>();
                    int length = (int?)classes[c]["length"] ?? 0;
                    if (classes[c]["instances"] is JObject inst)
                        foreach (var p in inst.Properties())
                        {
                            var v = Values(p.Value, length, binary);
                            if (v != null) classValues[c][p.Name] = v;
                        }
                }
                for (int i = 0; i < instances; i++)
                {
                    int c = (int)(ToLong(classIds[i]) ?? 0);
                    classIndex[i] = (c >= 0 && c < perClass.Length) ? perClass[c]++ : 0;
                    parentStart[i] = start;
                    start += parentCounts != null ? (int)(ToLong(parentCounts[i]) ?? 0) : 1;
                }

                for (int f = 0; f < count && f < instances; f++)
                {
                    // The feature first, then its parents, grandparents...: a property found earlier wins.
                    var seen = new HashSet<int>();
                    var queue = new Queue<int>(); queue.Enqueue(f);
                    while (queue.Count > 0)
                    {
                        int i = queue.Dequeue();
                        if (i < 0 || i >= instances || !seen.Add(i)) continue;
                        int c = (int)(ToLong(classIds[i]) ?? -1);
                        if (c >= 0 && c < classes.Count)
                            foreach (var kv in classValues[c])
                                if (!result[f].ContainsKey(kv.Key) && classIndex[i] < kv.Value.Count)
                                    AddValue(result[f], kv.Key, kv.Value[classIndex[i]]);
                        if (parentIds == null) continue;
                        int n = parentCounts != null ? (int)(ToLong(parentCounts[i]) ?? 0) : 1;
                        for (int k = 0; k < n && parentStart[i] + k < parentIds.Count; k++)
                        {
                            int p = (int)(ToLong(parentIds[parentStart[i] + k]) ?? -1);
                            if (p != i) queue.Enqueue(p); // a feature at the top is its own parent
                        }
                    }
                }
            }
            return result;
        }

        private static void AddValue(Dictionary<string, string> into, string name, JToken value)
        {
            if (value == null || value.Type == JTokenType.Null || into.ContainsKey(name)) return;
            string text;
            if (value is JValue v)
                text = v.Value is IFormattable fm ? fm.ToString(null, CultureInfo.InvariantCulture) : v.Value?.ToString();
            else text = JsonConvert.SerializeObject(value, Formatting.None);
            if (text != null) into[name] = text;
        }

        private static long? ToLong(JToken t)
        {
            try { return t == null || t.Type == JTokenType.Null ? (long?)null : (long)Math.Round((double)t); } catch { return null; }
        }

        /// <summary>
        /// The values of one property: a JSON list, or a reference into the binary part
        /// ({"byteOffset", "componentType", "type"}). Null if it can't be read.
        /// </summary>
        private static List<JToken> Values(JToken token, int count, byte[] binary)
        {
            if (token is JArray arr) return arr.Count >= count ? arr.ToList() : arr.Concat(Enumerable.Repeat((JToken)null, count - arr.Count)).ToList();
            if (!(token is JObject o) || binary == null) return null;
            int offset = (int?)o["byteOffset"] ?? 0;
            string componentType = (string)o["componentType"] ?? "UNSIGNED_SHORT";
            string type = (string)o["type"] ?? "SCALAR";
            int components = type == "VEC2" ? 2 : type == "VEC3" ? 3 : type == "VEC4" ? 4 : 1;
            int size = componentType switch
            {
                "BYTE" => 1, "UNSIGNED_BYTE" => 1, "SHORT" => 2, "UNSIGNED_SHORT" => 2,
                "INT" => 4, "UNSIGNED_INT" => 4, "FLOAT" => 4, "DOUBLE" => 8, _ => 0
            };
            if (size == 0 || offset < 0 || offset + (long)count * components * size > binary.Length) return null;

            double Read(int at) => componentType switch
            {
                "BYTE" => (sbyte)binary[at],
                "UNSIGNED_BYTE" => binary[at],
                "SHORT" => BitConverter.ToInt16(binary, at),
                "UNSIGNED_SHORT" => BitConverter.ToUInt16(binary, at),
                "INT" => BitConverter.ToInt32(binary, at),
                "UNSIGNED_INT" => BitConverter.ToUInt32(binary, at),
                "FLOAT" => BitConverter.ToSingle(binary, at),
                _ => BitConverter.ToDouble(binary, at)
            };
            var list = new List<JToken>(count);
            for (int i = 0; i < count; i++)
            {
                int at = offset + i * components * size;
                if (components == 1) list.Add(new JValue(Read(at)));
                else
                {
                    var a = new JArray();
                    for (int c = 0; c < components; c++) a.Add(Read(at + c * size));
                    list.Add(a);
                }
            }
            return list;
        }
    }
}
