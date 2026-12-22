using System;
using System.Collections.Generic;
using System.Linq;
using LASzip.Net;
using Rhino.Collections;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>
    /// Writes a point cloud that Import LAZ made back to a LAS or LAZ file, with the LAS data kept in its user dictionary: the same
    /// point format, scale, offset and VLRs, and every point's classification, returns, GPS time, colors and so on.  Locations come
    /// from the cloud itself, so a cloud that was moved is written where it is now.
    /// </summary>
    internal static class LasCloudWriter
    {
        /// <summary>Writes the cloud to path.  Used by Export LAZ when the cloud has its LAS data (Keep LAS Data on).</summary>
        /// <param name="cloud">The point cloud, for its colors (for points without LAS data) and its number of points.</param>
        /// <param name="data">The cloud's "HeronLAS" user dictionary.</param>
        /// <param name="wkt">A coordinate system to write instead of the original one, or empty to keep the original.</param>
        /// <param name="locations">Where to write each point, in the coordinates of the file.</param>
        /// <param name="newOffset">True if the locations are in a different coordinate system from the original, so the offset must change.</param>
        /// <param name="indexes">Where each point's data is in the arrays, or -1 to write a point with its location and color only.</param>
        public static void Write(PointCloud cloud, ArchivableDictionary data, int[] indexes, string path, string wkt, Point3d[] locations, bool newOffset)
        {
            ///Steps: 1. the header, from the file's details kept in the cloud, 2. the coordinate system, 3. each point, 4. close the file

            ///Step 1: the header
            var info = LasFileInfo.FromDictionary(data);
            int n = cloud.Count;
            int format = info.PointFormat;

            var header = new laszip_header
            {
                file_source_ID = info.FileSourceId,
                global_encoding = info.GlobalEncoding,
                version_major = info.VersionMajor,
                version_minor = info.VersionMinor,
                point_data_format = (byte)format,
                point_data_record_length = (ushort)info.RecordLength,
                x_scale_factor = info.Scale.X,
                y_scale_factor = info.Scale.Y,
                z_scale_factor = info.Scale.Z,
                x_offset = info.Offset.X,
                y_offset = info.Offset.Y,
                z_offset = info.Offset.Z,
                file_creation_day = (ushort)DateTime.Now.DayOfYear,
                file_creation_year = (ushort)DateTime.Now.Year
            };
            ///The offset is subtracted from every coordinate before it is stored as a whole number.  A new coordinate system needs a new
            ///offset near the points, or the whole numbers could get too large.
            if (newOffset && n > 0)
            {
                ///Whole numbers near the smallest location keep the stored integers small
                var box = new BoundingBox(locations);
                header.x_offset = Math.Floor(box.Min.X);
                header.y_offset = Math.Floor(box.Min.Y);
                header.z_offset = Math.Floor(box.Min.Z);
            }
            LasText.Fill(header.system_identifier, info.SystemIdentifier);
            LasText.Fill(header.generating_software, "Heron");

            ///Step 2: the coordinate system.  By default the original VLRs, including the original SRS, are written as they were.
            var vlrs = info.Vlrs;
            if (!string.IsNullOrEmpty(wkt))
            {
                ///Replace the original coordinate system with the WKT one, which needs LAS 1.4
                vlrs = vlrs.Where(v => LasText.Clean(v.user_id) != "LASF_Projection").ToList();
                var bytes = System.Text.Encoding.ASCII.GetBytes(wkt + "\0");
                var wktVlr = new laszip_vlr { record_id = 2112, record_length_after_header = (ushort)bytes.Length, data = bytes };
                LasText.Fill(wktVlr.user_id, "LASF_Projection");
                LasText.Fill(wktVlr.description, "OGC WKT Spatial Reference");
                vlrs.Add(wktVlr);
                header.version_minor = 4;
                header.global_encoding |= 16;
            }
            ///The header is a different size in each LAS version, and the points start after the header and the VLRs (54 bytes each, plus their data)
            header.header_size = (ushort)(header.version_minor >= 4 ? 375 : header.version_minor == 3 ? 235 : 227);
            header.vlrs = vlrs;
            header.number_of_variable_length_records = (uint)vlrs.Count;
            header.offset_to_point_data = (uint)(header.header_size + vlrs.Sum(v => 54 + (v.data?.Length ?? 0)));

            ///Step 3: each point.  First the lists of LAS data, one entry per point (null for a field the file doesn't have).
            var intensity = LasCloudData.Shorts(data, "Intensity");
            var returnNumber = LasCloudData.Bytes(data, "ReturnNumber");
            var numberOfReturns = LasCloudData.Bytes(data, "NumberOfReturns");
            var classification = LasCloudData.Bytes(data, "Classification");
            var classFlags = LasCloudData.Bytes(data, "ClassificationFlags");
            var scanFlags = LasCloudData.Bytes(data, "ScanFlags");
            var scanAngle = LasCloudData.Shorts(data, "ScanAngle");
            var userData = LasCloudData.Bytes(data, "UserData");
            var pointSourceId = LasCloudData.Shorts(data, "PointSourceId");
            var gpsTime = LasCloudData.Doubles(data, "GpsTime");
            var red = LasCloudData.Shorts(data, "Red");
            var green = LasCloudData.Shorts(data, "Green");
            var blue = LasCloudData.Shorts(data, "Blue");
            var nir = LasCloudData.Shorts(data, "Nir");
            var wave = LasCloudData.Bytes(data, "WavePacket");
            var extra = LasCloudData.Bytes(data, "ExtraBytes");
            int extraPerPoint = info.ExtraBytesPerPoint;
            ///A point without LAS data is written with the cloud's color, in the same range as the file's colors
            ///Points from another cloud (after merging) have no LAS data here, so they are written with the cloud's own color,
            ///in the same range (0-255 or 0-65,535) as the file's other colors
            bool colors16 = red != null && (red.Any(v => (ushort)v > 255) || green.Any(v => (ushort)v > 255) || blue.Any(v => (ushort)v > 255));
            var cloudColors = cloud.ContainsColors && red != null && indexes.Any(k => k < 0) ? cloud.GetColors() : null;
            bool extended = format >= 6;

            ///A .laz path is compressed and a .las path is not
            var writer = new laszip();
            Check(writer, writer.set_header(header), "set the header");
            Check(writer, writer.open_writer(path, path.EndsWith(".laz", StringComparison.OrdinalIgnoreCase)), "create " + path);
            try
            {
                ///LASzip has one point object: fill it in, write it, and fill it again for the next point
                var p = writer.point;
                var coordinates = new double[3];
                for (int i = 0; i < n; i++)
                {
                    coordinates[0] = locations[i].X; coordinates[1] = locations[i].Y; coordinates[2] = locations[i].Z;
                    Check(writer, writer.set_coordinates(coordinates), "set point " + i);
                    ///k is where this point's data is in the lists.  Points can be removed or reordered in Grasshopper, so this comes from each
                    ///point's ID (see LasCloudData.Get), not from its position in the cloud.
                    int k = indexes[i];
                    bool known = k >= 0;
                    p.intensity = known && intensity != null ? unchecked((ushort)intensity[k]) : (ushort)0;
                    byte ret = known && returnNumber != null ? returnNumber[k] : (byte)1;
                    byte rets = known && numberOfReturns != null ? numberOfReturns[k] : (byte)1;
                    byte cls = known && classification != null ? classification[k] : (byte)0;
                    byte cf = known && classFlags != null ? classFlags[k] : (byte)0;
                    byte sf = known && scanFlags != null ? scanFlags[k] : (byte)0;
                    short angle = known && scanAngle != null ? scanAngle[k] : (short)0;
                    ///Formats 6-10 have larger "extended" fields
                    if (extended)
                    {
                        p.extended_point_type = 1;
                        p.extended_return_number = ret;
                        p.extended_number_of_returns = rets;
                        p.extended_classification = cls;
                        p.extended_classification_flags = cf;
                        p.extended_scanner_channel = (byte)((sf >> 2) & 3);
                        p.extended_scan_angle = angle;
                        ///The older fields are kept in step, as LASzip does when it reads these formats
                        p.return_number = (byte)Math.Min((int)ret, 7);
                        p.number_of_returns = (byte)Math.Min((int)rets, 7);
                        p.classification = (byte)(cls < 32 ? cls : 0);
                        p.scan_angle_rank = (sbyte)Math.Max(-90, Math.Min(90, (int)Math.Round(angle * 0.006)));
                    }
                    else
                    {
                        p.return_number = ret;
                        p.number_of_returns = rets;
                        p.classification = cls;
                        p.scan_angle_rank = (sbyte)angle;
                    }
                    ///Unpack the flag bits: "& 1" keeps only the lowest bit, and ">> 1" moves the next bit down first
                    p.synthetic_flag = (byte)(cf & 1);
                    p.keypoint_flag = (byte)((cf >> 1) & 1);
                    p.withheld_flag = (byte)((cf >> 2) & 1);
                    p.scan_direction_flag = (byte)(sf & 1);
                    p.edge_of_flight_line = (byte)((sf >> 1) & 1);
                    p.user_data = known && userData != null ? userData[k] : (byte)0;
                    p.point_source_ID = known && pointSourceId != null ? unchecked((ushort)pointSourceId[k]) : (ushort)0;
                    p.gps_time = known && gpsTime != null ? gpsTime[k] : 0;
                    if (red != null)
                    {
                        if (known) { p.rgb[0] = unchecked((ushort)red[k]); p.rgb[1] = unchecked((ushort)green[k]); p.rgb[2] = unchecked((ushort)blue[k]); }
                        else
                        {
                            var c = cloudColors != null ? cloudColors[i] : System.Drawing.Color.Black;
                            int scale = colors16 ? 257 : 1;
                            p.rgb[0] = (ushort)(c.R * scale); p.rgb[1] = (ushort)(c.G * scale); p.rgb[2] = (ushort)(c.B * scale);
                        }
                    }
                    if (nir != null) p.rgb[3] = known ? unchecked((ushort)nir[k]) : (ushort)0;
                    if (wave != null) { if (known) Array.Copy(wave, (long)k * 29, p.wave_packet, 0, 29); else Array.Clear(p.wave_packet, 0, 29); }
                    if (extra != null && extraPerPoint > 0 && p.extra_bytes != null)
                    {
                        if (known) Array.Copy(extra, (long)k * extraPerPoint, p.extra_bytes, 0, extraPerPoint);
                        else Array.Clear(p.extra_bytes, 0, extraPerPoint);
                    }
                    Check(writer, writer.write_point(), "write point " + i);
                    ///The inventory counts the points and tracks the extents, so the header is right when the file is closed
                    Check(writer, writer.update_inventory(), "count point " + i);
                }
            }
            finally
            {
                ///Step 4: closing writes the final counts and extents into the header
                writer.close_writer();
            }
        }

        ///LASzip answers 0 when all is well; anything else becomes an error with LASzip's own message
        private static void Check(laszip zip, int code, string what)
        {
            if (code != 0) throw new InvalidOperationException("Could not " + what + ": " + zip.get_error());
        }
    }
}
