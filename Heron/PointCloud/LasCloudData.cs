///This file holds the pieces that carry LAS data in and out of a Rhino point cloud:
///  LasPointBuffer  gathers points while a file is read, then makes the Rhino point cloud (Import LAZ).
///  LasFormat       says which fields each LAS point format has, and names the classes.
///  LasFileInfo     the file-wide details (version, format, scale, offset, VLRs) and how they are saved in the cloud.
///  LasCloudData    reads the LAS data back out of a cloud (Export LAZ, Color Point Cloud), including the point IDs.
///  LasText         small helpers for the text fields and the SRS in LAS headers.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using LASzip.Net;
using Rhino.Collections;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>
    /// The points of a LAS or LAZ file and everything stored with them, gathered while reading.  It becomes a Rhino point cloud
    /// whose user dictionary keeps the rest of the LAS data, so that Export LAZ can write the points back out without losing any.
    /// </summary>
    ///Each field is its own list, with one entry per point, rather than one list of point objects: lists of plain numbers use
    ///much less memory for millions of points, and they can be saved in the cloud's user dictionary as they are.
    ///"internal" means only Heron's own code can use this class.
    internal sealed class LasPointBuffer
    {
        public readonly List<Point3d> Points = new List<Point3d>();
        public readonly List<ushort> Intensity = new List<ushort>();
        public readonly List<byte> ReturnNumber = new List<byte>();
        public readonly List<byte> NumberOfReturns = new List<byte>();
        public readonly List<byte> Classification = new List<byte>();
        ///Flags are packed into the bits of one byte each.  ClassificationFlags: bit 0 synthetic, bit 1 key-point, bit 2 withheld, bit 3 overlap.
        ///ScanFlags: bit 0 scan direction, bit 1 edge of flight line, bits 2-3 scanner channel.
        public readonly List<byte> ClassificationFlags = new List<byte>();
        public readonly List<byte> ScanFlags = new List<byte>();
        public readonly List<short> ScanAngle = new List<short>();
        public readonly List<byte> UserData = new List<byte>();
        public readonly List<ushort> PointSourceId = new List<ushort>();
        public readonly List<double> GpsTime = new List<double>();
        public readonly List<ushort> Red = new List<ushort>();
        public readonly List<ushort> Green = new List<ushort>();
        public readonly List<ushort> Blue = new List<ushort>();
        public readonly List<ushort> Nir = new List<ushort>();
        ///29 bytes per point, only in the waveform formats
        public readonly List<byte> WavePacket = new List<byte>();
        ///The file's extra bytes per point, one after another
        public readonly List<byte> ExtraBytes = new List<byte>();

        /// <summary>False to keep only what the point cloud itself shows: locations, intensity, classification and colors.</summary>
        public readonly bool Full;

        ///full is the Keep LAS Data input
        public LasPointBuffer(bool full) { Full = full; }

        ///"=>" makes a short property: Count always gives the number of points so far
        public int Count => Points.Count;

        /// <summary>Adds the reader's current point.  format is the file's point data format.</summary>
        public void Add(laszip_point p, Point3d location, int format)
        {
            ///Formats 6-10 (LAS 1.4) keep some fields in larger "extended" versions, such as classes up to 255 instead of 31
            bool extended = format >= 6;
            Points.Add(location);
            Intensity.Add(p.intensity);
            Classification.Add(extended ? p.extended_classification : p.classification);
            if (LasFormat.HasRgb(format)) { Red.Add(p.rgb[0]); Green.Add(p.rgb[1]); Blue.Add(p.rgb[2]); }
            ///The rest is only needed to write the file back out, so it is skipped unless Keep LAS Data is on
            if (!Full) return;
            ReturnNumber.Add(extended ? p.extended_return_number : p.return_number);
            NumberOfReturns.Add(extended ? p.extended_number_of_returns : p.number_of_returns);
            ///"a ? b : c" means b if a is true, otherwise c.  "<<" shifts bits to the left, and "|" combines them, so the three
            ///separate flags of the older formats end up in bits 0, 1 and 2 of one byte, the same as in the newer formats.
            ClassificationFlags.Add(extended
                ? p.extended_classification_flags
                : (byte)(p.synthetic_flag | (p.keypoint_flag << 1) | (p.withheld_flag << 2)));
            ScanFlags.Add((byte)(p.scan_direction_flag | (p.edge_of_flight_line << 1) | ((extended ? p.extended_scanner_channel : 0) << 2)));
            ScanAngle.Add(extended ? p.extended_scan_angle : p.scan_angle_rank);
            UserData.Add(p.user_data);
            PointSourceId.Add(p.point_source_ID);
            if (LasFormat.HasGpsTime(format)) GpsTime.Add(p.gps_time);
            if (LasFormat.HasNir(format)) Nir.Add(p.rgb[3]);
            if (LasFormat.HasWaveform(format)) WavePacket.AddRange(p.wave_packet);
            if (p.num_extra_bytes > 0 && p.extra_bytes != null) ExtraBytes.AddRange(p.extra_bytes);
        }

        /// <summary>Adds one point of another buffer, with everything kept for it.</summary>
        ///Used by Import LAZ, which first reads a whole block, reprojects it, and then keeps the points inside the boundary one by one
        public void AddFrom(LasPointBuffer other, int i)
        {
            Points.Add(other.Points[i]);
            Intensity.Add(other.Intensity[i]);
            Classification.Add(other.Classification[i]);
            if (other.Red.Count > i) { Red.Add(other.Red[i]); Green.Add(other.Green[i]); Blue.Add(other.Blue[i]); }
            if (!Full || !other.Full) return;
            ReturnNumber.Add(other.ReturnNumber[i]);
            NumberOfReturns.Add(other.NumberOfReturns[i]);
            ClassificationFlags.Add(other.ClassificationFlags[i]);
            ScanFlags.Add(other.ScanFlags[i]);
            ScanAngle.Add(other.ScanAngle[i]);
            UserData.Add(other.UserData[i]);
            PointSourceId.Add(other.PointSourceId[i]);
            if (other.GpsTime.Count > i) GpsTime.Add(other.GpsTime[i]);
            if (other.Nir.Count > i) Nir.Add(other.Nir[i]);
            if (other.WavePacket.Count > 0) for (int k = 0; k < 29; k++) WavePacket.Add(other.WavePacket[i * 29 + k]);
            if (other.ExtraBytes.Count > 0)
            {
                int size = other.ExtraBytes.Count / other.Count;
                for (int k = 0; k < size; k++) ExtraBytes.Add(other.ExtraBytes[i * size + k]);
            }
        }

        /// <summary>
        /// Joins many buffers into one, in order.  Each list is made its full size first (rather than growing, and being copied,
        /// again and again as points are added), and each part is let go as soon as it is copied, so that with tens of millions of
        /// points no more memory is used than needed.
        /// </summary>
        ///Used by Import 3DEP Point Cloud, which reads one buffer per node of the dataset
        public static LasPointBuffer Join(LasPointBuffer[] parts, bool full)
        {
            var all = new LasPointBuffer(full);
            ///"Func<...>" is a small function passed as a value: here, which of a buffer's lists to add up
            int Total(Func<LasPointBuffer, int> count) { int t = 0; foreach (var p in parts) if (p != null) t += count(p); return t; }
            all.Points.Capacity = Total(p => p.Points.Count);
            all.Intensity.Capacity = Total(p => p.Intensity.Count);
            all.Classification.Capacity = Total(p => p.Classification.Count);
            all.Red.Capacity = Total(p => p.Red.Count);
            all.Green.Capacity = Total(p => p.Green.Count);
            all.Blue.Capacity = Total(p => p.Blue.Count);
            all.ReturnNumber.Capacity = Total(p => p.ReturnNumber.Count);
            all.NumberOfReturns.Capacity = Total(p => p.NumberOfReturns.Count);
            all.ClassificationFlags.Capacity = Total(p => p.ClassificationFlags.Count);
            all.ScanFlags.Capacity = Total(p => p.ScanFlags.Count);
            all.ScanAngle.Capacity = Total(p => p.ScanAngle.Count);
            all.UserData.Capacity = Total(p => p.UserData.Count);
            all.PointSourceId.Capacity = Total(p => p.PointSourceId.Count);
            all.GpsTime.Capacity = Total(p => p.GpsTime.Count);
            all.Nir.Capacity = Total(p => p.Nir.Count);
            all.WavePacket.Capacity = Total(p => p.WavePacket.Count);
            all.ExtraBytes.Capacity = Total(p => p.ExtraBytes.Count);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == null) continue;
                all.AddRange(parts[i]);
                parts[i] = null; // let go of the part, so its memory can be used again
            }
            return all;
        }

        /// <summary>Adds all of another buffer's points to the end of this one.</summary>
        ///Used to put the blocks read by different threads back together in file order
        public void AddRange(LasPointBuffer other)
        {
            Points.AddRange(other.Points);
            Intensity.AddRange(other.Intensity);
            ReturnNumber.AddRange(other.ReturnNumber);
            NumberOfReturns.AddRange(other.NumberOfReturns);
            Classification.AddRange(other.Classification);
            ClassificationFlags.AddRange(other.ClassificationFlags);
            ScanFlags.AddRange(other.ScanFlags);
            ScanAngle.AddRange(other.ScanAngle);
            UserData.AddRange(other.UserData);
            PointSourceId.AddRange(other.PointSourceId);
            GpsTime.AddRange(other.GpsTime);
            Red.AddRange(other.Red);
            Green.AddRange(other.Green);
            Blue.AddRange(other.Blue);
            Nir.AddRange(other.Nir);
            WavePacket.AddRange(other.WavePacket);
            ExtraBytes.AddRange(other.ExtraBytes);
        }

        /// <summary>
        /// Makes the Rhino point cloud with colors.  Without <see cref="Full"/>, each point's value is its intensity.  With it, each point's
        /// value is its ID (see <see cref="LasCloudData.MakeId"/>) and the LAS data is kept in the user dictionary under <see cref="LasCloudData.Key"/>.
        /// </summary>
        ///Steps: 1. the point values (intensity or IDs), 2. the colors, 3. the Rhino point cloud, 4. the LAS data in its user dictionary
        public PointCloud ToPointCloud(LasFileInfo file, bool colorsAre16Bit)
        {
            var cloud = new PointCloud();
            ///The points go into Rhino in pieces of about a million, each made in the same few small arrays.  Making arrays for all
            ///points at once (locations, normals, colors and values) would take gigabytes for tens of millions of points, and .NET
            ///would keep stopping every thread, Rhino's included, to find that much memory.
            const int pieceSize = 1 << 20;
            int count = Count;
            bool hasColors = Red.Count == count;
            ///Spans read the lists' numbers directly, without copying them
            var points = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Points);
            var intensity = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Intensity);
            var red = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Red);
            var green = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Green);
            var blue = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Blue);
            ///LAS colors go from 0 to 65,535, and shifting right by 8 bits divides by 256 to get Rhino's 0 to 255.  Many files hold
            ///0 to 255 already, so colorsAre16Bit says whether to divide.
            int shift = colorsAre16Bit ? 8 : 0;
            ///Making a Color is slow in Rhino for Mac, so each distinct color is only made once
            var made = new Dictionary<int, Color>();
            int lastArgb = 0;
            var lastColor = Color.FromArgb(0);
            ///With Keep LAS Data, each point's value is its ID (see LasCloudData.MakeId); the tag is the same for all pieces
            int tag = LasCloudData.NewTag();
            Point3d[] piecePoints = null; Vector3d[] pieceNormals = null; Color[] pieceColors = null; double[] pieceValues = null;
            for (int start = 0; start < count; start += pieceSize)
            {
                int n = Math.Min(pieceSize, count - start);
                ///New arrays for the first piece, and for a last piece that is shorter (Rhino adds every item of the arrays it is given)
                if (piecePoints == null || piecePoints.Length != n)
                {
                    piecePoints = new Point3d[n]; pieceNormals = new Vector3d[n]; pieceColors = new Color[n]; pieceValues = new double[n];
                }
                ///Step 1: the locations and point values (intensity, or IDs with Keep LAS Data)
                points.Slice(start, n).CopyTo(piecePoints);
                if (Full) for (int i = 0; i < n; i++) pieceValues[i] = LasCloudData.MakeId(tag, start + i);
                else for (int i = 0; i < n; i++) pieceValues[i] = intensity[start + i];
                ///Step 2: the colors
                if (hasColors)
                    for (int i = 0; i < n; i++)
                    {
                        int k = start + i;
                        ///The color as one number: alpha (fully opaque), red, green and blue, 8 bits each.  It's quicker to compare than a Color.
                        int argb = unchecked((int)0xFF000000) | (Math.Min(255, red[k] >> shift) << 16) | (Math.Min(255, green[k] >> shift) << 8) | Math.Min(255, blue[k] >> shift);
                        ///Neighboring points often share a color, so the last color is reused straight away; otherwise it is looked up, or made once
                        if (argb != lastArgb && !made.TryGetValue(argb, out lastColor)) made[argb] = lastColor = Color.FromArgb(argb);
                        lastArgb = argb;
                        pieceColors[i] = lastColor;
                    }
                ///Step 3: the piece into the point cloud, in one call, which is far faster than adding points one at a time.  Rhino
                ///wants normals too, so empty ones are given and removed at the end.
                cloud.AddRange(piecePoints, pieceNormals, pieceColors, pieceValues);
            }
            cloud.ClearNormals();
            if (!hasColors) cloud.ClearColors();
            ///Step 4: the file's details always go in the user dictionary, under "HeronLAS"; each point's LAS data only with Keep LAS Data.
            ///Rhino keeps a user dictionary with the cloud when it is copied, saved in a .3dm file, or passed between components.
            var data = file.ToDictionary();
            cloud.UserDictionary.Set(LasCloudData.Key, data);
            if (!Full) return cloud;
            data.Set("PointCount", Count);
            ///The tag lets Export LAZ and Color Point Cloud tell this cloud's point IDs from another cloud's
            data.Set("IdTag", tag);
            data.Set("Intensity", AsShorts(Intensity));
            data.Set("ReturnNumber", ReturnNumber);
            data.Set("NumberOfReturns", NumberOfReturns);
            data.Set("Classification", Classification);
            data.Set("ClassificationFlags", ClassificationFlags);
            data.Set("ScanFlags", ScanFlags);
            data.Set("ScanAngle", ScanAngle);
            data.Set("UserData", UserData);
            data.Set("PointSourceId", AsShorts(PointSourceId));
            if (GpsTime.Count == Count) data.Set("GpsTime", GpsTime);
            if (Red.Count == Count)
            {
                data.Set("Red", AsShorts(Red));
                data.Set("Green", AsShorts(Green));
                data.Set("Blue", AsShorts(Blue));
            }
            if (Nir.Count == Count) data.Set("Nir", AsShorts(Nir));
            if (WavePacket.Count > 0) data.Set("WavePacket", WavePacket);
            if (ExtraBytes.Count > 0) data.Set("ExtraBytes", ExtraBytes);
            return cloud;
        }

        /// <summary>The dictionary has no unsigned 16-bit lists, so these are kept as signed values with the same bits.</summary>
        ///"unchecked" lets 40,000 (too big for a short) be stored as the short with the same bits, -25,536; reading it back as a
        ///ushort gives 40,000 again
        private static short[] AsShorts(List<ushort> values)
        {
            var result = new short[values.Count];
            for (int i = 0; i < result.Length; i++) result[i] = unchecked((short)values[i]);
            return result;
        }
    }

    /// <summary>What the point data formats of LAS 1.0 to 1.4 hold.</summary>
    ///"static" means this class only holds functions; it is never made into an object
    internal static class LasFormat
    {
        public static bool HasGpsTime(int format) => format == 1 || format >= 3;
        public static bool HasRgb(int format) => format == 2 || format == 3 || format == 5 || format == 7 || format == 8 || format == 10;
        public static bool HasNir(int format) => format == 8 || format == 10;
        public static bool HasWaveform(int format) => format == 4 || format == 5 || format == 9 || format == 10;

        /// <summary>The ASPRS meaning of a classification.  Formats 0-5 hold 0-31 and formats 6-10 hold 0-255.</summary>
        ///The names come from the ASPRS LAS 1.4 specification
        public static string ClassName(int classification, int format)
        {
            switch (classification)
            {
                case 0: return "Created, Never Classified";
                case 1: return "Unclassified";
                case 2: return "Ground";
                case 3: return "Low Vegetation";
                case 4: return "Medium Vegetation";
                case 5: return "High Vegetation";
                case 6: return "Building";
                case 7: return "Low Point (Noise)";
                case 8: return format >= 6 ? "Reserved" : "Model Key-Point (Mass Point)";
                case 9: return "Water";
                case 10: return format >= 6 ? "Rail" : "Reserved";
                case 11: return format >= 6 ? "Road Surface" : "Reserved";
                case 12: return format >= 6 ? "Reserved" : "Overlap Points";
                case 13: return format >= 6 ? "Wire - Guard (Shield)" : "Reserved";
                case 14: return format >= 6 ? "Wire - Conductor (Phase)" : "Reserved";
                case 15: return format >= 6 ? "Transmission Tower" : "Reserved";
                case 16: return format >= 6 ? "Wire-Structure Connector (Insulator)" : "Reserved";
                case 17: return format >= 6 ? "Bridge Deck" : "Reserved";
                case 18: return format >= 6 ? "High Noise" : "Reserved";
                default:
                    if (format < 6) return classification <= 31 ? "Reserved" : "Not an ASPRS class";
                    return classification <= 63 ? "Reserved" : "User Definable";
            }
        }
    }

    /// <summary>The parts of a LAS header that a point cloud needs to be written back out the same way.</summary>
    ///Kept in each cloud's user dictionary, so Export LAZ can write a file with the same version, point format, scale, offset and VLRs
    internal sealed class LasFileInfo
    {
        public string Source = "";
        public byte VersionMajor = 1, VersionMinor = 2;
        public int PointFormat;
        public int RecordLength;
        public ushort GlobalEncoding;
        public ushort FileSourceId;
        public string SystemIdentifier = "";
        public Point3d Scale = new Point3d(0.01, 0.01, 0.01);
        public Point3d Offset = Point3d.Origin;
        public int ExtraBytesPerPoint;
        public List<laszip_vlr> Vlrs = new List<laszip_vlr>();

        /// <summary>The details of the file a reader has open.</summary>
        public static LasFileInfo FromReader(laszip reader, string source)
        {
            var h = reader.header;
            var info = new LasFileInfo
            {
                Source = source,
                VersionMajor = h.version_major,
                VersionMinor = h.version_minor,
                PointFormat = h.point_data_format,
                RecordLength = h.point_data_record_length,
                GlobalEncoding = h.global_encoding,
                FileSourceId = h.file_source_ID,
                SystemIdentifier = LasText.Clean(h.system_identifier),
                Scale = new Point3d(h.x_scale_factor, h.y_scale_factor, h.z_scale_factor),
                Offset = new Point3d(h.x_offset, h.y_offset, h.z_offset),
                ExtraBytesPerPoint = reader.point.num_extra_bytes
            };
            if (h.vlrs != null) info.Vlrs.AddRange(h.vlrs);
            ///Extended VLRs (LAS 1.4) are kept as VLRs, as Las2Las Clip does
            if (reader.evlrs != null)
            {
                foreach (var evlr in reader.evlrs)
                {
                    if (evlr.record_length_after_header > ushort.MaxValue) continue;
                    var vlr = new laszip_vlr { record_id = evlr.record_id, record_length_after_header = (ushort)evlr.record_length_after_header, data = evlr.data };
                    Array.Copy(evlr.user_id, vlr.user_id, Math.Min(evlr.user_id.Length, vlr.user_id.Length));
                    Array.Copy(evlr.description, vlr.description, Math.Min(evlr.description.Length, vlr.description.Length));
                    info.Vlrs.Add(vlr);
                }
            }
            return info;
        }

        /// <summary>
        /// The details as a Rhino ArchivableDictionary, which is what a user dictionary holds.  It only stores simple types (numbers, text,
        /// points, lists and other dictionaries), so each VLR becomes its own small dictionary, named 000, 001 and so on to keep their order.
        /// </summary>
        public ArchivableDictionary ToDictionary()
        {
            var d = new ArchivableDictionary();
            d.Set("Source", Source);
            d.Set("Version", VersionMajor + "." + VersionMinor);
            d.Set("PointFormat", PointFormat);
            d.Set("PointRecordLength", RecordLength);
            d.Set("GlobalEncoding", (int)GlobalEncoding);
            d.Set("FileSourceId", (int)FileSourceId);
            d.Set("SystemIdentifier", SystemIdentifier);
            d.Set("Scale", Scale);
            d.Set("Offset", Offset);
            d.Set("ExtraBytesPerPoint", ExtraBytesPerPoint);
            d.Set("SRS", LasText.Srs(Vlrs));
            var vlrs = new ArchivableDictionary();
            for (int i = 0; i < Vlrs.Count; i++)
            {
                var v = Vlrs[i];
                var vd = new ArchivableDictionary();
                vd.Set("UserId", LasText.Clean(v.user_id));
                vd.Set("RecordId", (int)v.record_id);
                vd.Set("Description", LasText.Clean(v.description));
                vd.Set("Data", v.data ?? new byte[0]);
                vlrs.Set(i.ToString("D3"), vd);
            }
            d.Set("VLRs", vlrs);
            return d;
        }

        /// <summary>The details back from a cloud's user dictionary, for Export LAZ.</summary>
        public static LasFileInfo FromDictionary(ArchivableDictionary d)
        {
            var version = (d.GetString("Version", "1.2") ?? "1.2").Split('.');
            var info = new LasFileInfo
            {
                Source = d.GetString("Source", ""),
                VersionMajor = byte.Parse(version[0]),
                VersionMinor = byte.Parse(version.Length > 1 ? version[1] : "2"),
                PointFormat = d.GetInteger("PointFormat", 0),
                RecordLength = d.GetInteger("PointRecordLength", 0),
                GlobalEncoding = (ushort)d.GetInteger("GlobalEncoding", 0),
                FileSourceId = (ushort)d.GetInteger("FileSourceId", 0),
                SystemIdentifier = d.GetString("SystemIdentifier", ""),
                Scale = d.GetPoint3d("Scale", new Point3d(0.01, 0.01, 0.01)),
                Offset = d.GetPoint3d("Offset", Point3d.Origin),
                ExtraBytesPerPoint = d.GetInteger("ExtraBytesPerPoint", 0)
            };
            if (d.TryGetValue("VLRs", out object vlrsObject) && vlrsObject is ArchivableDictionary vlrs)
            {
                foreach (var key in vlrs.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!(vlrs[key] is ArchivableDictionary vd)) continue;
                    var data = LasCloudData.Bytes(vd, "Data") ?? new byte[0];
                    var vlr = new laszip_vlr { record_id = (ushort)vd.GetInteger("RecordId", 0), record_length_after_header = (ushort)data.Length, data = data };
                    LasText.Fill(vlr.user_id, vd.GetString("UserId", ""));
                    LasText.Fill(vlr.description, vd.GetString("Description", ""));
                    info.Vlrs.Add(vlr);
                }
            }
            return info;
        }
    }

    /// <summary>Reads the LAS data that Import LAZ keeps in a point cloud's user dictionary.</summary>
    ///The user dictionary holds:
    ///  always:              Source, Version, PointFormat, PointRecordLength, GlobalEncoding, FileSourceId, SystemIdentifier, Scale, Offset,
    ///                       ExtraBytesPerPoint, SRS and VLRs
    ///  with Keep LAS Data:  PointCount, IdTag, and one list per field (Intensity, Classification, GpsTime, Red, ...) with one entry per point
    ///  Import LAZ only:     Placement, FileSRS, HeronSRS and ToModelExact, to undo the placement in the model when exporting
    internal static class LasCloudData
    {
        ///The name the data is kept under in each cloud's user dictionary
        public const string Key = "HeronLAS";

        /// <summary>
        /// Each point's value is its ID: a tag made for its cloud times 10^10, plus where its LAS data is in the cloud's arrays.  Rhino keeps
        /// point values with their points when points are removed, cropped or copied, so the IDs still find each point's data.  The tag
        /// shows which points came from a different cloud, such as after merging two clouds.  Doubles hold these whole numbers exactly.
        /// </summary>
        ///For example 850920 0000012345: tag 850920, data at position 12,345.  With 6 digits of tag and 10 of position, IDs stay below
        ///2^53, the largest whole number a double holds exactly.
        public const double IdScale = 1e10;
        public static int NewTag() => Random.Shared.Next(100000, 900000);
        public static double MakeId(int tag, int index) => tag * IdScale + index;

        /// <summary>True if the cloud keeps each point's LAS data, with IDs as its point values.</summary>
        public static bool HasPointData(PointCloud cloud) => GetFileData(cloud)?.ContainsKey("IdTag") == true;

        /// <summary>
        /// The LAS data of a point cloud and, for each point, where its data is in the arrays, or -1 for a point whose ID does not belong to
        /// this cloud.  Null if the cloud has no LAS data for its points.
        /// </summary>
        public static ArchivableDictionary Get(PointCloud cloud, out int[] indexes, out int missing)
        {
            indexes = null;
            missing = 0;
            var data = GetFileData(cloud);
            if (data == null || !data.ContainsKey("IdTag")) return null;
            ///Work out each point's position from its ID: take away this cloud's tag, and check what's left is a whole number in range
            int count = data.GetInteger("PointCount", 0);
            double tag = data.GetInteger("IdTag", 0) * IdScale;
            indexes = new int[cloud.Count];
            var values = cloud.ContainsPointValues ? cloud.GetPointValues() : null;
            for (int i = 0; i < indexes.Length; i++)
            {
                double k = values == null ? -1 : values[i] - tag;
                if (k >= 0 && k < count && k == Math.Floor(k)) indexes[i] = (int)k;
                else { indexes[i] = -1; missing++; }
            }
            return data;
        }

        /// <summary>Records that a cloud's points were reprojected from fileSrs to heronSrs and then placed in the model with toModel.</summary>
        /// <remarks>verticalDatum: the heights set in Set SRS that the file's heights were converted to, if the file named its own.</remarks>
        public static void SetPlacement(PointCloud cloud, string fileSrs, string heronSrs, Transform toModel, int verticalDatum = 0)
        {
            if (!(cloud.UserDictionary.TryGetValue(Key, out object value) && value is ArchivableDictionary data)) return;
            data.Set("Placement", "HeronSRS and EarthAnchorPoint");
            data.Set("FileSRS", fileSrs);
            data.Set("HeronSRS", heronSrs);
            ///The vertical datum the file's heights were converted to (see VerticalDatums.cs), so Export LAZ can convert them back
            if (verticalDatum != 0) data.Set("VerticalDatum", verticalDatum);
            ///The 16 numbers of the 4x4 transform, kept as doubles so the placement can be undone exactly
            data.Set("ToModelExact", new[] { toModel.M00, toModel.M01, toModel.M02, toModel.M03, toModel.M10, toModel.M11, toModel.M12, toModel.M13,
                toModel.M20, toModel.M21, toModel.M22, toModel.M23, toModel.M30, toModel.M31, toModel.M32, toModel.M33 });
        }

        /// <summary>The file details kept with a cloud, whether or not it has each point's LAS data.</summary>
        public static ArchivableDictionary GetFileData(PointCloud cloud) =>
            cloud != null && cloud.UserDictionary.TryGetValue(Key, out object value) ? value as ArchivableDictionary : null;

        /// <summary>The model transform recorded by <see cref="SetPlacement"/>, or false if the cloud was not placed.</summary>
        ///"Try" methods return true or false, and hand their results back through their out parameters
        public static bool TryGetPlacement(ArchivableDictionary data, out string fileSrs, out string heronSrs, out Transform toModel)
        {
            fileSrs = heronSrs = null;
            toModel = Transform.Identity;
            var m = data == null ? null : Doubles(data, "ToModelExact");
            if (m == null || m.Length != 16) return false;
            fileSrs = data.GetString("FileSRS", "");
            heronSrs = data.GetString("HeronSRS", "");
            toModel = new Transform
            {
                M00 = m[0], M01 = m[1], M02 = m[2], M03 = m[3], M10 = m[4], M11 = m[5], M12 = m[6], M13 = m[7],
                M20 = m[8], M21 = m[9], M22 = m[10], M23 = m[11], M30 = m[12], M31 = m[13], M32 = m[14], M33 = m[15]
            };
            return true;
        }

        ///Lists read back from a user dictionary may come back as arrays or as lists, depending on how they were stored,
        ///so these give an array either way, or null if the key is missing
        public static byte[] Bytes(ArchivableDictionary d, string key) => d.TryGetValue(key, out object v) ? AsArray<byte>(v) : null;
        public static short[] Shorts(ArchivableDictionary d, string key) => d.TryGetValue(key, out object v) ? AsArray<short>(v) : null;
        public static double[] Doubles(ArchivableDictionary d, string key) => d.TryGetValue(key, out object v) ? AsArray<double>(v) : null;

        private static T[] AsArray<T>(object value)
        {
            if (value is T[] array) return array;
            if (value is IEnumerable<T> items) return items.ToArray();
            return null;
        }
    }

    /// <summary>Helpers for the text fields and the SRS in LAS headers.</summary>
    internal static class LasText
    {
        /// <summary>Text from a fixed-length, zero-padded field.</summary>
        public static string Clean(byte[] bytes) => bytes == null ? "" : Encoding.ASCII.GetString(bytes).Split('\0')[0].Trim();

        /// <summary>Writes text into a fixed-length field, padded with zeros.  The field is filled in place, as LASzip's fields can't be replaced.</summary>
        public static void Fill(byte[] field, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text ?? "");
            for (int i = 0; i < field.Length; i++) field[i] = i < bytes.Length ? bytes[i] : (byte)0;
        }

        /// <summary>The OGC WKT coordinate system in the VLRs (record 2112), or an empty string.</summary>
        public static string Wkt(IEnumerable<laszip_vlr> vlrs)
        {
            var wkt = vlrs.FirstOrDefault(v => Clean(v.user_id) == "LASF_Projection" && v.record_id == 2112);
            return wkt?.data == null ? "" : Encoding.ASCII.GetString(wkt.data).TrimEnd('\0', ' ');
        }

        /// <summary>
        /// The file's coordinate system: the OGC WKT, or else "EPSG:" and the code in the GeoTIFF keys, or an empty string.
        /// </summary>
        public static string Srs(IEnumerable<laszip_vlr> vlrs)
        {
            string wkt = Wkt(vlrs);
            if (!string.IsNullOrEmpty(wkt)) return wkt;
            ///Older files keep the SRS as GeoTIFF keys: a list of numbers in groups of four (key id, location, count, value) after an 8-byte
            ///header whose last number is the count of keys.  Key 3072 is a projected SRS's EPSG code, and 2048 a geographic one's.
            var keys = vlrs.FirstOrDefault(v => Clean(v.user_id) == "LASF_Projection" && v.record_id == 34735);
            if (keys?.data == null || keys.data.Length < 8) return "";
            int count = BitConverter.ToUInt16(keys.data, 6);
            ushort projected = 0, geographic = 0;
            for (int k = 0; k < count && 8 + k * 8 + 8 <= keys.data.Length; k++)
            {
                int at = 8 + k * 8;
                ushort id = BitConverter.ToUInt16(keys.data, at), location = BitConverter.ToUInt16(keys.data, at + 2), value = BitConverter.ToUInt16(keys.data, at + 6);
                if (location != 0 || value == 0 || value == 32767) continue;
                if (id == 3072) projected = value;
                if (id == 2048) geographic = value;
            }
            ushort code = projected != 0 ? projected : geographic;
            return code == 0 ? "" : "EPSG:" + code;
        }

        /// <summary>A line describing a VLR: its name, its size, and its text if it is text.</summary>
        public static string Describe(laszip_vlr vlr, string kind)
        {
            string userId = Clean(vlr.user_id);
            string name = KnownName(userId, vlr.record_id) ?? Clean(vlr.description);
            int length = vlr.data?.Length ?? 0;
            string line = kind + ": " + userId + " " + vlr.record_id + (string.IsNullOrEmpty(name) ? "" : " (" + name + ")") + ", " + length.ToString("N0") + " bytes";
            if (length > 0 && IsText(vlr.data))
                line += ": " + Encoding.ASCII.GetString(vlr.data).TrimEnd('\0', ' ').Replace('\0', ' ');
            return line;
        }

        ///Names for the VLRs that the LAS specification and LASzip define, for the Info output
        private static string KnownName(string userId, ushort recordId)
        {
            if (userId == "LASF_Projection")
            {
                switch (recordId)
                {
                    case 34735: return "GeoTIFF GeoKeyDirectory";
                    case 34736: return "GeoTIFF GeoDoubleParams";
                    case 34737: return "GeoTIFF GeoAsciiParams";
                    case 2111: return "OGC Math Transform WKT";
                    case 2112: return "OGC Coordinate System WKT";
                }
            }
            if (userId == "LASF_Spec")
            {
                switch (recordId)
                {
                    case 0: return "Classification Lookup";
                    case 3: return "Text Area Description";
                    case 4: return "Extra Bytes";
                    case 7: return "Superseded";
                }
                if (recordId >= 100 && recordId <= 354) return "Waveform Packet Descriptor";
            }
            if (userId == "laszip encoded") return "LASzip compression";
            if (userId == "lasindex") return "LAStools spatial index";
            return null;
        }

        /// <summary>True if the bytes are printable text, apart from zero padding at the end.</summary>
        private static bool IsText(byte[] data)
        {
            int end = data.Length;
            while (end > 0 && data[end - 1] == 0) end--;
            if (end == 0) return false;
            for (int i = 0; i < end; i++)
            {
                byte b = data[i];
                if (b == 0) continue; // GeoTIFF ASCII parameters may hold zeros between values
                if (b < 32 && b != 9 && b != 10 && b != 13) return false;
                if (b > 126) return false;
            }
            return true;
        }
    }
}
