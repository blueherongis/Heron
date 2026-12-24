// Point Cloud tiles (.pnts): the point format of 3D Tiles 1.0, used by Cesium ion for point clouds (LAS and LAZ uploads,
// and Asset Depot point clouds such as Melbourne, 43978).
//
// A .pnts file is a 28-byte header, then a "feature table" (JSON, then binary) and a "batch table" (per-point properties,
// not read here). The feature table's JSON says how many points there are and where their data is in the binary part:
//   POSITION            3 floats per point, relative to RTC_CENTER (a point near the tile, in the tile's coordinates)
//   POSITION_QUANTIZED  3 unsigned shorts per point, scaled into the box given by QUANTIZED_VOLUME_OFFSET and _SCALE
//   RGBA, RGB, RGB565   colors; or CONSTANT_RGBA, one color for every point
// Cesium ion compresses most point tiles with Draco (the 3DTILES_draco_point_compression extension): then the
// positions and colors are in one Draco block, which Rhino decodes.
// A composite tile (.cmpt) holds several tiles one after another; the point tiles in it are read too.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;

namespace Heron
{
    public static class Pnts
    {
        /// <summary>One tile's points, in the tile's own coordinates (before the tileset's transforms). Colors may be null.</summary>
        public sealed class Points
        {
            public Point3d[] Positions;
            public Color[] Colors;
        }

        public static bool IsPnts(byte[] d) => d != null && d.Length >= 28 && Encoding.ASCII.GetString(d, 0, 4) == "pnts";
        public static bool IsCmpt(byte[] d) => d != null && d.Length >= 16 && Encoding.ASCII.GetString(d, 0, 4) == "cmpt";

        /// <summary>The point tiles in a file: the file itself if it is a .pnts, or the .pnts tiles inside a .cmpt.</summary>
        public static List<Points> Read(byte[] data)
        {
            var list = new List<Points>();
            if (IsPnts(data)) list.Add(ReadOne(data, 0));
            else if (IsCmpt(data))
            {
                // Composite: header (magic, version, byteLength, tilesLength), then the tiles, each starting with its own magic and byteLength.
                int count = BitConverter.ToInt32(data, 12), at = 16;
                for (int i = 0; i < count && at + 12 <= data.Length; i++)
                {
                    int len = BitConverter.ToInt32(data, at + 8);
                    if (Encoding.ASCII.GetString(data, at, 4) == "pnts") list.Add(ReadOne(data, at));
                    at += len;
                }
            }
            return list;
        }

        private static Points ReadOne(byte[] d, int start)
        {
            int ftJsonLen = BitConverter.ToInt32(d, start + 12), ftBinLen = BitConverter.ToInt32(d, start + 16);
            var ft = JObject.Parse(Encoding.UTF8.GetString(d, start + 28, ftJsonLen).TrimEnd('\0', ' '));
            int bin = start + 28 + ftJsonLen; // start of the feature table's binary part
            int n = (int)ft["POINTS_LENGTH"];
            var rtc = Vec(ft["RTC_CENTER"]) ?? Vector3d.Zero;
            var res = new Points();

            var draco = ft["extensions"]?["3DTILES_draco_point_compression"];
            if (draco != null)
            {
                ReadDraco(d, bin + (int)draco["byteOffset"], (int)draco["byteLength"], res);
                // Quantized positions come out of Draco as whole numbers, still to be scaled into their box.
                if (draco["properties"]?["POSITION_QUANTIZED"] != null) Dequantize(res.Positions, ft);
            }
            else
            {
                res.Positions = new Point3d[n];
                if (ft["POSITION"] != null)
                {
                    int o = bin + (int)ft["POSITION"]["byteOffset"];
                    for (int i = 0; i < n; i++, o += 12)
                        res.Positions[i] = new Point3d(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8));
                }
                else if (ft["POSITION_QUANTIZED"] != null)
                {
                    int o = bin + (int)ft["POSITION_QUANTIZED"]["byteOffset"];
                    for (int i = 0; i < n; i++, o += 6)
                        res.Positions[i] = new Point3d(BitConverter.ToUInt16(d, o), BitConverter.ToUInt16(d, o + 2), BitConverter.ToUInt16(d, o + 4));
                    Dequantize(res.Positions, ft);
                }
                else throw new Exception("The point tile has no positions.");
                res.Colors = ReadColors(d, bin, n, ft);
            }
            if (res.Colors == null && ft["CONSTANT_RGBA"] is JArray c && c.Count >= 3)
            {
                var one = Color.FromArgb((int)c[0], (int)c[1], (int)c[2]);
                res.Colors = new Color[res.Positions.Length];
                for (int i = 0; i < res.Colors.Length; i++) res.Colors[i] = one;
            }
            if (!rtc.IsZero) for (int i = 0; i < res.Positions.Length; i++) res.Positions[i] += rtc;
            return res;
        }

        /// <summary>Colors stored without compression, or null if there are none.</summary>
        private static Color[] ReadColors(byte[] d, int bin, int n, JObject ft)
        {
            var colors = new Color[n];
            if (ft["RGBA"] != null)
            {
                int o = bin + (int)ft["RGBA"]["byteOffset"];
                for (int i = 0; i < n; i++, o += 4) colors[i] = Color.FromArgb(d[o], d[o + 1], d[o + 2]);
            }
            else if (ft["RGB"] != null)
            {
                int o = bin + (int)ft["RGB"]["byteOffset"];
                for (int i = 0; i < n; i++, o += 3) colors[i] = Color.FromArgb(d[o], d[o + 1], d[o + 2]);
            }
            else if (ft["RGB565"] != null)
            {
                // 5 bits red, 6 green, 5 blue, packed in a short.
                int o = bin + (int)ft["RGB565"]["byteOffset"];
                for (int i = 0; i < n; i++, o += 2)
                {
                    int v = BitConverter.ToUInt16(d, o);
                    colors[i] = Color.FromArgb(((v >> 11) & 31) * 255 / 31, ((v >> 5) & 63) * 255 / 63, (v & 31) * 255 / 31);
                }
            }
            else return null;
            return colors;
        }

        // Rhino's Draco decoder, used by one thread at a time to be safe.
        private static readonly object _dracoLock = new object();

        /// <summary>Decodes the Draco block with Rhino, which gives a point cloud with colors.</summary>
        private static void ReadDraco(byte[] d, int offset, int length, Points res)
        {
            var block = new byte[length];
            Buffer.BlockCopy(d, offset, block, 0, length);
            GeometryBase g;
            lock (_dracoLock) g = Rhino.FileIO.DracoCompression.DecompressByteArray(block);
            var pc = g as PointCloud ?? throw new Exception("Could not decode the point tile's Draco compression.");
            res.Positions = pc.GetPoints();
            if (pc.ContainsColors) res.Colors = FixDracoColors(pc.GetColors());
            pc.Dispose();
        }

        /// <summary>
        /// Rhino reads a three-part (RGB) Draco color into the wrong parts of the color: red comes out as alpha, green as
        /// red and blue as green, and blue is always 0. When that is so (every blue 0, some alpha not 255), the parts are
        /// moved back.
        /// </summary>
        private static Color[] FixDracoColors(Color[] c)
        {
            bool shifted = c.Length > 0;
            bool anyAlpha = false;
            foreach (var x in c) { if (x.B != 0) { shifted = false; break; } if (x.A != 255) anyAlpha = true; }
            if (!shifted || !anyAlpha) return c;
            var fixedColors = new Color[c.Length];
            for (int i = 0; i < c.Length; i++) fixedColors[i] = Color.FromArgb(c[i].A, c[i].R, c[i].G);
            return fixedColors;
        }

        /// <summary>Quantized positions (0 to 65535 along each side) to positions in the tile: offset + value / 65535 * scale.</summary>
        private static void Dequantize(Point3d[] p, JObject ft)
        {
            var off = Vec(ft["QUANTIZED_VOLUME_OFFSET"]) ?? Vector3d.Zero;
            var sc = Vec(ft["QUANTIZED_VOLUME_SCALE"]) ?? new Vector3d(1, 1, 1);
            for (int i = 0; i < p.Length; i++)
                p[i] = new Point3d(off.X + p[i].X / 65535.0 * sc.X, off.Y + p[i].Y / 65535.0 * sc.Y, off.Z + p[i].Z / 65535.0 * sc.Z);
        }

        private static Vector3d? Vec(JToken t) => t is JArray a && a.Count >= 3 ? new Vector3d((double)a[0], (double)a[1], (double)a[2]) : (Vector3d?)null;
    }
}
