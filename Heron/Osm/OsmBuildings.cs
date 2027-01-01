// Makes buildings and building parts: their heights, their walls and the roof shapes Heron knows.
//
// How high a building or part goes, in this order:
// 1. the height tag
// 2. the number of floors, roof floors included, times 3 m
// 3. 6 m if there is nothing to go by
// A low building stays low.  The underside is min_height, or else the floors below it (building:min_level).  Heights are measured from the ground,
// so a part with min_height=20 and height=30 is 10 m tall.  Something tagged location=underground always stays flat.
//
// The roof is part of that height, so a building never gets taller than its tags say.  How high the roof is, in this order:
// 1. roof:height
// 2. roof:levels times 3 m
// 3. roof:angle and the width of the footprint
// 4. a slope that is usual for the shape, but at most half of the building
// Buildings and parts can have these shapes: skillion, pyramidal, cone, dome, onion, gabled, half-hipped, hipped, gambrel, mansard, saltbox and
// round.  OsmRoofs.cs makes them.
// See https://wiki.openstreetmap.org/wiki/Simple_3D_Buildings for what the tags mean.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>Where a building or part starts and ends, in the units of the model and measured from the ground.</summary>
    internal struct OsmHeights
    {
        public double From, To;

        /// <summary>False if the tags say nothing about the height, so that it is 6 m.</summary>
        public bool IsTagged;

        /// <summary>True for something underground, which stays flat.</summary>
        public bool IsUnderground;
    }

    /// <summary>What was built of a building or part, and the pieces of its outline that could not be built, which stay flat.</summary>
    internal sealed class OsmBuilt
    {
        public readonly List<IGH_GeometricGoo> Solids = new List<IGH_GeometricGoo>();
        public readonly List<PolygonPiece> Flat = new List<PolygonPiece>();
        public void Add(OsmBuilt other) { Solids.AddRange(other.Solids); Flat.AddRange(other.Flat); }
    }

    internal sealed class OsmBuildings
    {
        private const double MetersPerFloor = 3;

        /// <summary>In meters, for buildings whose tags say nothing about the height.</summary>
        public const double DefaultHeight = 6;

        private readonly OsmSettings _settings;
        private readonly OsmNotes _notes;

        public OsmBuildings(OsmSettings settings, OsmNotes notes) { _settings = settings; _notes = notes; }

        // ---------- Heights, in the units of the model ----------

        /// <summary>A length tag such as height or min_height.  Null if the feature doesn't have it or it can't be read.</summary>
        private double? Length(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return null;
            if (OsmText.Length(text, out double meters)) return meters * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return null;
        }

        /// <summary>The height of a number of floors, such as building:levels.  Null if the feature doesn't have it or it can't be read.</summary>
        private double? Floors(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return null;
            if (OsmText.Count(text, out double floors)) return floors * MetersPerFloor * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return null;
        }

        /// <summary>Works out where a building or part starts and ends.  The rules are at the top of this file.</summary>
        public OsmHeights Heights(OsmFeature f)
        {
            // An underground station would otherwise stand above the street, through the buildings on top of it.  It isn't built downward either, because
            // Multi Move to Topo sets the lowest point of a building on the terrain, which would lift the station out of the ground
            if (f.Tag("location") == "underground") return new OsmHeights { IsUnderground = true };

            double from = Length(f, "min_height") ?? Floors(f, "building:min_level") ?? 0;
            double? height = Length(f, "height");
            // Roof floors only count together with the floors below them.  Zero floors says nothing about the height
            double? floors = Floors(f, "building:levels");
            if (floors != null) floors += Floors(f, "roof:levels") ?? 0;
            if (floors <= 0) floors = null;

            double? to = height ?? floors;
            if (to == null) return new OsmHeights { From = from, To = from + DefaultHeight * _settings.MetersToModel };

            // A part that starts at 9 m can't end at 9 m or lower.  If the floors do end higher, they are used.  Otherwise the height or the floors
            // were most likely meant for the part alone, so they are counted from its underside
            if (from > 0 && to > 0 && to <= from + _settings.Tolerance)
            {
                _notes.Add("with a top that isn't above the underside, so the height was counted from the underside", f);
                to = floors > from + _settings.Tolerance ? floors : from + to;
            }
            return new OsmHeights { From = from, To = to.Value, IsTagged = true };
        }

        // ---------- Walls ----------

        /// <summary>
        /// Makes solids that go straight up, one for each piece of the footprint.  A building without any height stays flat.
        /// </summary>
        public OsmBuilt Solids(OsmFeature f, List<PolygonPiece> pieces, OsmHeights heights)
        {
            double from = heights.From, to = heights.To;
            var built = new OsmBuilt();
            if (heights.IsUnderground) { _notes.Add("left flat because of being underground", f); built.Flat.AddRange(pieces); return built; }
            if (to - from <= _settings.Tolerance) { _notes.Add("not built because the height is 0", f); built.Flat.AddRange(pieces); return built; }
            foreach (var piece in pieces)
            {
                var solid = _settings.AsMesh ? Wrap(MeshSolid(piece, from, to)) : Wrap(BrepSolid(piece, from, to));
                if (solid != null) { built.Solids.Add(solid); continue; }
                _notes.Add("not built as a building because Rhino could not make the solid", f);
                built.Flat.Add(piece);
            }
            if (!heights.IsTagged && built.Solids.Count > 0) _notes.DefaultHeight.Add(f);
            return built;
        }

        /// <summary>A closed mesh: the flat mesh of the footprint as the bottom and the top, and a wall along every open edge.</summary>
        private static Mesh MeshSolid(PolygonPiece piece, double from, double to)
        {
            var flat = PolygonRegion.ToMesh(piece);
            if (flat == null) return null;
            int n = flat.Vertices.Count;
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            Point3d At(int i, double z) { var p = flat.Vertices.Point3dAt(i); return new Point3d(p.X, p.Y, p.Z + z); }
            for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, from));
            for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, to));

            // The sides of all triangles, with their direction.  A side used by two triangles runs one way in one and the other way in
            // the other.  A side that only runs one way is on the edge, and that is where the walls go
            var sides = new HashSet<(int, int)>();
            foreach (var f in flat.Faces)
            {
                int[] c = f.IsQuad ? new[] { f.A, f.B, f.C, f.D } : new[] { f.A, f.B, f.C };
                for (int k = 0; k < c.Length; k++) sides.Add((c[k], c[(k + 1) % c.Length]));
                if (f.IsQuad) mesh.Faces.AddFace(f.D, f.C, f.B, f.A); else mesh.Faces.AddFace(f.C, f.B, f.A);
                if (f.IsQuad) mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n, f.D + n); else mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n);
            }
            foreach (var (a, b) in sides)
            {
                if (sides.Contains((b, a))) continue;
                // Walls get corners of their own, so that Rhino shades the edges of the building sharp
                int first = mesh.Vertices.Count;
                mesh.Vertices.Add(At(a, from)); mesh.Vertices.Add(At(b, from)); mesh.Vertices.Add(At(b, to)); mesh.Vertices.Add(At(a, to));
                mesh.Faces.AddFace(first, first + 1, first + 2, first + 3);
            }
            mesh.Normals.ComputeNormals();
            return mesh.IsClosed ? mesh : null;
        }

        private GeometryBase BrepSolid(PolygonPiece piece, double from, double to)
        {
            if (piece.Holes.Count == 0)
            {
                var outline = Curve(piece.Outline, from);
                var solid = Extrusion.Create(outline, to - from, true);
                // Rhino sometimes goes down instead of up, see https://discourse.mcneel.com/t/heron-plugin-building-height-problem/164757/10
                if (solid != null && solid.PathTangent.Z < 0) solid = Extrusion.Create(outline, from - to, true);
                return solid;
            }
            // The flat region always faces up (see PolygonRegion), so the solid always goes up too
            var flat = PolygonRegion.ToBrep(piece, _settings.Tolerance);
            if (flat == null) return null;
            flat.Translate(0, 0, from);
            return Brep.CreateFromOffsetFace(flat.Faces[0], to - from, _settings.Tolerance, false, true);
        }

        private static PolylineCurve Curve(List<Point3d> outline, double z)
        {
            var line = new Polyline(outline.Select(p => new Point3d(p.X, p.Y, p.Z + z)));
            line.Add(line[0]);
            return line.ToPolylineCurve();
        }

        private static IGH_GeometricGoo Wrap(GeometryBase shape) => shape == null ? null : Grasshopper.Kernel.GH_Convert.ToGeometricGoo(shape);

        // ---------- Roofs ----------

        private static readonly Dictionary<string, OsmRoof> Shapes = new Dictionary<string, OsmRoof> {
            ["skillion"] = OsmRoof.Skillion, ["pyramidal"] = OsmRoof.Pyramidal, ["cone"] = OsmRoof.Pyramidal, ["dome"] = OsmRoof.Dome, ["onion"] = OsmRoof.Onion,
            ["gabled"] = OsmRoof.Gabled, ["half-hipped"] = OsmRoof.HalfHipped, ["hipped"] = OsmRoof.Hipped, ["gambrel"] = OsmRoof.Gambrel,
            ["mansard"] = OsmRoof.Mansard, ["saltbox"] = OsmRoof.Saltbox, ["round"] = OsmRoof.Round };

        /// <summary>
        /// The solids of a building or part, with a roof if the tags give one, or else with a flat top.  A roof that can't be built is noted.
        /// </summary>
        public OsmBuilt WithRoof(OsmFeature f, List<PolygonPiece> pieces, OsmHeights heights)
        {
            string name = f.Tag("roof:shape");
            double height = heights.To - heights.From;
            if (name == null || name == "flat" || heights.IsUnderground || height <= _settings.Tolerance) return Solids(f, pieces, heights);
            if (!Shapes.TryGetValue(name, out var shape))
            {
                _notes.Add("with a roof shape that Heron doesn't know, so it is flat", f, name);
                return Solids(f, pieces, heights);
            }

            var built = new OsmBuilt();
            var direction = DirectionOf(f);
            foreach (var piece in pieces)
            {
                GeometryBase solid = null;
                try
                {
                    var roof = new OsmRoofs(piece, shape, direction, f.Tag("roof:orientation") == "across", _settings.Tolerance, _settings.MetersToModel);
                    double rise = Rise(f, shape, roof.Run, height);
                    if (rise <= _settings.Tolerance) { built.Add(Solids(f, new List<PolygonPiece> { piece }, heights)); continue; }   // roof:height=0
                    solid = roof.Make(heights.From, heights.To - rise, heights.To, _settings.AsMesh);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* told below, and the top stays flat */ }
                if (solid != null)
                {
                    built.Solids.Add(Wrap(solid));
                    if (!heights.IsTagged) _notes.DefaultHeight.Add(f);
                    continue;
                }
                _notes.Add("with a roof that could not be built, so it is flat", f, name);
                built.Add(Solids(f, new List<PolygonPiece> { piece }, heights));
            }
            return built;
        }

        /// <summary>How high the roof is, from the end of the walls to the top.  The rules are at the top of this file.</summary>
        /// <param name="run">The horizontal distance over which the roof goes up.</param>
        /// <param name="height">The height of the whole building or part.</param>
        private double Rise(OsmFeature f, OsmRoof shape, double run, double height)
        {
            double? rise = Length(f, "roof:height");
            if (rise == null) { rise = Floors(f, "roof:levels"); if (rise <= 0) rise = null; }
            if (rise > height + _settings.Tolerance) _notes.Add("with a roof taller than the building or part itself, so the roof was made to fit", f,
                f.Tag("roof:height") != null ? "roof:height=" + f.Tag("roof:height") : "roof:levels=" + f.Tag("roof:levels"));

            string angle = f.Tag("roof:angle");
            if (rise == null && angle != null)
            {
                // Without a height, a steep angle on a wide building can go below the ground.  The roof then takes up all of the height
                if (OsmText.Number(angle.Trim().TrimEnd('\u00b0').Trim(), out double degrees) && degrees > 0 && degrees < 90) rise = run * Math.Tan(RhinoMath.ToRadians(degrees));
                else _notes.Add("with a tag that can't be read, which was left out", f, "roof:angle=" + angle);
            }
            if (rise == null)
            {
                double Slope(double degrees) => Math.Min(run * Math.Tan(RhinoMath.ToRadians(degrees)), height / 2);
                switch (shape)
                {
                    // These are often a part of their own on top of a tower, with nothing but the roof
                    case OsmRoof.Pyramidal:
                    case OsmRoof.Onion: rise = f.Is("building:part") ? height : Slope(45); break;
                    // Half a ball
                    case OsmRoof.Dome:
                    case OsmRoof.Round: rise = run; break;
                    case OsmRoof.Skillion: rise = Slope(10); break;
                    // One floor under the roof
                    case OsmRoof.Gambrel:
                    case OsmRoof.Mansard: rise = Math.Min(MetersPerFloor * _settings.MetersToModel, height / 2); break;
                    default: rise = Slope(30); break;
                }
            }
            return Math.Min(rise.Value, height);
        }

        /// <summary>The direction a roof slopes down to.  Null if the tags don't say so.</summary>
        private Vector3d? DirectionOf(OsmFeature f)
        {
            string text = f.Tag("roof:direction");
            if (text == null) return null;
            if (!OsmText.Direction(text, out double degrees))
            {
                _notes.Add("with a tag that can't be read, which was left out", f, "roof:direction=" + text);
                return null;
            }
            var direction = Vector3d.YAxis;
            direction.Rotate(RhinoMath.ToRadians(-degrees), Vector3d.ZAxis);
            return direction;
        }

        // ---------- Pyramids that are drawn twice ----------

        /// <summary>
        /// Finds a part that is only the foot of a pyramid, and gives it its real height.  The Transamerica Pyramid is drawn like that: one part goes from
        /// 30 to 60 m but has a roof of 230 m, and the building is 260 m tall.  So a roof that is taller than its own part starts at the underside of that part and goes
        /// up by its full height, but only if it then ends exactly at the height of the whole building.
        /// </summary>
        /// <param name="inside">The taller parts without a roof that stand within the same footprint.  They are boxes that stand for the pyramid, and are left out.</param>
        public OsmFootprint Pyramid(OsmFootprint building, out OsmHeights heights, out List<OsmFootprint> inside)
        {
            heights = new OsmHeights();
            inside = new List<OsmFootprint>();
            if (Length(building.Feature, "height") == null) return null;
            double top = Heights(building.Feature).To;
            foreach (var part in building.Parts)
            {
                string shape = part.Feature.Tag("roof:shape");
                if (shape != "pyramidal" && shape != "cone") continue;
                var own = Heights(part.Feature);
                double? roof = Length(part.Feature, "roof:height");
                if (own.IsUnderground || !(roof > own.To - own.From + _settings.Tolerance) || Math.Abs(own.From + roof.Value - top) > _settings.Tolerance) continue;
                heights = new OsmHeights { From = own.From, To = top, IsTagged = true };
                foreach (var other in building.Parts)
                {
                    string cover = other.Feature.Tag("roof:shape");
                    if (other == part || cover != null && cover != "flat" || Heights(other.Feature).To <= own.To) continue;
                    if (PolygonRegion.SharedArea(other.Pieces, part.Pieces) > other.Area * 0.98) inside.Add(other);
                }
                return part;
            }
            return null;
        }
    }
}
