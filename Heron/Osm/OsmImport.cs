// Turns an .osm file into the output of Import OSM and Import OSM Lite.  Both components use this same code.  They only differ in
// where a latitude and longitude goes, which they pass in through OsmSettings.
//
// The output is a set of data trees with matching branches: Fields, Values and Feature Geometry have the same branches, and Buildings has
// those of the buildings and their parts.  OsmPrimaryFeatures.cs explains the numbers of the branches.
//
// Import does the work in this order:
// 1. Find the features to import: those with tags, of the primary features to keep, that pass the filters.
// 2. Collect the lines of each, and leave out those that don't touch the boundary.
// 3. Make points, curves, regions and buildings.
// 4. Put building parts on a branch under their building.
// A feature that can't be made is noted and passed over, and the rest goes on.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>The outputs.  All files of one run go into the same trees, each on branches of its own.</summary>
    internal sealed class OsmTrees
    {
        public readonly GH_Structure<GH_Curve> Extents = new GH_Structure<GH_Curve>();
        public readonly GH_Structure<GH_String> Fields = new GH_Structure<GH_String>(), Values = new GH_Structure<GH_String>();
        public readonly GH_Structure<IGH_GeometricGoo> Geometry = new GH_Structure<IGH_GeometricGoo>(), Buildings = new GH_Structure<IGH_GeometricGoo>();

        /// <summary>Takes a branch out again, for a feature that failed halfway.</summary>
        public void Remove(GH_Path path)
        {
            Fields.RemovePath(path); Values.RemovePath(path); Geometry.RemovePath(path); Buildings.RemovePath(path);
        }
    }

    /// <summary>What the import needs to know about the model and the user's choices.  Nothing is read from the open Rhino file.</summary>
    internal sealed class OsmSettings
    {
        /// <summary>The smallest size that matters, in the units of the model.</summary>
        public double Tolerance = 0.001;

        /// <summary>The smallest angle that matters, in radians.</summary>
        public double AngleTolerance = Math.PI / 180;

        /// <summary>How many model units there are in a meter.</summary>
        public double MetersToModel = 1;

        /// <summary>Gives the model points for lists of longitudes and latitudes.</summary>
        public Func<double[], double[], Point3d[]> Place;

        /// <summary>True for meshes, false for Breps.</summary>
        public bool AsMesh = true;

        /// <summary>Only features that touch this are imported.  Null for everything.</summary>
        public OsmBoundary Boundary;

        /// <summary>The numbers of the primary features to import.  Empty for all.</summary>
        public HashSet<int> PrimaryFeatures = new HashSet<int>();

        /// <summary>If any are given, only features with one of these keys, or with one of these key and value pairs.</summary>
        public List<string> Keys = new List<string>();
        public List<KeyValuePair<string, string>> KeyValues = new List<KeyValuePair<string, string>>();
    }

    internal sealed class OsmImport
    {
        public readonly OsmNotes Notes = new OsmNotes();

        private readonly OsmFile _file;
        private readonly OsmTrees _trees;
        private readonly OsmBranches _branches;
        private readonly OsmSettings _settings;
        private readonly OsmBuildings _buildings;
        private readonly Point3d[] _places;   // the model points of all points in the file, in the order of OsmFile.Lon and Lat

        /// <summary>A line of a feature: the numbers of its points in _places, and for a member of a group its role.</summary>
        private sealed class Line
        {
            public List<int> At;
            public string Role;
            public bool IsClosed => At[0] == At[At.Count - 1];
        }

        /// <summary>A building's outline, to look for its parts.</summary>
        private sealed class Outline
        {
            public List<Point3d> Points;
            public BoundingBox Box;
            public GH_Path Path;
            public int Parts;
        }

        /// <summary>A building part, to be put under its building.</summary>
        private sealed class Part
        {
            public OsmFeature Feature;
            public List<IGH_GeometricGoo> Shapes;
            public Point3d Inside;   // a point inside the part, to find its building with
            public bool Touches;
        }

        private readonly List<Outline> _outlines = new List<Outline>();
        private readonly List<Part> _parts = new List<Part>();

        private OsmImport(OsmFile file, Point3d[] places, OsmSettings settings, OsmTrees trees, GH_Path path)
        {
            _file = file;
            _places = places;
            _settings = settings;
            _trees = trees;
            _branches = new OsmBranches(path);
            _buildings = new OsmBuildings(settings, Notes);
        }

        /// <summary>Imports a file, and gives what is worth telling about it.</summary>
        /// <param name="places">The model points of the file's points.  Made outside, because a file can be used with several boundaries.</param>
        /// <param name="trees">Where the results go.</param>
        /// <param name="path">The branch of this file: the input path with the number of the file added.</param>
        public static OsmNotes Run(OsmFile file, Point3d[] places, OsmSettings settings, OsmTrees trees, GH_Path path)
        {
            var import = new OsmImport(file, places, settings, trees, path);
            import.FindExtents(path);
            foreach (var feature in file.Features)
            {
                if (feature.Tags.Count == 0) continue;
                // The primary feature comes first, from the feature's own tags.  Filters only decide what comes out: the points and members that a
                // feature is made of are looked up in the whole file, so they are found even if they would be filtered out themselves
                int c = OsmPrimaryFeatures.Of(feature);
                if (!import.Passes(feature, c)) continue;
                var branch = import._branches.Next(c);
                try
                {
                    bool added = feature.Kind == OsmKind.Point ? import.AddPoint(feature, branch) : feature.Kind == OsmKind.Way ? import.AddWay(feature, branch) : import.AddGroup(feature, branch);
                    if (added) import._branches.Use(c);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    // Not expected, but one feature should never stop the others
                    trees.Remove(branch);
                    import.Notes.Add("skipped because of an error", feature, ex.Message);
                }
            }
            import.PlaceParts();
            return import.Notes;
        }

        /// <summary>True if a feature is one of the primary features to keep and passes the filters.</summary>
        private bool Passes(OsmFeature f, int c)
        {
            if (_settings.PrimaryFeatures.Count > 0 && !_settings.PrimaryFeatures.Contains(c)) return false;
            if (_settings.Keys.Count > 0 && !f.Tags.Any(t => _settings.Keys.Contains(t.Key))) return false;
            return _settings.KeyValues.Count == 0 || f.Tags.Any(t => _settings.KeyValues.Contains(t));
        }

        private void FindExtents(GH_Path path)
        {
            if (_file.Bounds == null) return;
            var b = _file.Bounds;
            var corners = _settings.Place(new[] { b[0], b[2], b[2], b[0], b[0] }, new[] { b[1], b[1], b[3], b[3], b[1] });
            if (corners.All(p => p.IsValid)) _trees.Extents.Append(new GH_Curve(new PolylineCurve(corners)), path);
        }

        /// <summary>
        /// Adds a feature's tags, after its id and what kind of element it is in OpenStreetMap.  Also makes its branch in the geometry
        /// outputs, so that the branches match even if nothing is put on them.
        /// </summary>
        private void AddFields(OsmFeature f, GH_Path path)
        {
            _trees.Fields.Append(new GH_String("osm id"), path);
            _trees.Values.Append(new GH_String(f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), path);
            _trees.Fields.Append(new GH_String("osm type"), path);
            _trees.Values.Append(new GH_String(f.Kind == OsmKind.Point ? "node" : f.Kind == OsmKind.Way ? "way" : "relation"), path);
            foreach (var tag in f.Tags) { _trees.Fields.Append(new GH_String(tag.Key), path); _trees.Values.Append(new GH_String(tag.Value), path); }
            _trees.Geometry.EnsurePath(path);
            if (OsmPrimaryFeatures.Of(f) == OsmPrimaryFeatures.Building) _trees.Buildings.EnsurePath(path);
        }

        // ---------- Points ----------

        private bool AddPoint(OsmFeature f, GH_Path path)
        {
            if (!IsPlaced(f)) { Notes.Add("skipped because the position can't be read", f); return false; }
            var p = _places[f.Place];
            if (_settings.Boundary != null && !_settings.Boundary.Touches(p)) return false;
            AddFields(f, path);
            _trees.Geometry.Append(new GH_Point(p), path);
            return true;
        }

        private bool IsPlaced(OsmFeature point) => point != null && point.Place >= 0 && _places[point.Place].IsValid;

        // ---------- Ways ----------

        /// <summary>
        /// The points of a way, or null if one of them is missing.  A point given twice in a row is only used once.
        /// </summary>
        private List<int> PointsOf(OsmFeature way)
        {
            var at = new List<int>(way.PointIds.Count);
            foreach (long id in way.PointIds)
            {
                var point = _file.Find(OsmKind.Point, id);
                if (!IsPlaced(point)) return null;
                if (at.Count == 0 || at[at.Count - 1] != point.Place) at.Add(point.Place);
            }
            return at;
        }

        private List<Point3d> Points(IEnumerable<int> at) => at.Select(i => _places[i]).ToList();

        /// <summary>The corners of a closed line, without the first one again at the end, and all at one height.</summary>
        private List<Point3d> Corners(List<int> at)
        {
            double z = _places[at[0]].Z;
            return at.Take(at.Count - 1).Select(i => new Point3d(_places[i].X, _places[i].Y, z)).ToList();
        }

        private bool AddWay(OsmFeature f, GH_Path path)
        {
            bool building = f.Is("building"), part = f.Is("building:part");
            var at = PointsOf(f);
            if (at == null) { Notes.Add("skipped because a point is missing from the file", f); return false; }
            if (at.Count < 2) { Notes.Add("skipped because it has only one point", f); return false; }

            bool isArea = at[0] == at[at.Count - 1] && OsmAreaRules.IsArea(f);
            // Whether a part is wanted also depends on its building, so that is decided in PlaceParts
            bool touches = _settings.Boundary == null || _settings.Boundary.Touches(Points(at));
            if (!touches && !(isArea && part)) return false;

            if (!isArea)
            {
                AddFields(f, path);
                _trees.Geometry.Append(CurveOf(at), path);
                return true;
            }

            var outline = Corners(at);
            var pieces = OsmRegion.Make(new List<OsmRing> { new OsmRing { Points = outline, Role = "outer" } }, _settings.Tolerance);
            if (pieces.Count == 0) { Notes.Add("skipped because the outline has no area", f); return false; }

            var solids = building || part ? _buildings.Solids(f, pieces) : null;
            if (part)
            {
                var roof = pieces.Count == 1 ? _buildings.WithRoof(f, pieces[0]) : null;
                _parts.Add(new Part { Feature = f, Shapes = roof != null ? new List<IGH_GeometricGoo> { roof } : solids, Inside = OsmRegion.PointInside(outline), Touches = touches });
                // An outline can be tagged as a building and as one of its own parts.  It then keeps its branch as a building
                if (!building || !touches) return false;
            }
            AddFields(f, path);
            AddRegion(f, pieces, path);
            if (building)
            {
                _trees.Buildings.AppendRange(solids, path);
                _outlines.Add(new Outline { Points = outline, Box = OsmFlat.Box(outline), Path = path });
            }
            return true;
        }

        private GH_Curve CurveOf(IEnumerable<int> at) => new GH_Curve(new PolylineCurve(Points(at)));

        /// <summary>Adds the flat shape of each piece: a mesh or a Brep.  A piece that can't be made comes out as its outlines.</summary>
        private void AddRegion(OsmFeature f, List<OsmPiece> pieces, GH_Path path)
        {
            foreach (var piece in pieces)
            {
                if (_settings.AsMesh)
                {
                    var mesh = OsmRegion.ToMesh(piece);
                    if (mesh != null) { _trees.Geometry.Append(new GH_Mesh(mesh), path); continue; }
                }
                else
                {
                    var brep = OsmRegion.ToBrep(piece, _settings.Tolerance);
                    if (brep != null) { _trees.Geometry.Append(new GH_Brep(brep), path); continue; }
                }
                Notes.Add("that could not be filled, so the outlines came in as curves", f);
                foreach (var ring in new[] { piece.Outline }.Concat(piece.Holes)) _trees.Geometry.Append(new GH_Curve(new PolylineCurve(ring.Append(ring[0]))), path);
            }
        }

        // ---------- Groups ----------

        private bool AddGroup(OsmFeature f, GH_Path path)
        {
            bool region = OsmAreaRules.IsRegion(f);
            var lines = new List<Line>();
            var points = new List<int>();
            bool complete = Collect(f, lines, points, new HashSet<long>(), region);

            if (_settings.Boundary != null && !Touches(lines, points, region)) return false;

            if (region && lines.Count > 0)
            {
                var leftOver = new List<List<int>>();
                var rings = new List<OsmRing>();
                // Outlines and holes are joined separately, so that a hole along the edge doesn't get mixed up with it
                foreach (var role in lines.GroupBy(l => l.Role == "outer" || l.Role == "inner" ? l.Role : ""))
                    rings.AddRange(OsmRegion.Rings(role.Select(l => l.At), leftOver).Select(r => new OsmRing { Points = Corners(r), Role = role.Key }));
                // Roles aren't always right.  If lines are left over, try all of them together and let their position decide
                if (leftOver.Count > 0)
                {
                    leftOver.Clear();
                    rings = OsmRegion.Rings(lines.Select(l => l.At), leftOver).Select(r => new OsmRing { Points = Corners(r), Role = "" }).ToList();
                }
                rings.RemoveAll(r => r.Points.Count < 3);
                var pieces = rings.Count > 0 ? OsmRegion.Make(rings, _settings.Tolerance) : new List<OsmPiece>();

                if (leftOver.Count == 0 && pieces.Count == 0) { Notes.Add("skipped because the outline has no area", f); return false; }
                AddFields(f, path);
                if (leftOver.Count == 0)
                {
                    if (!complete) Notes.Add("with outlines missing from the file, so holes or pieces may be missing", f);
                    AddRegion(f, pieces, path);
                    if (f.Is("building") || f.Is("building:part")) _trees.Buildings.AppendRange(_buildings.Solids(f, pieces), path);
                    return true;
                }
                Notes.Add("with an outline that doesn't close, so its lines came in as curves", f);
            }
            else if (lines.Count == 0 && points.Count == 0)
            {
                // Kept, because the tags can still be useful: a list of bus routes, for example
                if (_settings.Boundary != null) return false;
                AddFields(f, path);
                return true;
            }
            else AddFields(f, path);

            foreach (int p in points) _trees.Geometry.Append(new GH_Point(_places[p]), path);
            foreach (var line in lines) _trees.Geometry.Append(CurveOf(line.At), path);
            return true;
        }

        /// <summary>
        /// Collects the lines and points of a group, and of the groups inside it.  False if any are missing from the file.
        /// </summary>
        /// <param name="seen">The groups already visited.  Groups can contain each other, which would go on forever.</param>
        private bool Collect(OsmFeature group, List<Line> lines, List<int> points, HashSet<long> seen, bool region)
        {
            if (!seen.Add(group.Id)) return true;
            bool complete = true;
            var added = new HashSet<long>();
            foreach (var member in group.Members)
            {
                var found = _file.Find(member.Kind, member.Id);
                if (member.Kind == OsmKind.Way)
                {
                    var at = found == null ? null : PointsOf(found);
                    if (at == null || at.Count < 2) complete = false;
                    else if (added.Add(member.Id)) lines.Add(new Line { At = at, Role = member.Role });
                }
                else if (member.Kind == OsmKind.Group)
                {
                    // The edge of a region can have smaller regions listed with it (a country and its provinces).  Those aren't its outline
                    if (region && member.Role != "outer" && member.Role != "inner" && member.Role != "") continue;
                    if (found == null) complete = complete && !region;
                    else complete &= Collect(found, lines, points, seen, region);
                }
                // The points of a region are labels, not part of its shape
                else if (!region && IsPlaced(found)) points.Add(found.Place);
            }
            return complete;
        }

        /// <summary>True if any part of a group touches the boundary, or an outline made of several lines goes around it.</summary>
        private bool Touches(List<Line> lines, List<int> points, bool region)
        {
            var boundary = _settings.Boundary;
            if (points.Any(p => boundary.Touches(_places[p])) || lines.Any(l => boundary.Touches(Points(l.At)))) return true;
            return region && OsmRegion.Rings(lines.Select(l => l.At), new List<List<int>>()).Any(r => boundary.Touches(Points(r)));
        }

        // ---------- Building parts ----------

        /// <summary>
        /// Puts each part on a sub-branch of the building it is in, and the building's outline in place of its simple solid.  Parts without a
        /// building are features of their own.  These are the rules Import OSM already had, except that it looked at the first corner of a part.  That corner is
        /// often shared with the building next door, which then lost its solid to a part that isn't its own.
        /// </summary>
        private void PlaceParts()
        {
            foreach (var part in _parts)
            {
                bool placed = false;
                foreach (var outline in _outlines)
                {
                    var p = part.Inside;
                    if (p.X < outline.Box.Min.X || p.X > outline.Box.Max.X || p.Y < outline.Box.Min.Y || p.Y > outline.Box.Max.Y) continue;
                    if (!OsmFlat.Contains(outline.Points, p)) continue;
                    if (outline.Parts == 0)
                    {
                        _trees.Buildings.get_Branch(outline.Path).Clear();
                        _trees.Buildings.Append(new GH_Curve(new PolylineCurve(outline.Points.Append(outline.Points[0]))), outline.Path);
                    }
                    var path = OsmBranches.Part(outline.Path, outline.Parts++);
                    AddFields(part.Feature, path);
                    _trees.Buildings.AppendRange(part.Shapes, path);
                    placed = true;
                }
                // A part of a building that is kept is always kept with it.  One without a building has to touch the boundary itself
                if (placed || !part.Touches) continue;
                var own = _branches.Next(OsmPrimaryFeatures.Building);
                AddFields(part.Feature, own);
                _trees.Buildings.AppendRange(part.Shapes, own);
                _branches.Use(OsmPrimaryFeatures.Building);
            }
        }
    }
}
