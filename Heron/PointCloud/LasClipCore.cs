using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LASzip.Net;

namespace Heron
{
    /// <summary>
    /// Copies the points of a LAS or LAZ file that fall inside a box or polygons into a new file, keeping everything about each point
    /// and the source file's header and VLRs.  Uses no Rhino types, so it can run on any thread.
    /// </summary>
    internal static class LasClipCore
    {
        public sealed class Result
        {
            public long Read;
            public long Kept;
            public List<string> Warnings = new List<string>();
        }

        /// <summary>
        /// Clips source into output.  Rings are closed outlines given as x,y pairs, seen from above.  A point is kept when it is inside
        /// an odd number of rings, so a ring inside another is a hole.  With no rings, only the x, y and z ranges are used.
        /// </summary>
        public static Result Clip(string source, string output, double minX, double minY, double maxX, double maxY,
            double minZ, double maxZ, IList<double[]> rings, IProgress<double> progress, CancellationToken cancel)
        {
            var result = new Result();
            var reader = new laszip();
            var writer = new laszip();
            bool readerOpen = false, writerOpen = false;
            try
            {
                Check(reader, reader.open_reader(source, out bool _), "open " + source);
                readerOpen = true;
                long count = LasParallelReader.PointCount(reader);

                ///The new file starts from a copy of the source header.  Its counts and extents are set from the points written.
                Check(writer, writer.set_header(reader.header), "copy the header");

                ///The counts and extents are only set again once a point is written, so start them at zero for a clip that keeps nothing
                var newHeader = writer.header;
                newHeader.number_of_point_records = 0;
                newHeader.extended_number_of_point_records = 0;
                for (int r = 0; r < newHeader.number_of_points_by_return.Length; r++) newHeader.number_of_points_by_return[r] = 0;
                for (int r = 0; r < newHeader.extended_number_of_points_by_return.Length; r++) newHeader.extended_number_of_points_by_return[r] = 0;
                newHeader.min_x = newHeader.min_y = newHeader.min_z = 0;
                newHeader.max_x = newHeader.max_y = newHeader.max_z = 0;

                ///A LAS 1.4 file may keep its coordinate system in an extended VLR, which this library cannot write, so keep it as a VLR
                if (reader.evlrs != null)
                {
                    foreach (var evlr in reader.evlrs)
                    {
                        if (evlr.record_length_after_header > ushort.MaxValue)
                        {
                            result.Warnings.Add("Left out extended VLR " + evlr.record_id + " because it is too large to keep.");
                            continue;
                        }
                        var vlr = new laszip_vlr
                        {
                            record_id = evlr.record_id,
                            record_length_after_header = (ushort)evlr.record_length_after_header,
                            data = evlr.data
                        };
                        Array.Copy(evlr.user_id, vlr.user_id, Math.Min(evlr.user_id.Length, vlr.user_id.Length));
                        Array.Copy(evlr.description, vlr.description, Math.Min(evlr.description.Length, vlr.description.Length));
                        Check(writer, writer.add_vlr(vlr), "copy extended VLR " + evlr.record_id);
                    }
                }

                bool compress = output.EndsWith(".laz", StringComparison.OrdinalIgnoreCase);
                Check(writer, writer.open_writer(output, compress), "create " + output);
                writerOpen = true;

                var h = reader.header;
                double xs = h.x_scale_factor, ys = h.y_scale_factor, zs = h.z_scale_factor;
                double xo = h.x_offset, yo = h.y_offset, zo = h.z_offset;
                var tester = rings != null && rings.Count > 0 ? new RingTester(rings) : null;

                ///Points are unpacked and tested on several threads, then written here in their original order
                LasParallelReader.Read(source, (blockReader, start, n) =>
                {
                    var kept = new List<laszip_point>();
                    var point = blockReader.point;
                    for (long i = 0; i < n; i++)
                    {
                        Check(blockReader, blockReader.read_point(), "read point " + (start + i));
                        double x = point.X * xs + xo;
                        if (x < minX || x > maxX) continue;
                        double y = point.Y * ys + yo;
                        if (y < minY || y > maxY) continue;
                        double z = point.Z * zs + zo;
                        if (z < minZ || z > maxZ) continue;
                        if (tester != null && !tester.Inside(x, y)) continue;
                        kept.Add(LasParallelReader.CopyPoint(point));
                    }
                    return (start + n, kept);
                },
                block =>
                {
                    foreach (var point in block.kept)
                    {
                        Check(writer, writer.set_point(point), "copy a point");
                        Check(writer, writer.write_point(), "write a point");
                        Check(writer, writer.update_inventory(), "count a point");
                    }
                    result.Kept += block.kept.Count;
                    result.Read = block.Item1;
                    progress?.Report((double)result.Read / Math.Max(1, count));
                }, cancel);
                return result;
            }
            finally
            {
                if (writerOpen) writer.close_writer();
                if (readerOpen) reader.close_reader();
            }
        }

        private static void Check(laszip zip, int code, string what)
        {
            if (code != 0) throw new InvalidOperationException("Could not " + what + ": " + zip.get_error());
        }

        /// <summary>
        /// Even-odd point in polygon test over several rings.  The edges are sorted into horizontal bands, so each test only looks at
        /// the few edges that cross the point's band.
        /// </summary>
        private sealed class RingTester
        {
            private readonly double _minY, _bandHeight;
            private readonly double[][] _bands; // per band: x1, y1, x2, y2 of each edge that crosses it

            public RingTester(IList<double[]> rings)
            {
                var edges = new List<double[]>();
                foreach (var ring in rings)
                {
                    int n = ring.Length / 2;
                    for (int i = 0; i < n; i++)
                    {
                        int j = (i + 1) % n;
                        if (ring[2 * i + 1] == ring[2 * j + 1]) continue; // a horizontal edge never crosses the test ray
                        edges.Add(new[] { ring[2 * i], ring[2 * i + 1], ring[2 * j], ring[2 * j + 1] });
                    }
                }

                int bandCount = Math.Max(1, Math.Min(4096, edges.Count / 4));
                _bands = new double[bandCount][];
                if (edges.Count == 0) { _minY = 0; _bandHeight = 1; _bands[0] = new double[0]; return; }

                _minY = edges.Min(e => Math.Min(e[1], e[3]));
                double maxY = edges.Max(e => Math.Max(e[1], e[3]));
                _bandHeight = Math.Max((maxY - _minY) / bandCount, 1e-9);

                var lists = new List<double>[bandCount];
                for (int b = 0; b < bandCount; b++) lists[b] = new List<double>();
                foreach (var e in edges)
                {
                    int first = Band(Math.Min(e[1], e[3])), last = Band(Math.Max(e[1], e[3]));
                    for (int b = first; b <= last; b++) lists[b].AddRange(e);
                }
                for (int b = 0; b < bandCount; b++) _bands[b] = lists[b].ToArray();
            }

            private int Band(double y) => Math.Max(0, Math.Min(_bands.Length - 1, (int)((y - _minY) / _bandHeight)));

            public bool Inside(double x, double y)
            {
                double offset = (y - _minY) / _bandHeight;
                if (offset < 0 || offset > _bands.Length) return false;
                var e = _bands[Math.Min(_bands.Length - 1, (int)offset)];
                bool inside = false;
                for (int k = 0; k < e.Length; k += 4)
                {
                    double y1 = e[k + 1], y2 = e[k + 3];
                    if ((y1 > y) == (y2 > y)) continue;
                    double xCross = e[k] + (y - y1) * (e[k + 2] - e[k]) / (y2 - y1);
                    if (x < xCross) inside = !inside;
                }
                return inside;
            }
        }
    }
}
