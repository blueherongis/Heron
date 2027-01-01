// Draws the results of Import OSM in color.
//
// A file can have tens of thousands of features.  Drawing them one by one is slow, so everything with the same color is joined into one large mesh, one list of
// lines and one list of points.  That happens once, the first time something has to be drawn, so a hidden component or Rhino Compute doesn't spend time on it.
//
// All flat areas are at the same height, and many are on top of each other: a lawn in a park in a city.  Like on a paper map, the largest are drawn first
// and the smaller ones over them.  While that happens, Rhino must not remember how far away each area is (its depth), or it would pick one of them at random for each
// pixel.  Then the depth is stored without drawing anything, so that things under the ground don't show through.
//
// So that this still takes only a few steps, the areas are sorted into layers.  Areas in the same layer don't overlap, unless they have the same color, so one
// mesh for each color in a layer is enough.
//
// The Color Preview component uses this too, for shapes of any kind, which may lie on a terrain.  There, one area can hide another behind a hill, so the depth of all areas is stored first, a little too low.  Then they are drawn in the same order, but only where they are in front of that.
// The terrain itself is drawn by another component, at the same height as the areas on it.  So the areas are drawn a little closer to the viewer, see TowardViewer.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal sealed class OsmPreview
    {
        private static readonly Color Edge = Color.FromArgb(70, 70, 70);
        private const double Sharp = 0.94;   // the cosine of 20 degrees.  Edges that turn less, such as those of a dome, are not drawn

        // What was imported
        private readonly List<(IGH_GeometricGoo Shape, Color Color, bool Shaded)> _flat = new List<(IGH_GeometricGoo, Color, bool)>();
        private readonly List<(IGH_GeometricGoo Shape, OsmColor? Color)> _solids = new List<(IGH_GeometricGoo, OsmColor?)>();   // no color: it is in the mesh
        private readonly Dictionary<Color, List<Line>> _lines = new Dictionary<Color, List<Line>>();
        private readonly List<(Curve Curve, Color Color)> _curves = new List<(Curve, Color)>();   // those that aren't made of straight lines
        private readonly Dictionary<Color, List<Point3d>> _points = new Dictionary<Color, List<Point3d>>();

        // What is drawn.  Null until it is needed
        private List<(Mesh Mesh, DisplayMaterial Material)> _ground, _built;
        private Line[] _edges;
        private double _lower;   // how far down the depth of a terrain is stored first, see DrawMeshes

        /// <summary>True if the flat areas follow a terrain, false if they are all at the same height.</summary>
        public bool OnTerrain;

        public void Clear()
        {
            _flat.Clear(); _solids.Clear(); _lines.Clear(); _curves.Clear(); _points.Clear();
            Changed();
        }

        /// <summary>
        /// Forgets the joined meshes, so that the next drawing joins them again.  Needed whenever a shape is added, not only when all are cleared: Rhino can
        /// draw at any time, also between clearing and adding.  It would then keep the empty result, and show curves and points but no buildings or parks.
        /// </summary>
        private void Changed()
        {
            _ground = null; _built = null; _edges = null;
        }

        /// <summary>Adds all results of a run.</summary>
        public void Add(OsmTrees trees)
        {
            Changed();
            foreach (var curve in trees.Extents.AllData(true).OfType<GH_Curve>()) Add(curve, OsmColors.Neutral);
            // Every item has its color at the same place in the other tree
            for (int b = 0; b < trees.Geometry.PathCount; b++)
                for (int i = 0; i < trees.Geometry.Branches[b].Count; i++)
                {
                    var shape = trees.Geometry.Branches[b][i];
                    if (trees.Solids.TryGetValue(shape, out var color)) _solids.Add((shape, color)); else Add(shape, trees.Colors.Branches[b][i].Value);
                }
        }

        /// <summary>
        /// Adds a shape of any kind.  Gives false for the few that can't be drawn here: blocks, texts, SubDs and the like, and meshes with colors that run into
        /// each other.
        /// </summary>
        /// <param name="given">The color to use, or null for the colors stored in the mesh, or gray if there are none.</param>
        public bool AddAny(IGH_GeometricGoo shape, Color? given)
        {
            Changed();
            if (given != null) given = Color.FromArgb(255, given.Value);
            var color = given ?? OsmColors.Neutral;
            if (shape is GH_Mesh goo) return AddMesh(goo, given);
            if (shape is GH_Point) { Add(shape, color); return true; }
            if (shape is GH_Line || shape is GH_Arc || shape is GH_Circle || shape is GH_Rectangle || shape is GH_Curve)
            {
                Curve curve = null;
                if (!GH_Convert.ToCurve(shape, ref curve, GH_Conversion.Both) || curve == null) return false;
                if (curve.TryGetPolyline(out var line)) ListOf(_lines, color).AddRange(line.GetSegments()); else _curves.Add((curve, color));
                return true;
            }
            if (!(shape is GH_Brep || shape is GH_Surface || shape is GH_Box || shape is GH_Extrusion)) return false;
            Brep brep = null;
            if (!GH_Convert.ToBrep(shape, ref brep, GH_Conversion.Both) || brep == null) return false;
            var solid = new GH_Brep(brep);
            // Surfaces that can be seen from above are areas, everything else stands up
            if (!brep.IsSolid && brep.Faces.All(f => Math.Abs(f.NormalAt(f.Domain(0).Mid, f.Domain(1).Mid).Z) > 0.5)) _flat.Add((solid, color, !IsLevel(brep.GetBoundingBox(false))));
            else _solids.Add((solid, new OsmColor { Walls = color, Roof = color }));
            return true;
        }

        private bool AddMesh(GH_Mesh shape, Color? given)
        {
            var mesh = shape.Value;
            if (mesh == null || mesh.Faces.Count == 0) return false;
            var stored = StoredColors(mesh);
            if (KeepsColors(mesh, given, out var color))
            {
                if (mesh.Faces.Any(f => stored[f.A] != stored[f.B] || stored[f.A] != stored[f.C] || stored[f.A] != stored[f.D])) return false;
                _solids.Add((shape, null));
                return true;
            }
            if (mesh.IsClosed || !IsSeenFromAbove(mesh)) _solids.Add((shape, new OsmColor { Walls = color, Roof = color }));
            // Areas with their own color look like on the map.  Others, such as a terrain, need light and shadow
            else _flat.Add((shape, color, (stored == null || stored[0].ToArgb() != color.ToArgb()) && !IsLevel(mesh.GetBoundingBox(false))));
            return true;
        }

        private static Color[] StoredColors(Mesh mesh) => mesh.VertexColors.Count > 0 && mesh.VertexColors.Count == mesh.Vertices.Count ? mesh.VertexColors.ToArray() : null;

        /// <summary>
        /// True if a mesh is shown in several colors stored in it, false if it is shown in one color.  Baking uses this too, so it gives the same colors.
        /// </summary>
        /// <param name="given">The color to use instead of the stored ones, or null.</param>
        /// <param name="color">The one color, or that of the walls if there are several.</param>
        public static bool KeepsColors(Mesh mesh, Color? given, out Color color)
        {
            var stored = StoredColors(mesh);
            color = given ?? stored?[0] ?? OsmColors.Neutral;
            if (stored == null || mesh.Faces.Count == 0 || stored.All(c => c == stored[0])) return false;
            // The outputs of Import OSM have only one color for each building, that of its walls.  If the walls already have it, the roof keeps its own
            var walls = WallColor(mesh, stored);
            if (given != null && given.Value.ToArgb() != walls.ToArgb()) return false;
            color = walls;
            return true;
        }

        private static Color WallColor(Mesh mesh, Color[] stored)
        {
            var roof = new HashSet<int>(OsmColors.RoofFaces(mesh));
            int wall = Enumerable.Range(0, mesh.Faces.Count).FirstOrDefault(i => !roof.Contains(i));
            return stored[mesh.Faces[wall].A];
        }

        /// <summary>True for a park or a terrain, false for something that stands up, such as a facade.</summary>
        private static bool IsSeenFromAbove(Mesh mesh)
        {
            double all = 0, above = 0;
            foreach (var f in mesh.Faces)
            {
                var normal = Vector3d.CrossProduct(mesh.Vertices.Point3dAt(f.C) - mesh.Vertices.Point3dAt(f.A), mesh.Vertices.Point3dAt(f.D) - mesh.Vertices.Point3dAt(f.B));
                all += normal.Length;
                above += Math.Abs(normal.Z);
            }
            return above > all / 2;
        }

        private static bool IsLevel(BoundingBox box) => box.Max.Z - box.Min.Z <= box.Diagonal.Length * 1e-6;

        /// <summary>Adds a point, a curve or a flat area.</summary>
        private void Add(IGH_GeometricGoo shape, Color color)
        {
            if (shape is GH_Point point) ListOf(_points, color).Add(point.Value);
            else if (shape is GH_Curve curve) { if (curve.Value.TryGetPolyline(out var line)) ListOf(_lines, color).AddRange(line.GetSegments()); }
            else _flat.Add((shape, color, false));
        }

        private static List<T> ListOf<K, T>(Dictionary<K, List<T>> all, K color) => all.TryGetValue(color, out var list) ? list : all[color] = new List<T>();

        // ---------- Drawing ----------

        public void DrawMeshes(IGH_PreviewArgs args, bool selected)
        {
            Prepare(args.MeshingParameters);
            var display = args.Display;
            if (OnTerrain) display.PushModelTransform(TowardViewer(args.Viewport));
            if (OnTerrain && !selected)
            {
                // A little lower than the areas are, because Rhino can't tell which of two things is in front if they are at the same place
                display.PushModelTransform(TowardViewer(args.Viewport) * Transform.Translation(0, 0, -_lower));
                StoreDepth(display);
                display.PopModelTransform();
            }
            display.PushDepthWriting(false);
            foreach (var (mesh, material) in _ground) display.DrawMeshShaded(mesh, selected ? args.ShadeMaterial_Selected : material);
            display.PopDepthWriting();
            // The selected look is see-through, so there it doesn't matter
            if (!selected) StoreDepth(display);
            if (OnTerrain) display.PopModelTransform();
            foreach (var (mesh, material) in _built) display.DrawMeshShaded(mesh, selected ? args.ShadeMaterial_Selected : material);
        }

        /// <summary>
        /// Brings the flat areas a thousandth of the way closer to the viewer, along the line from the eye to each point.  They look exactly the same
        /// from there, but the terrain they lie on doesn't show through in patches any more.  Only the picture changes, not the shapes.
        /// </summary>
        private Transform TowardViewer(RhinoViewport viewport)
        {
            const double Part = 0.001;
            if (!viewport.IsParallelProjection) return Transform.Scale(viewport.CameraLocation, 1 - Part);
            // Without perspective all lines of sight are parallel
            var back = -viewport.CameraDirection;
            return back.Unitize() ? Transform.Translation(back * _lower) : Transform.Identity;
        }

        /// <summary>Lets Rhino remember how far away the flat areas are, without drawing them.</summary>
        private void StoreDepth(DisplayPipeline display)
        {
            display.EnableColorWriting(false);
            foreach (var (mesh, material) in _ground) display.DrawMeshShaded(mesh, material);
            display.EnableColorWriting(true);
        }

        public void DrawWires(IGH_PreviewArgs args, bool selected)
        {
            Prepare(args.MeshingParameters);
            if (_edges.Length > 0) args.Display.DrawLines(_edges, selected ? args.WireColour_Selected : Edge, 1);
            // The gray ones first.  They are mostly routes, which run over roads that have a color
            foreach (var lines in _lines.OrderBy(l => l.Key != OsmColors.Neutral)) args.Display.DrawLines(lines.Value, selected ? args.WireColour_Selected : lines.Key, args.DefaultCurveThickness);
            foreach (var (curve, color) in _curves) args.Display.DrawCurve(curve, selected ? args.WireColour_Selected : color, args.DefaultCurveThickness);
            foreach (var points in _points) args.Display.DrawPoints(points.Value, CentralSettings.PreviewPointStyle, CentralSettings.PreviewPointRadius, selected ? args.WireColour_Selected : points.Key);
        }

        // ---------- Joining everything ----------

        private void Prepare(MeshingParameters meshing)
        {
            if (_built != null) return;
            var flat = new (Mesh Mesh, List<Line> Edges)[_flat.Count];
            var solids = new (Mesh Mesh, List<Line> Edges)[_solids.Count];
            Parallel.For(0, flat.Length, i => flat[i] = MeshOf(_flat[i].Shape, meshing, OnTerrain));
            Parallel.For(0, solids.Length, i => solids[i] = MeshOf(_solids[i].Shape, meshing, false));

            _ground = Layers(flat.Select(f => f.Mesh).ToArray());
            var size = BoundingBox.Empty;
            foreach (var (mesh, _) in _ground) size.Union(mesh.GetBoundingBox(false));
            _lower = size.IsValid ? size.Diagonal.Length / 2000 : 0;

            // Walls and roofs with the same color go into the same mesh
            var parts = new Dictionary<Color, List<Mesh>>();
            for (int i = 0; i < solids.Length; i++)
            {
                var mesh = solids[i].Mesh;
                if (mesh == null) continue;
                if (_solids[i].Color == null)
                {
                    foreach (var (part, stored) in PartsByColor(mesh)) ListOf(parts, stored).Add(part);
                    continue;
                }
                var color = _solids[i].Color.Value;
                if (color.Roof != color.Walls)
                {
                    mesh = mesh.DuplicateMesh();   // the one that comes out of the component must keep its faces
                    var roof = mesh.Faces.ExtractFaces(OsmColors.RoofFaces(mesh));
                    if (roof != null) ListOf(parts, color.Roof).Add(roof);
                }
                if (mesh.Faces.Count > 0) ListOf(parts, color.Walls).Add(mesh);
            }
            _edges = flat.Concat(solids).Where(s => s.Edges != null).SelectMany(s => s.Edges).ToArray();
            _built = parts.Select(p => (Join(p.Value), new DisplayMaterial(p.Key))).ToList();
        }

        /// <summary>Splits a mesh into one for each of the colors stored in it.</summary>
        private static IEnumerable<(Mesh, Color)> PartsByColor(Mesh mesh)
        {
            var colors = Enumerable.Range(0, mesh.Faces.Count).GroupBy(i => mesh.VertexColors[mesh.Faces[i].A]).ToList();
            if (colors.Count == 1) return new[] { (mesh, colors[0].Key) };
            return colors.Select(faces =>
            {
                var part = new Mesh();
                part.Vertices.UseDoublePrecisionVertices = true;
                part.Vertices.AddVertices(mesh.Vertices.ToPoint3dArray());
                part.Faces.AddFaces(faces.Select(i => mesh.Faces[i]));
                part.Compact();
                part.Normals.ComputeNormals();
                return (part, faces.Key);
            }).ToList();
        }

        /// <summary>Sorts the flat areas into layers, and joins those of the same color in each layer.</summary>
        private List<(Mesh, DisplayMaterial)> Layers(Mesh[] flat)
        {
            // Seen from above, because on a terrain two areas can overlap without having the same height
            var boxes = flat.Select(m => m == null ? BoundingBox.Empty : FromAbove(m.GetBoundingBox(false))).ToArray();
            double Size(int i) => (boxes[i].Max.X - boxes[i].Min.X) * (boxes[i].Max.Y - boxes[i].Min.Y);
            // The areas that the map doesn't fill go under everything else, and then the largest come first
            var order = Enumerable.Range(0, flat.Length).Where(i => flat[i] != null)
                .OrderBy(i => _flat[i].Color == OsmColors.Land ? 0 : _flat[i].Color == OsmColors.Neutral ? 1 : 2).ThenByDescending(Size).ToList();
            var layers = new SortedDictionary<int, Dictionary<(Color Color, bool Shaded), List<Mesh>>>();
            var layerOf = new int[flat.Length];
            using (var placed = new RTree())
                foreach (int i in order)
                {
                    // One layer above all that are already there and that it may overlap, or in the same layer if the color is the same
                    int layer = 0;
                    placed.Search(boxes[i], (s, found) => layer = Math.Max(layer, layerOf[found.Id] + (_flat[found.Id].Color == _flat[i].Color && _flat[found.Id].Shaded == _flat[i].Shaded ? 0 : 1)));
                    layerOf[i] = layer;
                    placed.Insert(boxes[i], i);
                    if (!layers.TryGetValue(layer, out var colors)) layers.Add(layer, colors = new Dictionary<(Color, bool), List<Mesh>>());
                    ListOf(colors, (_flat[i].Color, _flat[i].Shaded)).Add(flat[i]);
                }
            // A material that gives light itself looks exactly like the color on the map, without any shading
            return layers.Values.SelectMany(l => l).Select(l => (Join(l.Value), l.Key.Shaded ? new DisplayMaterial(l.Key.Color) : new DisplayMaterial(Color.Black) { Emission = l.Key.Color, BackEmission = l.Key.Color, Specular = Color.Black, BackSpecular = Color.Black })).ToList();
        }

        private static BoundingBox FromAbove(BoundingBox box) => new BoundingBox(box.Min.X, box.Min.Y, 0, box.Max.X, box.Max.Y, 0);

        private static Mesh Join(IEnumerable<Mesh> meshes)
        {
            var all = new Mesh();
            all.Vertices.UseDoublePrecisionVertices = true;   // map coordinates are too large for single precision
            // A mesh without normals would be black.  Only a copy gets them, because the mesh belongs to another component
            all.Append(meshes.Select(m =>
            {
                if (m.Normals.Count == m.Vertices.Count) return m;
                var copy = m.DuplicateMesh();
                copy.Normals.ComputeNormals();
                return copy;
            }));
            all.VertexColors.Clear();
            return all;
        }

        /// <summary>The mesh of an area or a solid, and its edges.</summary>
        /// <param name="outlineOnly">True for only the edges where a mesh ends, because on a terrain the sharp turns belong to the terrain.</param>
        private static (Mesh, List<Line>) MeshOf(IGH_GeometricGoo shape, MeshingParameters meshing, bool outlineOnly)
        {
            var edges = new List<Line>();
            if (shape is GH_Mesh m) { AddEdges(m.Value, edges, outlineOnly); return (m.Value, edges); }

            var geometry = shape.ScriptVariable() as GeometryBase;
            var brep = geometry as Brep ?? (geometry as Extrusion)?.ToBrep();
            if (brep == null) return (null, null);
            // Rhino makes meshes with single precision, so that is done near 0,0
            var origin = (Vector3d)brep.GetBoundingBox(false).Min;
            brep = brep.DuplicateBrep();
            brep.Translate(-origin);
            var faces = Mesh.CreateFromBrep(brep, meshing ?? MeshingParameters.FastRenderMesh);
            if (faces == null || faces.Length == 0) return (null, null);
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            mesh.Append(faces);
            mesh.Translate(origin);
            foreach (var edge in brep.Edges)
            {
                if (edge.TrimCount > 1 && edge.AdjacentFaces().Length == 1) continue;   // where a round face meets itself
                if (edge.IsLinear()) { edges.Add(new Line(edge.PointAtStart + origin, edge.PointAtEnd + origin)); continue; }
                var line = edge.ToPolyline(0, 0, 0.1, 0, 0, 0, 0, 0, true);
                if (line != null && line.TryGetPolyline(out var points)) edges.AddRange(points.GetSegments().Select(s => new Line(s.From + origin, s.To + origin)));
            }
            return (mesh, edges);
        }

        /// <summary>
        /// Adds the edges of a mesh where it ends or makes a sharp turn.  Faces with a sharp edge between them don't share corners, so they are matched by
        /// position.
        /// </summary>
        private static void AddEdges(Mesh mesh, List<Line> edges, bool outlineOnly)
        {
            var open = new Dictionary<(Point3d, Point3d), Vector3d>();
            foreach (var f in mesh.Faces)
            {
                var c = f.IsQuad ? new[] { f.A, f.B, f.C, f.D } : new[] { f.A, f.B, f.C };
                var p = c.Select(i => mesh.Vertices.Point3dAt(i)).ToArray();
                var normal = Vector3d.CrossProduct(p[2] - p[0], p[p.Length - 1] - p[1]);
                if (!normal.Unitize()) continue;
                for (int i = 0; i < p.Length; i++)
                {
                    Point3d a = p[i], b = p[(i + 1) % p.Length];
                    // The neighbor has the same side the other way around
                    if (!open.Remove((b, a), out var other)) { open[(a, b)] = normal; continue; }
                    if (!outlineOnly && normal * other < Sharp) edges.Add(new Line(a, b));
                }
            }
            edges.AddRange(open.Keys.Select(k => new Line(k.Item1, k.Item2)));
        }
    }
}
