// Quantized-mesh terrain tiles: the format Cesium World Terrain (asset 1) and other ion terrain assets use.
// Spec: https://github.com/CesiumGS/quantized-mesh
//
// A tile is a small triangle mesh covering one longitude/latitude rectangle. Its points are stored compactly:
//   - u and v: position across the rectangle, 0 (west/south edge) to 32767 (east/north edge)
//   - h: height, 0 (the tile's lowest point) to 32767 (its highest), in meters above the WGS84 ellipsoid
// Each list is stored as differences from the previous value ("delta"), with small negative and positive numbers
// both made into small positive ones ("zigzag"), so most values fit in few bits and compress well.
// Triangles follow, then the points that lie on each of the four edges (used for skirts, see CesiumTerrain.cs).
// Optional extras at the end (normals, water mask, availability) are not needed and are skipped.

using System;
using System.IO;

namespace Heron
{
    public sealed class QuantizedMesh
    {
        public double MinHeight, MaxHeight;   // meters above the WGS84 ellipsoid
        public double[] U, V, H;              // per point: 0..1 across the tile west to east, south to north; height in meters
        public int[] Triangles;               // three point numbers per triangle
        public int[] West, South, East, North; // points on each edge

        public int VertexCount => U.Length;

        /// <summary>Reads a quantized-mesh tile (already unzipped). Throws if the data is too short.</summary>
        public static QuantizedMesh Parse(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                var q = new QuantizedMesh();

                // Header, 88 bytes: tile center (ECEF), min and max height, bounding sphere, horizon occlusion point.
                r.ReadBytes(24);
                q.MinHeight = r.ReadSingle();
                q.MaxHeight = r.ReadSingle();
                r.ReadBytes(32 + 24);

                // Points: all u values, then all v, then all h, each delta- and zigzag-encoded.
                int n = (int)r.ReadUInt32();
                var u = new int[n]; var v = new int[n]; var h = new int[n];
                Decode(r, u); Decode(r, v); Decode(r, h);
                q.U = new double[n]; q.V = new double[n]; q.H = new double[n];
                for (int i = 0; i < n; i++)
                {
                    q.U[i] = u[i] / 32767.0;
                    q.V[i] = v[i] / 32767.0;
                    q.H[i] = q.MinHeight + h[i] / 32767.0 * (q.MaxHeight - q.MinHeight);
                }

                // Triangles. Point numbers are 32-bit for big tiles (then 4-byte aligned), otherwise 16-bit.
                bool wide = n > 65536;
                if (wide && ms.Position % 4 != 0) ms.Position += 4 - ms.Position % 4;
                int triCount = (int)r.ReadUInt32();
                q.Triangles = new int[triCount * 3];
                // "High water mark" encoding: each value is how far below the highest number used so far, and 0
                // means "the next new point". Since points are numbered in the order triangles first use them,
                // the values stay small.
                int highest = 0;
                for (int i = 0; i < q.Triangles.Length; i++)
                {
                    int code = wide ? (int)r.ReadUInt32() : r.ReadUInt16();
                    q.Triangles[i] = highest - code;
                    if (code == 0) highest++;
                }

                // Edge points, in the order west, south, east, north (plain point numbers).
                q.West = ReadIndices(r, wide);
                q.South = ReadIndices(r, wide);
                q.East = ReadIndices(r, wide);
                q.North = ReadIndices(r, wide);
                return q;
            }
        }

        // Undoes the delta and zigzag encoding of one list.
        private static void Decode(BinaryReader r, int[] values)
        {
            int last = 0;
            for (int i = 0; i < values.Length; i++)
            {
                int z = r.ReadUInt16();
                last += (z >> 1) ^ -(z & 1); // zigzag: 0,1,2,3,4 -> 0,-1,1,-2,2
                values[i] = last;
            }
        }

        private static int[] ReadIndices(BinaryReader r, bool wide)
        {
            int count = (int)r.ReadUInt32();
            var a = new int[count];
            for (int i = 0; i < count; i++) a[i] = wide ? (int)r.ReadUInt32() : r.ReadUInt16();
            return a;
        }
    }
}
