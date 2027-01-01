// Turns an .osm file into the output of Import OSM and Import OSM Lite.  Both components use this same code.  They only differ in
// where a latitude and longitude goes, which they pass in through OsmSettings.
//
// The output is a set of data trees with matching branches: Fields, Values, Feature Geometry and Colors all have the same ones.  OsmColors.cs says which
// color something gets.  OsmPrimaryFeatures.cs explains the numbers of the branches.
//
// Import does the work in this order:
// 1. Find all buildings and building parts in the file, and which parts belong to which building (see OsmParts.cs).
// 2. Find the features to import: those with tags, of the primary features to keep, that pass the filters.
// 3. Collect the lines of each, and leave out those that don't touch the boundary.
// 4. Make points, curves, regions and buildings.  The parts of a building come along with it, on branches under its own.
// 5. Add the parts that have no building.
// A feature that can't be made is noted and passed over, and the rest goes on.

using System;
using System.Collections.Generic;
using System.Drawing;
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
        public readonly GH_Structure<GH_String> Fields = new GH_Structure<GH_String>(), Values = new GH_Structure<GH_String>(), Info = new GH_Structure<GH_String>();
        public readonly GH_Structure<IGH_GeometricGoo> Geometry = new GH_Structure<IGH_GeometricGoo>();
        public readonly GH_Structure<GH_Colour> Colors = new GH_Structure<GH_Colour>();

        /// <summary>The colors of the walls and roofs of all solids in Geometry, for the preview.  Colors only has room for one of them.</summary>
        public readonly Dictionary<IGH_GeometricGoo, OsmColor> Solids = new Dictionary<IGH_GeometricGoo, OsmColor>(ReferenceEqualityComparer.Instance);

        /// <summary>Takes a branch out again, for a feature that failed halfway.</summary>
        public void Remove(GH_Path path)
        {
            Fields.RemovePath(path); Values.RemovePath(path); Geometry.RemovePath(path); Colors.RemovePath(path);
        }
    }

    /// <summary>What the import needs to know about the model and the user's choices.  Nothing is read from the open Rhino file.</summary>
    internal sealed class OsmSettings
    {
        /// <summary>The smallest size that matters, in the units of the model.</summary>
        public double Tolerance = 0.001;

        /// <summary>The smallest angle that matters, in radians.</summary>
        public double AngleTolerance = Math.PI / 180;

        /// <summary>A line for the Info output about the coordinate system, or null.</summary>
        public string About;

        /// <summary>How many model units there are in a meter.</summary>
        public double MetersToModel = 1;

        /// <summary>Gives the model points for lists of longitudes and latitudes.</summary>
        public Func<double[], double[], Point3d[]> Place;

        /// <summary>True for meshes, false for Breps.</summary>
        public bool AsMesh = true;

        /// <summary>True to build the parts of a building, false for one simple shape for each building.</summary>
        public bool Parts = true;

        /// <summary>True to build buildings and other structures, false for only their flat outlines.  Then parts are left out, so that nothing overlaps.</summary>
        public bool Solids = true;

        /// <summary>Only features that touch this are imported.  Null for everything, when Clipped is False.</summary>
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
        }

        /// <summary>The lines and points a way or group is made of.</summary>
        private sealed class Shape
        {
            public List<Line> Lines = new List<Line>();
            public List<int> Points = new List<int>();

            /// <summary>True if the lines go around an area, false if they are just lines.</summary>
            public bool IsRegion;

            /// <summary>For a region: its outlines and holes.  Null if the lines don't close.</summary>
            public List<PolygonPiece> Pieces;

            /// <summary>False if a part of a group is missing from the file.</summary>
            public bool IsComplete = true;

            /// <summary>Why nothing can be drawn at all, or null.</summary>
            public string Problem;
        }

        // The buildings and building parts of the whole file that have an area
        private readonly Dictionary<OsmFeature, OsmFootprint> _footprints = new Dictionary<OsmFeature, OsmFootprint>();
        private readonly Dictionary<OsmFeature, Shape> _shapes = new Dictionary<OsmFeature, Shape>();   // their lines, so they are made only once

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
            import.FindBuildings();
            foreach (var feature in file.Features)
            {
                if (feature.Tags.Count == 0) continue;
                // A building part comes along with its building, and those without one come last
                if (import._footprints.TryGetValue(feature, out var footprint) && (footprint.Building != null || !feature.Is("building"))) continue;
                import.Import(feature, footprint);
            }
            foreach (var part in import._footprints.Values)
            {
                // Still here: parts without a building, and those of a building that wasn't imported.  With Parts off, a building stands for its parts
                if (part.Done || part.Building == null && part.Feature.Is("building") || part.Building != null && !settings.Parts) continue;
                import.Import(part.Feature, part);
            }
            return import.Notes;
        }

        /// <summary>
        /// Only shows what is in a file, without making any features: its area, and the names of all fields, the most used ones first.
        /// </summary>
        public static void Look(OsmFile file, OsmSettings settings, OsmTrees trees, GH_Path path)
        {
            var import = new OsmImport(file, null, settings, trees, path);
            if (file.Bounds != null) import.FindExtents(path);
            else if (file.Lon.Count > 0)
            {
                // The file doesn't say what area it covers, but a boundary can only be drawn if there is something to draw it on
                var around = new[] { file.Lon.Min(), file.Lat.Min(), file.Lon.Max(), file.Lat.Max() };
                import.AddExtents(around, path);
            }
            trees.Fields.AppendRange(import.Counted().SelectMany(f => f.Tags).GroupBy(t => t.Key).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new GH_String(g.Key)), path);
        }

        /// <summary>How many features of a file have tags and pass the filters.</summary>
        public static int Count(OsmFile file, OsmSettings settings) => new OsmImport(file, null, settings, null, new GH_Path(0)).Counted().Count();

        private IEnumerable<OsmFeature> Counted() => _file.Features.Where(f => f.Tags.Count > 0 && Passes(f, OsmPrimaryFeatures.Of(f)));

        /// <summary>Imports a feature if it passes the filters and touches the boundary.</summary>
        private void Import(OsmFeature feature, OsmFootprint footprint)
        {
            // The primary feature comes first, from the feature's own tags.  Filters only decide what comes out: the points and members that a
            // feature is made of are looked up in the whole file, so they are found even if they would be filtered out themselves
            int c = OsmPrimaryFeatures.Of(feature);
            if (!Passes(feature, c)) return;
            var branch = _branches.Next(c);
            try
            {
                if (feature.Kind == OsmKind.Point ? AddPoint(feature, branch) : AddShape(feature, footprint, branch)) _branches.Use(c);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Not expected, but one feature should never stop the others
                _trees.Remove(branch);
                foreach (var gone in (footprint?.Parts ?? new List<OsmFootprint>()).Select(p => p.Feature).Append(feature))
                {
                    Notes.Branches.Remove(gone);
                    Notes.DefaultHeight.Remove(gone);
                }
                for (int i = 0; i < footprint?.Parts.Count; i++) _trees.Remove(OsmBranches.Part(branch, i));
                Notes.Add("skipped because of an error", feature, ex.Message);
            }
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
            if (_file.Bounds != null) AddExtents(_file.Bounds, path);
        }

        /// <param name="b">The smallest longitude and latitude, and then the largest.</param>
        private void AddExtents(double[] b, GH_Path path)
        {
            var corners = _settings.Place(new[] { b[0], b[2], b[2], b[0], b[0] }, new[] { b[1], b[1], b[3], b[3], b[1] });
            if (corners.All(p => p.IsValid)) _trees.Extents.Append(new GH_Curve(new PolylineCurve(corners)), path);
        }

        /// <summary>
        /// Adds a feature's tags, after its id and what kind of element it is in OpenStreetMap.  Also makes its branch in the geometry
        /// outputs, so that the branches match even if nothing is put on them.
        /// </summary>
        private void AddFields(OsmFeature f, GH_Path path)
        {
            Notes.Branches[f] = path;
            _trees.Fields.Append(new GH_String("osm id"), path);
            _trees.Values.Append(new GH_String(f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), path);
            _trees.Fields.Append(new GH_String("osm type"), path);
            _trees.Values.Append(new GH_String(f.Kind == OsmKind.Point ? "node" : f.Kind == OsmKind.Way ? "way" : "relation"), path);
            foreach (var tag in f.Tags) { _trees.Fields.Append(new GH_String(tag.Key), path); _trees.Values.Append(new GH_String(tag.Value), path); }
            _trees.Geometry.EnsurePath(path);
            _trees.Colors.EnsurePath(path);
        }

        /// <summary>Adds a point, a curve or a flat area, with its color.</summary>
        private void Add(IGH_GeometricGoo shape, Color color, GH_Path path)
        {
            _trees.Geometry.Append(shape, path);
            _trees.Colors.Append(new GH_Colour(color), path);
        }

        /// <summary>
        /// Adds the solids of a building, a part or another structure with their color, and flat shapes for what could not be built, for example because it is
        /// underground.  A mesh gets the colors of walls and roof, and the output has the one of the walls.
        /// </summary>
        private void AddSolids(OsmFeature f, OsmBuilt built, OsmColor color, GH_Path path)
        {
            AddRegion(f, built.Flat, color.Walls, path);
            foreach (var solid in built.Solids)
            {
                if (solid is GH_Mesh mesh) OsmColors.Paint(mesh.Value, color);
                Add(solid, color.Walls, path);
                _trees.Solids.Add(solid, color);
            }
        }

        // ---------- Points ----------

        private bool AddPoint(OsmFeature f, GH_Path path)
        {
            if (!IsPlaced(f)) { Notes.Add("skipped because the position can't be read", f); return false; }
            var p = _places[f.Place];
            if (_settings.Boundary != null && !_settings.Boundary.Touches(p)) return false;
            AddFields(f, path);
            Add(new GH_Point(p), OsmColors.OnMap(f, false), path);
            return true;
        }

        private bool IsPlaced(OsmFeature point) => point != null && point.Place >= 0 && _places[point.Place].IsValid;

        // ---------- Ways and groups ----------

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

        /// <summary>Collects the lines and points of a way or group, and decides if they are lines or go around an area.</summary>
        private Shape ShapeOf(OsmFeature f)
        {
            if (_shapes.TryGetValue(f, out var shape)) return shape;
            shape = new Shape();
            if (f.Kind == OsmKind.Group)
            {
                shape.IsRegion = OsmAreaRules.IsRegion(f);
                shape.IsComplete = Collect(f, shape.Lines, shape.Points, new HashSet<long>(), shape.IsRegion);
                return shape;
            }
            var at = PointsOf(f);
            if (at == null) shape.Problem = "skipped because a point is missing from the file";
            else if (at.Count < 2) shape.Problem = "skipped because it has only one point";
            else
            {
                shape.Lines.Add(new Line { At = at, Role = "outer" });
                shape.IsRegion = at[0] == at[at.Count - 1] && (OsmAreaRules.IsArea(f) || OsmAreaRules.IsStructure(f));
            }
            return shape;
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

        /// <summary>Makes the outlines and holes of a region from its lines.</summary>
        private void FindPieces(Shape shape)
        {
            if (shape.Pieces != null || shape.Problem != null || !shape.IsRegion || shape.Lines.Count == 0) return;
            var leftOver = new List<List<int>>();
            var rings = new List<PolygonRing>();
            // Outlines and holes are joined separately, so that a hole along the edge doesn't get mixed up with it
            foreach (var role in shape.Lines.GroupBy(l => l.Role == "outer" || l.Role == "inner" ? l.Role : ""))
                rings.AddRange(OsmRings.Join(role.Select(l => l.At), leftOver).Select(r => new PolygonRing { Points = Corners(r), Role = role.Key }));
            // Roles aren't always right.  If lines are left over, try all of them together and let their position decide
            if (leftOver.Count > 0)
            {
                leftOver.Clear();
                rings = OsmRings.Join(shape.Lines.Select(l => l.At), leftOver).Select(r => new PolygonRing { Points = Corners(r), Role = "" }).ToList();
            }
            if (leftOver.Count > 0) return;
            rings.RemoveAll(r => r.Points.Count < 3);
            var pieces = rings.Count > 0 ? PolygonRegion.Make(rings, _settings.Tolerance) : new List<PolygonPiece>();
            if (pieces.Count > 0) shape.Pieces = pieces; else shape.Problem = "skipped because the outline has no area";
        }

        /// <summary>True if any part of a feature touches the boundary, or an outline made of several lines goes around it.</summary>
        private bool Touches(Shape shape)
        {
            var boundary = _settings.Boundary;
            if (boundary == null) return true;
            if (shape.Points.Any(p => boundary.Touches(_places[p])) || shape.Lines.Any(l => boundary.Touches(Points(l.At)))) return true;
            return shape.IsRegion && shape.Lines.Count > 1 && OsmRings.Join(shape.Lines.Select(l => l.At), new List<List<int>>()).Any(r => boundary.Touches(Points(r)));
        }

        private bool AddShape(OsmFeature f, OsmFootprint footprint, GH_Path path)
        {
            var shape = ShapeOf(f);
            if (shape.Problem == null)
            {
                if (!Touches(shape)) return false;
                FindPieces(shape);
            }
            if (shape.Problem != null) { Notes.Add(shape.Problem, f); return false; }

            // A group without anything to draw is kept, because the tags can still be useful: a list of bus routes, for example
            if (shape.Lines.Count == 0 && shape.Points.Count == 0 && _settings.Boundary != null) return false;
            AddFields(f, path);

            if (shape.Pieces != null)
            {
                if (!shape.IsComplete) Notes.Add("with outlines missing from the file, so holes or pieces may be missing", f);
                if (!_settings.Solids)
                {
                    // The parts are inside the outline of their building, so they count as done
                    foreach (var part in footprint?.Parts ?? new List<OsmFootprint>()) part.Done = true;
                    if (footprint != null) footprint.Done = true;
                    bool stands = footprint != null || OsmAreaRules.IsStructure(f);
                    AddRegion(f, shape.Pieces, stands ? OsmColors.Walls(f, footprint?.Building?.Feature, Notes) : OsmColors.OnMap(f, true), path);
                    return true;
                }
                if (footprint != null && footprint.Feature.Is("building:part") && (footprint.Building != null || !f.Is("building")))
                {
                    AddSolids(f, PartSolids(footprint), OsmColors.Of(f, footprint.Building?.Feature, Notes), path);
                    footprint.Done = true;
                    return true;
                }
                if (footprint != null) AddBuilding(footprint, OsmColors.Of(f, null, Notes), path);
                else if (OsmAreaRules.IsStructure(f)) AddSolids(f, _buildings.Solids(f, shape.Pieces, _buildings.Heights(f)), OsmColors.Of(f, null, Notes), path);
                else AddRegion(f, shape.Pieces, OsmColors.OnMap(f, true), path);
                return true;
            }
            if (shape.IsRegion && shape.Lines.Count > 0) Notes.Add("with an outline that doesn't close, so its lines came in as curves", f);
            // A group of separate lines, such as a bus route, can go on for many kilometers.  With a boundary, only the lines and stops that touch it are
            // kept.  Each line stays whole.  Its tags still describe all of the route
            var boundary = f.Kind == OsmKind.Group && !shape.IsRegion ? _settings.Boundary : null;
            var thin = OsmColors.OnMap(f, false);
            foreach (int p in shape.Points.Where(p => boundary == null || boundary.Touches(_places[p]))) Add(new GH_Point(_places[p]), thin, path);
            foreach (var line in shape.Lines.Where(l => boundary == null || boundary.Touches(Points(l.At)))) Add(new GH_Curve(new PolylineCurve(Points(line.At))), thin, path);
            return true;
        }

        /// <summary>Adds the flat shape of each piece: a mesh or a Brep.  A piece that can't be made comes out as its outlines.</summary>
        private void AddRegion(OsmFeature f, List<PolygonPiece> pieces, Color color, GH_Path path)
        {
            foreach (var piece in pieces)
            {
                if (_settings.AsMesh)
                {
                    var mesh = PolygonRegion.ToMesh(piece);
                    if (mesh != null)
                    {
                        mesh.VertexColors.CreateMonotoneMesh(color);   // keeps the color when it is moved or baked, see OsmColors.Paint
                        Add(new GH_Mesh(mesh), color, path);
                        continue;
                    }
                }
                else
                {
                    var brep = PolygonRegion.ToBrep(piece, _settings.Tolerance);
                    if (brep != null) { Add(new GH_Brep(brep), color, path); continue; }
                }
                Notes.Add("that could not be filled, so the outlines came in as curves", f);
                foreach (var ring in new[] { piece.Outline }.Concat(piece.Holes)) Add(new GH_Curve(new PolylineCurve(ring.Append(ring[0]))), color, path);
            }
        }

        // ---------- Buildings and their parts ----------

        /// <summary>
        /// Finds the shapes of all buildings and parts in the file, and which building each part belongs to.  Nothing is noted here, because most of what
        /// is wrong with a building doesn't matter if it isn't imported.
        /// </summary>
        private void FindBuildings()
        {
            foreach (var f in _file.Features)
            {
                if (f.Kind == OsmKind.Point || !f.Is("building") && !f.Is("building:part")) continue;
                try
                {
                    var shape = ShapeOf(f);
                    FindPieces(shape);
                    _shapes[f] = shape;
                    if (shape.Pieces != null) _footprints.Add(f, new OsmFootprint(f, shape.Pieces));
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* it fails again, and is noted, when it is imported */ }
            }
            OsmParts.Match(_file, _footprints);
        }

        /// <summary>
        /// Builds a building: a simple solid if it has no parts, or else the parts, each on a sub-branch.  If the parts leave a gap in the outline, the simple
        /// solid fills only that gap, so the two never overlap.  It goes on the building's own branch, which stays empty if there is no gap.
        /// </summary>
        private void AddBuilding(OsmFootprint building, OsmColor color, GH_Path path)
        {
            var f = building.Feature;
            var heights = _buildings.Heights(f);
            // Only parts whose own tags give a height can tell how tall the building is
            double tallest = building.Parts.Select(p => _buildings.Heights(p.Feature)).Where(h => h.IsTagged).Select(h => h.To).DefaultIfEmpty(0).Max();
            if (building.Parts.Count == 0 || !_settings.Parts)
            {
                // A building without a height of its own is as tall as its tallest part.  6 m would be far too low for a tower
                if (!heights.IsTagged && !heights.IsUnderground && tallest > heights.From) heights = new OsmHeights { From = heights.From, To = tallest, IsTagged = true };
                // A building that has parts gets a flat top, also with Parts off: its roof tags are most likely about one of the parts
                AddSolids(f, building.Parts.Count == 0 ? _buildings.WithRoof(f, building.Pieces, heights) : _buildings.Solids(f, building.Pieces, heights), color, path);
                return;
            }

            var gap = PolygonRegion.Without(building.Pieces, building.Parts.SelectMany(p => p.Pieces), NarrowGap * _settings.MetersToModel, out double left);
            if (left > building.Area * (1 - FullyCovered) && gap.Count > 0)
            {
                // If the outline is as tall as its tallest part, its height is most likely that of the tower and not of the rest, so nothing is guessed.
                // An outline that is tagged as a part too does mean its own height
                if (heights.IsTagged && !f.Is("building:part") && Math.Abs(heights.To - tallest) <= SameHeight * _settings.MetersToModel)
                {
                    Notes.Add("as tall as their tallest part, so the area without parts was left flat", f);
                    AddRegion(f, gap, color.Walls, path);
                }
                else AddSolids(f, _buildings.Solids(f, gap, heights), color, path);
            }

            var pyramid = _buildings.Pyramid(building, out var pyramidHeights, out var insidePyramid);
            for (int i = 0; i < building.Parts.Count; i++)
            {
                var part = building.Parts[i];
                var branch = OsmBranches.Part(path, i);
                AddFields(part.Feature, branch);
                if (insidePyramid.Contains(part)) Notes.Add("left out because a pyramid roof takes up the same place", part.Feature);
                else AddSolids(part.Feature, part == pyramid ? _buildings.WithRoof(part.Feature, part.Pieces, pyramidHeights) : PartSolids(part), OsmColors.Of(part.Feature, f, Notes), branch);
                part.Done = true;
            }
        }

        // The parts fill the building if they cover more than this much of it.  Outlines and parts are drawn by hand, so they rarely fit exactly
        private const double FullyCovered = 0.98;

        // In meters: a gap narrower than this is a drawing error, and heights this close to each other count as the same
        private const double NarrowGap = 0.2, SameHeight = 0.5;

        /// <summary>The solids of a building part, with a roof if it has one that Heron can build.</summary>
        private OsmBuilt PartSolids(OsmFootprint part) => _buildings.WithRoof(part.Feature, part.Pieces, _buildings.Heights(part.Feature));
    }
}
