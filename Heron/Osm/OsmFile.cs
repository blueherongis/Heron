// Reads an OpenStreetMap (.osm) file into memory, for Import OSM and Import OSM Lite.
//
// An .osm file is a text file (XML) with three kinds of things in it:
// - node: a point, with a latitude and a longitude.  In this code: a Point.
// - way: a line, given as a list of the ids of its points.  An area is a way that ends where it starts.  In this code: a Way.
// - relation: a group of points, ways and other groups, such as a lake with islands or a bus route.  In this code: a Group.
// Each can have tags, such as building=yes and height=12.  Most points have none: they are only the corners of ways.
//
// The file is read once, from top to bottom.  Nothing is looked up until all of it is in memory, so it doesn't matter whether the
// points come before or after the ways that use them.
//
// This doesn't use the OsmSharp library, because that skips the file's bounds and the server's remarks (the old Import OSM had to
// read the file again for the bounds), and one damaged line stops it.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;

namespace Heron.Osm
{
    internal enum OsmKind { Point, Way, Group }

    /// <summary>One point, way or group in the file.</summary>
    internal sealed class OsmFeature
    {
        private static readonly List<KeyValuePair<string, string>> NoTags = new List<KeyValuePair<string, string>>();

        public OsmKind Kind;
        public long Id;

        /// <summary>The tags, in the order of the file.</summary>
        public List<KeyValuePair<string, string>> Tags = NoTags;

        /// <summary>For a point: its number in OsmFile.Lon and Lat, or -1 if its position can't be read.</summary>
        public int Place = -1;

        /// <summary>For a way: the ids of its points.</summary>
        public List<long> PointIds;

        /// <summary>For a group: its members.</summary>
        public List<OsmMember> Members;

        /// <summary>The value of a tag, or null if the feature doesn't have it.</summary>
        public string Tag(string key)
        {
            foreach (var t in Tags) if (t.Key == key) return t.Value;
            return null;
        }

        /// <summary>True if the feature has the tag with any value but "no", so building=no is not a building.</summary>
        public bool Is(string key)
        {
            string value = Tag(key);
            return value != null && value != "no";
        }

        public void AddTag(string key, string value)
        {
            if (ReferenceEquals(Tags, NoTags)) Tags = new List<KeyValuePair<string, string>>();
            Tags.Add(new KeyValuePair<string, string>(key, value));
        }

        /// <summary>The name used in messages, in OpenStreetMap's own words, so it can be looked up on openstreetmap.org.</summary>
        public override string ToString() => (Kind == OsmKind.Point ? "node " : Kind == OsmKind.Way ? "way " : "relation ") + Id.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A member of a group.  The role says what it is for, such as "outer" or "inner" for a region.</summary>
    internal struct OsmMember
    {
        public OsmKind Kind;
        public long Id;
        public string Role;
    }

    internal sealed class OsmFile
    {
        /// <summary>Everything in the file, in its order.</summary>
        public readonly List<OsmFeature> Features = new List<OsmFeature>();

        /// <summary>The longitude and latitude of every point.  Points at exactly the same place share one number.</summary>
        public readonly List<double> Lon = new List<double>(), Lat = new List<double>();

        /// <summary>The area the file says it covers, or null: minlon, minlat, maxlon, maxlat.</summary>
        public double[] Bounds;

        /// <summary>What the server wrote into the file, for example that it ran out of time.  Null if nothing.</summary>
        public string Remark;

        /// <summary>What is wrong with the file as a whole, although part of it could be read.  Null if nothing.</summary>
        public string Problem;

        private readonly Dictionary<long, OsmFeature>[] _byId = { new Dictionary<long, OsmFeature>(), new Dictionary<long, OsmFeature>(), new Dictionary<long, OsmFeature>() };
        private readonly Dictionary<(double, double), int> _places = new Dictionary<(double, double), int>();

        /// <summary>Finds a point, way or group by its id, or gives null if the file doesn't have it.</summary>
        public OsmFeature Find(OsmKind kind, long id) => _byId[(int)kind].TryGetValue(id, out var found) ? found : null;

        /// <summary>Reads the file.  Throws an InvalidOperationException with a message for the user if there is nothing usable in it.</summary>
        public static OsmFile Read(string path)
        {
            var file = new OsmFile();
            var settings = new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true, IgnoreProcessingInstructions = true, DtdProcessing = DtdProcessing.Ignore };
            bool isOsm = false;
            try
            {
                using (var xml = XmlReader.Create(path, settings))
                {
                    OsmFeature current = null;   // the point, way or group the lines being read belong to
                    while (xml.Read())
                    {
                        if (xml.NodeType == XmlNodeType.EndElement)
                        {
                            if (xml.Name == "node" || xml.Name == "way" || xml.Name == "relation") current = file.Add(current);
                            continue;
                        }
                        if (xml.NodeType != XmlNodeType.Element) continue;
                        switch (xml.Name)
                        {
                            case "osm": isOsm = true; break;
                            case "bounds": file.ReadBounds(xml); break;
                            case "remark": file.Remark = xml.ReadString().Trim(); break;
                            case "node":
                            case "way":
                            case "relation":
                                bool empty = xml.IsEmptyElement;   // <node ... /> has nothing inside it, so no end follows
                                current = file.Start(xml);
                                if (empty) current = file.Add(current);
                                break;
                            case "tag" when current != null:
                                string key = xml.GetAttribute("k"), value = xml.GetAttribute("v");
                                if (key != null && value != null) current.AddTag(key, value);
                                break;
                            case "nd" when current?.PointIds != null:
                                // A line without a readable id still counts, as a point that is missing
                                current.PointIds.Add(Id(xml.GetAttribute("ref")) ?? long.MinValue);
                                break;
                            case "member" when current?.Members != null:
                                file.ReadMember(xml, current);
                                break;
                        }
                    }
                }
            }
            catch (XmlException ex)
            {
                if (!isOsm) throw new InvalidOperationException("This is not an .osm file in XML format.  If it came from an Overpass query, the query needs [out:xml].");
                file.Problem = "The file is damaged or incomplete at line " + ex.LineNumber.ToString(CultureInfo.InvariantCulture) + ".  Only what comes before that was imported.";
            }
            if (!isOsm) throw new InvalidOperationException("This is not an .osm file: it has no 'osm' element.");
            if (file.Lon.Count == 0 && file.Features.Exists(f => f.Kind == OsmKind.Way))
                file.Problem = "The file has lines and areas but not the points they are made of, so they can't be drawn.  If it came from an Overpass query, end the query with (._;>;); out;";
            return file;
        }

        /// <summary>Starts a point, way or group.  Gives null for one that was deleted or has no id, so what is inside it is passed over.</summary>
        private OsmFeature Start(XmlReader xml)
        {
            long? id = Id(xml.GetAttribute("id"));
            if (id == null || xml.GetAttribute("visible") == "false" || xml.GetAttribute("action") == "delete") return null;
            var feature = new OsmFeature { Id = id.Value };
            if (xml.Name == "way") { feature.Kind = OsmKind.Way; feature.PointIds = new List<long>(); }
            else if (xml.Name == "relation") { feature.Kind = OsmKind.Group; feature.Members = new List<OsmMember>(); }
            else if (OsmText.Number(xml.GetAttribute("lat"), out double lat) && OsmText.Number(xml.GetAttribute("lon"), out double lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180)
            {
                if (!_places.TryGetValue((lon, lat), out feature.Place))
                {
                    feature.Place = Lon.Count;
                    Lon.Add(lon); Lat.Add(lat);
                    _places.Add((lon, lat), feature.Place);
                }
            }
            return feature;
        }

        /// <summary>Keeps a finished feature.  Some queries give the same one twice; the first is kept.  Always gives null, to start the next.</summary>
        private OsmFeature Add(OsmFeature feature)
        {
            if (feature != null && _byId[(int)feature.Kind].TryAdd(feature.Id, feature)) Features.Add(feature);
            return null;
        }

        private void ReadMember(XmlReader xml, OsmFeature group)
        {
            string type = xml.GetAttribute("type");
            long? id = Id(xml.GetAttribute("ref"));
            if (id == null) return;
            group.Members.Add(new OsmMember
            {
                Kind = type == "node" ? OsmKind.Point : type == "way" ? OsmKind.Way : OsmKind.Group,
                Id = id.Value,
                Role = (xml.GetAttribute("role") ?? "").Trim()
            });
        }

        private void ReadBounds(XmlReader xml)
        {
            if (OsmText.Number(xml.GetAttribute("minlon"), out double west) && OsmText.Number(xml.GetAttribute("minlat"), out double south) &&
                OsmText.Number(xml.GetAttribute("maxlon"), out double east) && OsmText.Number(xml.GetAttribute("maxlat"), out double north))
                Bounds = new[] { west, south, east, north };
        }

        private static long? Id(string text) => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id) ? id : (long?)null;
    }
}
