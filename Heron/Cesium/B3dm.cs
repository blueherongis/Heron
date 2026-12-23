// Batched 3D Model (.b3dm): the tile format of 3D Tiles 1.0, still used by many Cesium ion tilesets
// (Cesium OSM Buildings, most photogrammetry). A .b3dm is a GLB with two tables in front of it:
//   - the feature table: how many features the tile holds (BATCH_LENGTH), and often RTC_CENTER, a point in
//     ECEF that all the GLB's coordinates are relative to (so they can be stored as small numbers)
//   - the batch table: the properties of each feature (see FeatureProperties.cs)
// Heron saves the GLB part as the tile's .glb file, with RTC_CENTER written into it as a move of the whole
// scene, so the rest of the 3D Tiles engine reads it like any Google tile.

using Heron.Utilities.Google3DTiles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Heron
{
    public static class B3dm
    {
        public static bool IsB3dm(byte[] d) => d != null && d.Length >= 28 && d[0] == 'b' && d[1] == '3' && d[2] == 'd' && d[3] == 'm';

        /// <summary>Unpacks a gzip-compressed file (some servers send tiles that way without saying so). Other data is returned as it is.</summary>
        public static byte[] Unzip(byte[] d)
        {
            if (d == null || d.Length < 2 || d[0] != 0x1f || d[1] != 0x8b) return d;
            using (var input = new GZipStream(new MemoryStream(d), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        /// <summary>
        /// The GLB inside a .b3dm, with RTC_CENTER applied, and the properties of each feature (null if it has none).
        /// Throws for layouts Heron can't read.
        /// </summary>
        public static byte[] ToGlb(byte[] d, out List<Dictionary<string, string>> props)
        {
            props = null;
            int length = (int)BitConverter.ToUInt32(d, 8);
            int ftJson = (int)BitConverter.ToUInt32(d, 12), ftBin = (int)BitConverter.ToUInt32(d, 16);
            int btJson = (int)BitConverter.ToUInt32(d, 20), btBin = (int)BitConverter.ToUInt32(d, 24);
            long glbStart = 28L + ftJson + ftBin + btJson + btBin;
            // Very old .b3dm files (before 3D Tiles 1.0) have a shorter header; their numbers don't add up.
            if (length > d.Length || glbStart > length)
                throw new Exception("This .b3dm tile uses a layout from before 3D Tiles 1.0, which Heron can't read.");

            int at = 28;
            JObject featureTable = ftJson > 0 ? JObject.Parse(Encoding.UTF8.GetString(d, at, ftJson)) : new JObject();
            var featureBin = new ArraySegment<byte>(d, at + ftJson, ftBin);
            at += ftJson + ftBin;
            JObject batchTable = btJson > 0 ? JObject.Parse(Encoding.UTF8.GetString(d, at, btJson).TrimEnd('\0', ' ')) : null;
            byte[] batchBin = btBin > 0 ? d.Skip(at + btJson).Take(btBin).ToArray() : null;

            int count = (int?)featureTable["BATCH_LENGTH"] ?? 0;
            if (count > 0 && batchTable != null) props = FeatureProperties.FromBatchTable(batchTable, batchBin, count);

            var glb = d.Skip((int)glbStart).Take(length - (int)glbStart).ToArray();
            if (glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != 0x46546C67) throw new Exception("The .b3dm tile has no GLB in it.");
            if (BitConverter.ToUInt32(glb, 4) != 2) throw new Exception("The .b3dm tile holds glTF 1.0, which Heron can't read.");

            double[] rtc = null;
            if (featureTable["RTC_CENTER"] is JArray a && a.Count == 3) rtc = a.Select(v => (double)v).ToArray();
            else if (featureTable["RTC_CENTER"] is JObject o && featureBin.Count >= ((int?)o["byteOffset"] ?? 0) + 12)
            {
                int off = featureBin.Offset + ((int?)o["byteOffset"] ?? 0);
                rtc = new double[] { BitConverter.ToSingle(d, off), BitConverter.ToSingle(d, off + 4), BitConverter.ToSingle(d, off + 8) };
            }
            return FoldCesiumRtc(rtc != null ? Move(PadChunks(glb), rtc) : PadChunks(glb));
        }

        /// <summary>Applies the older CESIUM_RTC glTF extension (a center point like RTC_CENTER, stored inside the GLB) if the GLB has it.</summary>
        public static byte[] FoldCesiumRtc(byte[] glb)
        {
            var json = ReadJson(glb, out _);
            if (json?["extensions"]?["CESIUM_RTC"]?["center"] is JArray c && c.Count == 3)
            {
                ((JObject)json["extensions"]).Remove("CESIUM_RTC");
                if (json["extensionsUsed"] is JArray used) used.Where(t => (string)t == "CESIUM_RTC").ToList().ForEach(t => t.Remove());
                if (json["extensionsRequired"] is JArray req) req.Where(t => (string)t == "CESIUM_RTC").ToList().ForEach(t => t.Remove());
                return Move(WriteJson(glb, json), c.Select(v => (double)v).ToArray());
            }
            return glb;
        }

        /// <summary>
        /// Moves the whole glTF scene by center (ECEF, meters): a new top node with that translation holds the scene's
        /// nodes. glTF is Y-up and 3D Tiles turns it Z-up after the scene, so the move is written in Y-up: (x, z, -y).
        /// </summary>
        private static byte[] Move(byte[] glb, double[] center)
        {
            var json = ReadJson(glb, out _);
            if (json == null) return glb;
            // (Assign a new list only when there is none: assigning a list that is already in the JSON stores a copy.)
            if (!(json["nodes"] is JArray)) json["nodes"] = new JArray();
            var nodes = (JArray)json["nodes"];
            var scenes = json["scenes"] as JArray;
            if (scenes == null || scenes.Count == 0) return glb;
            foreach (var scene in scenes.OfType<JObject>())
            {
                var top = new JObject
                {
                    ["translation"] = new JArray(center[0], center[2], -center[1]),
                    ["children"] = scene["nodes"] is JArray children ? new JArray(children) : new JArray()
                };
                nodes.Add(top);
                scene["nodes"] = new JArray(nodes.Count - 1);
            }
            return WriteJson(glb, json);
        }

        private static JObject ReadJson(byte[] glb, out int jsonLength)
        {
            jsonLength = 0;
            if (glb == null || glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != 0x46546C67) return null;
            jsonLength = (int)BitConverter.ToUInt32(glb, 12);
            if (BitConverter.ToUInt32(glb, 16) != 0x4E4F534A || 20 + jsonLength > glb.Length) return null;
            return JObject.Parse(Encoding.UTF8.GetString(glb, 20, jsonLength));
        }

        /// <summary>
        /// The GLB with every part (chunk) padded to a multiple of 4 bytes, as the GLB format requires. Some tilesets
        /// (Cesium OSM Buildings) leave the binary part unpadded; CesiumJS accepts that, but the glTF readers Heron uses don't.
        /// </summary>
        public static byte[] PadChunks(byte[] glb)
        {
            if (glb == null || glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != 0x46546C67) return glb;
            var chunks = new List<(uint Type, byte[] Data)>();
            int at = 12;
            bool padded = true;
            while (at + 8 <= glb.Length)
            {
                int len = (int)BitConverter.ToUInt32(glb, at);
                uint type = BitConverter.ToUInt32(glb, at + 4);
                len = Math.Min(len, glb.Length - at - 8);
                // An empty binary part is not allowed either: it is left out.
                if (len > 0 || type == 0x4E4F534A) chunks.Add((type, glb.Skip(at + 8).Take(len).ToArray()));
                if (len % 4 != 0 || len == 0) padded = false;
                at += 8 + ((len + 3) & ~3);
            }
            if (padded) return glb;
            using (var ms = new MemoryStream())
            {
                ms.Write(glb, 0, 12);
                foreach (var (type, data) in chunks)
                {
                    int len = (data.Length + 3) & ~3;
                    ms.Write(BitConverter.GetBytes((uint)len), 0, 4);
                    ms.Write(BitConverter.GetBytes(type), 0, 4);
                    ms.Write(data, 0, data.Length);
                    byte pad = type == 0x4E4F534A ? (byte)0x20 : (byte)0; // JSON is padded with spaces, binary with zeros
                    for (int i = data.Length; i < len; i++) ms.WriteByte(pad);
                }
                var result = ms.ToArray();
                BitConverter.GetBytes((uint)result.Length).CopyTo(result, 8);
                return result;
            }
        }

        /// <summary>The GLB with its JSON part replaced (padded with spaces to a multiple of 4 bytes, as GLB requires).</summary>
        private static byte[] WriteJson(byte[] glb, JObject json)
        {
            ReadJson(glb, out int oldLength);
            var text = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(json, Formatting.None)); // (JToken.ToString(Formatting) is missing from the Newtonsoft.Json that Rhino loads)
            int padded = (text.Length + 3) & ~3;
            int rest = glb.Length - 20 - oldLength;
            var result = new byte[12 + 8 + padded + rest];
            Array.Copy(glb, 0, result, 0, 12);
            BitConverter.GetBytes((uint)result.Length).CopyTo(result, 8);
            BitConverter.GetBytes((uint)padded).CopyTo(result, 12);
            BitConverter.GetBytes(0x4E4F534Au).CopyTo(result, 16);
            Array.Copy(text, 0, result, 20, text.Length);
            for (int i = 20 + text.Length; i < 20 + padded; i++) result[i] = 0x20;
            Array.Copy(glb, 20 + oldLength, result, 20 + padded, rest);
            return result;
        }
    }
}
