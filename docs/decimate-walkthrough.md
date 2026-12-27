# How Decimate Topography works

Decimate Topography makes a lighter copy of a topography mesh. Inside the keep regions it keeps every point. Away from them it keeps fewer and fewer points, choosing the ones the terrain needs most. This page walks through how it does that, step by step, and shows where each step is in the code.

The code is in three files:

| File | What it does |
|---|---|
| `Heron/Components/Utilities/DecimateTopography.cs` | The Grasshopper component: reads the inputs, starts the background job, shows progress and results. |
| `Heron/Topography/TopographyDecimator.cs` | The job: tolerances from the keep regions, the outline, building the new mesh. |
| `Heron/Topography/TerrainSimplifier.cs` | The core: choosing the points and triangulating them. It knows nothing about Rhino. |

---

## Part 1. The idea

### What it replaces

The old Decimate Topography From Point drew distance bands around one point. In each band it threw away a share of the vertices at random, then triangulated whatever was left. Because the choice was random, it could drop the top of a ridge and keep a point in the middle of a flat field. It also ran on Grasshopper's own thread, so Rhino froze until it finished.

### Greedy insertion

The new component works the other way round. Instead of removing points, it starts with almost nothing and adds points back, always the one that is most needed.

This method was published by Michael Garland and Paul Heckbert in 1995 ("Fast Polygonal Approximation of Terrains and Height Fields"). It is one of the standard ways GIS software simplifies terrain. In outline:

1. Start with a very simple surface: just the outline of the terrain, triangulated.
2. For every original point, measure how far the surface misses it, straight up or down. That distance is the point's **error**.
3. Add the point with the largest error to the surface, and re-triangulate around it.
4. Measure again, and repeat, until every original point is within the **tolerance**.

Ridges, banks, building pads and breaks of slope are where a simple surface misses by the most, so they come back first. Flat ground is missed by almost nothing, so it never needs many points and ends up as large triangles. Every point in the result is an original point at its original height. Nothing is moved or averaged.

### A worked example in one dimension

The surface is made of triangles, but the idea is easiest to see on a cross-section: a line of 9 points across a small hill, with heights in meters.

```
x:  0   1   2   3   4   5   6   7   8
z:  0   0   1   4   6   4   1   0   0
```

Take a tolerance of 0.5 m.

**Start.** Keep the two ends, x = 0 and x = 8. The "surface" is a straight line at height 0, and it misses the hilltop (x = 4) by 6 m. That is the largest error, so x = 4 goes in.

**Second round.** The surface now runs from (0, 0) up to (4, 6) and down to (8, 0). On the left half the line rises 1.5 m per step, so it misses each point by:

| x | the line's height | real height | error |
|---|---|---|---|
| 1 | 1.5 | 0 | 1.5 |
| 2 | 3.0 | 1 | **2.0** |
| 3 | 4.5 | 4 | 0.5 |

The worst is x = 2, missed by 2 m, so it goes in. The right half mirrors this, and x = 6 goes in too.

**Third round.** From (0, 0) to (2, 1), the line is at 0.5 at x = 1, and the real height is 0. The error is 0.5, which is within tolerance. From (2, 1) to (4, 6), the line is at 3.5 at x = 3, and the real height is 4. The error is again 0.5, within tolerance. The same holds on the right. Nothing is left above tolerance, so it stops.

**Result:** 5 of the 9 points (x = 0, 2, 4, 6, 8). The flat toe at x = 1 and x = 7 was dropped because it is nearly flat. x = 3 and x = 5 were dropped because the slope there is almost straight. The hilltop and the two places where the slope bends were kept.

On a real mesh the same thing happens in two dimensions. Segments become triangles, and "the line's height at x" becomes "the triangle's height at this point's x and y". That is the method's whole idea. Parts 2–5 are about doing it quickly for millions of points.

### Different tolerances in different places

In the example the tolerance was the same everywhere. In the component, each point gets its **own** tolerance, and the test becomes "error ÷ the point's tolerance". The point with the largest ratio goes in next, and the work stops when no ratio is over 1.

- **Inside a keep region**, the tolerance is "always keep", so every point there goes in.
- **Just outside a region**, the tolerance is the *Tolerance* input (0.1 m by default).
- **Farther out**, it grows steadily to *Max Tolerance* (2 m by default) at the *Falloff Distance* (500 m by default). It stays there beyond that.

So detail fades out smoothly with distance, with no bands. With several regions, each point goes by the nearest one. Part 3 covers how this is worked out.

---

## Part 2. The building blocks

*(In `TerrainSimplifier.cs`.)*

Making the example fast for millions of points takes four things:

1. **A triangulation that can take one point at a time.** It is a Delaunay triangulation, the one with the "fattest" triangles, so there are no slivers.
2. **For every point not yet added, the triangle it lies in.** That way its error can be measured.
3. **For every triangle, its worst point.**
4. **A queue that always hands over the worst triangle next.**

### How triangles are stored

There are no Rhino objects here, just plain arrays (`_v`, `_nb`). For triangle number `t`:

- `_v[3t]`, `_v[3t+1]` and `_v[3t+2]` are its three corners, counter-clockwise seen from above.
- `_nb[3t+k]` is the neighboring triangle across from corner `k`, or −1 at the edge.

When a triangle is removed, its slot number goes on a `_free` stack and is reused. Arrays like these are much faster than lists of objects, and they create no garbage for .NET to clean up while it works.

### Which triangle each point is in

Each triangle keeps a list of the original points that lie inside it and haven't been added yet. The list is chained through arrays: `_head[t]` is the first point and `_next[p]` the one after `p`. When a triangle is replaced, its points are handed to the new triangles that cover it (step 4 of `Insert`, below). So a point never has to be searched for.

### The error of a point

`Error(t, p)` finds the height of triangle `t`'s flat plane at point `p`'s x and y, and subtracts it from `p`'s real height. The plane's height comes from **barycentric weights**: how close `p` is to each corner, measured with triangle areas. `Orient(a, b, c)` gives twice the signed area of a triangle seen from above, so the weights are ratios of `Orient` values.

### The queue

`Rank(t)` looks through triangle `t`'s points and finds the one with the largest error ÷ tolerance. If that is over 1, it puts the triangle in a `PriorityQueue`, a .NET collection that always gives back the item with the highest priority.

Triangles change all the time, so an entry in the queue can go out of date. Each triangle carries a version number (`_version`) that goes up whenever the triangle changes. An entry whose version no longer matches is skipped when it comes out. This is called "lazy deletion", and it is much cheaper than finding and removing old entries.

### Adding one point: `Insert(p)`

This uses the **Bowyer–Watson** method, the standard way to add a point to a Delaunay triangulation:

1. **Find the cavity.** Start from the triangle that holds `p`. Spread to every neighbor whose circumcircle (the circle through its three corners) contains `p`, using the test `InCircle`. Those triangles are no longer Delaunay once `p` is added.
2. **Check the cavity's shape.** `p` must be able to "see" every edge of the cavity's rim, or the new triangles would overlap. Rounding can break this on very regular grids, where many points lie on the same circle. When that happens, the offending triangle is put back.
3. **Fill the hole** with a fan of new triangles, one from `p` to each rim edge, and link them to their neighbors.
4. **Hand over the points** of the removed triangles to whichever new triangle each lies in, and free the old slots.
5. **Rank** each new triangle, so its worst point goes in the queue.

### The main loop: `Run`

1. Add every "always keep" point (keep regions and the simplified outline), in shuffled order. Delaunay triangulations build much faster in random order than in grid order.
2. Then, as long as the queue's front entry has a ratio over 1, add that triangle's worst point.

At the start, four extra corners are placed far outside the terrain, so the first two triangles hold every point. Triangles that use them are left out of the result.

---

## Part 3. Keep regions, falloff and the outline

*(In `TopographyDecimator.cs`.)*

### Tolerances

`Tolerances` gives each vertex its tolerance:

- Distances are measured **from above** (x and y only), so a region's height doesn't matter.
- **Inside a closed region** (`Inside`, which counts how many of the region's edges a line to the right crosses), the tolerance is −1, meaning "always keep".
- **Elsewhere**, it is `Tolerance + (MaxTolerance − Tolerance) × distance ÷ Falloff`, capped at MaxTolerance. The distance is to the nearest region's edge (`DistanceToPolyline`).
- **The Falloff Curve**, if given, changes how the tolerance climbs across the Falloff Distance. Its left end stands for the region's edge and its right end for the Falloff Distance; its bottom stands for Tolerance and its top for Max Tolerance. The component reads it into a table of 257 heights (`FalloffShape`), and `Shape` looks each distance up in that table instead of using a straight line. On the test file, a curve that stays low until 70% of the way kept 7.1% of the points instead of 4.7%, and the average error dropped from 0.33 m to 0.25 m.
- **Open curves and points** have no inside. Detail is finest right at them and fades outward.

Two shortcuts keep this quick for millions of vertices. A region whose bounding box is already too far away is skipped. The vertices are also split across the processor's cores (`Parallel.For`), since each one is worked out on its own.

### The outline

The edge of the mesh needs care. Without it, the triangulation could cut corners off the outline. Keeping every outline point is safe but wasteful: on a 2.5-million-point mesh the outline has 6,000 points, often more than the rest of the result.

So `SimplifyOutline` simplifies each outline loop (the outer edge and the edge of any hole) with the **Douglas–Peucker** method, a 1-D cousin of greedy insertion:

1. Between two kept points, find the point that strays farthest from the straight line joining them, in plan or in height, compared with its tolerance.
2. If it strays more than its tolerance, keep it and repeat on both halves.

**Texture coordinates and vertex colors** go with the points that are kept, so an image draped on the Topography Mesh still lines up on the decimated one. The **Image** input drapes it in the preview and when baked, using the same DrapedImage code as AWS, Mapbox and Import Topography; an **Image Frame** is only needed if the mesh has no texture coordinates.

With **Keep Outline** on, this step is skipped and every outline point is kept, for meshes that must meet a neighbor exactly (tiles side by side). On the Matterhorn test this keeps 4,832 outline points instead of 190.

Kept outline points are marked "always keep". The others become ordinary points and can come back if the surface needs them. On the test mesh, 6,368 outline points became 1,285, or just 82 to 108 with keep regions, where the far edges have a looser tolerance.

### Building the new mesh

`BuildMesh` makes the Rhino mesh from the kept points and triangles. It carries over vertex colors and texture coordinates when the original has them.

A Delaunay triangulation covers everything inside its outermost points, like a rubber band stretched round them. So it also fills bays and holes in the outline. Each triangle that could span one (at least two corners on the outline) is tested: is its middle over the original mesh? If not, it is left out. On an L-shaped test mesh this removed the 286 triangles that filled the inside corner.

---

## Part 4. Staying responsive, and staying fast

### Running in the background

The component uses the same `BackgroundJobs` helper as the download components:

1. Each solve makes a **key** from everything that affects the result: a checksum of the mesh (its vertices and faces), the tolerances, the Falloff Curve and the regions. The checksum (`MeshKey`) is Rhino's own `GeometryBase.DataCRC`, a CRC (cyclic redundancy check) of the whole mesh, with the vertex and face counts in front; on 2.5 million points it takes about 0.17 s.
2. If a finished job has that key, its mesh is output straight away.
3. If none does, a job starts on a background thread, and the component shows its progress ("Points kept: 120,000…").
4. If the inputs change while it runs, the old job is cancelled and a new one starts.

### The progress preview

The component's right-click menu has **Show Progress Preview**, off by default and saved with the file. When it is on, the surface so far is drawn in the viewport while the job runs.

- **When a preview is made.** The simplifier reports progress every 4,096 points, between two insertions, when its triangles are complete. At those moments `TopographyDecimator.Run` may make a preview.
- **Building it.** `PreviewMesh` builds a plain Rhino mesh from the current points and triangles, on the background thread.
- **Showing it.** The component keeps the latest preview of each running job and draws it (`DrawViewportMeshes` and `DrawViewportWires`). A preview is never an output, so nothing downstream recalculates.
- **How often.** At most once a second. If making a preview takes longer than a third of a second, it waits three times that long before the next one, so previews never take more than about a quarter of the time. On the 2.5-million-point test the preview made no measurable difference to the time (18.5 s with it, 18.7 s without).
- **Turning it off mid-run.** The menu toggle is read afresh each time, so it works while a job is running.

The simplifier checks for cancellation every 4,096 points, so a cancelled job stops almost at once. In the tests, the longest pause in Rhino's interface during a job was 0.2 s.

### Four speed fixes found in testing

1. **Seed points.** At first, a million-point terrain took 9 s instead of 1 s. The first triangles between the outline and the keep regions were long slivers, each holding hundreds of thousands of points, and every addition sorted through them again. Now a light, even scatter of points (one per 2,000, from a coarse grid; `Seeds`) goes in with the "always keep" points, so every triangle starts small. The price is that these few points are always kept, so even flat ground has a point about every grid cell.
2. **The edge lookup.** Finding the outline means counting which edges only one face uses, with a dictionary keyed by the edge's two vertex numbers. .NET's own hash for such a key gave the same few values for every edge of a grid, and on the 2.5-million-point test mesh it never finished. A well-mixed hash (`MixedLongComparer`) fixed it: 0.5 s.
3. **macOS App Nap.** When Rhino isn't the app in front, or the screen is locked, macOS lowers its priority to the lowest level, and background work ran about 25 times slower (125 s instead of 5 s). `MacActivity.cs` now tells macOS that Rhino is busy for the user while any Heron background job runs. That covers the download components too. On Windows it does nothing.
4. **Testing for bays only where needed.** Testing every triangle took 3 s, so now only triangles with two or more outline corners are tested.

### Measured on the Mac

AWS Topography of San Francisco, 6 × 6 km at zoom 14: 2.5 million points.

| Settings | Points kept | Time |
|---|---|---|
| No regions, defaults (0.1 m everywhere) | 349,008 (13.8%) | 9.7 s |
| One 600 m box, defaults | 38,468 (1.5%) | 4.8 s |
| A box, a circle and a point; Max Tolerance 3 m, Falloff 1,000 m | 50,791 (2.0%) | 5.1 s |
| L-shaped mesh (one quarter cut away), no regions | 286,295 of 1.9 million | 7.2 s |

In every run, every point inside the regions was kept, and no point was missed by more than its tolerance.

---

## Part 5. Choices, alternatives and limits

### Why greedy insertion

| Method | Why not |
|---|---|
| Random thinning (the old component) | Keeps and drops points without looking at the terrain. |
| Grid-based levels of detail (quadtrees, or the "right-triangulated" meshes used for map tiles) | Very fast, but they only work on perfect grids, and their triangles follow the grid rather than the ridges. |
| Edge collapse with quadric error (the "Quadric Edge Collapse" in mesh tools) | Excellent for 3D models, but it moves points to new positions and treats the terrain as a general 3D shape. Greedy insertion keeps original points at their true heights, and measures error straight up and down, the way topography is judged. |

### Limits to know about

- **Triangles inside keep regions are re-made.** Every original point is kept, but a grid's squares may be split along the other diagonal. (Agreed on 2026-12-26.)
- **Error is measured at the original points only.** Between them, the new surface can differ a little more on very rough ground.
- **Seed points are always kept**, about one in 2,000 points.
- **The outline may move inward or outward** by up to its tolerance in plan where it was simplified. Inside keep regions it is exact, and with Keep Outline on it is exact everywhere.
- **Bays and holes:** only triangles with two or more outline corners are tested, so a very narrow notch could, rarely, be bridged.
- **Regions are seen from above.** A keep region's height is ignored, and only the shape of the Falloff Curve counts.
- **The first progress preview** comes after the first 4,096 points, which can be several seconds into a large job.

### Further reading

- Garland and Heckbert, "Fast Polygonal Approximation of Terrains and Height Fields" (1995): the method.
- Bowyer (1981) and Watson (1981): adding a point to a Delaunay triangulation.
- de Berg et al., *Computational Geometry: Algorithms and Applications*, chapter 9: Delaunay triangulation and randomized insertion.
- Douglas and Peucker (1973): line simplification.
