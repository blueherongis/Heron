# Point clouds in Heron

This folder holds the code behind Heron's point cloud components. The components themselves are small. Most of the work happens here.

All of these components are in the **Point Cloud** panel of Heron's tab, in three groups:

| Group | Component | What it does |
|---|---|---|
| 1. Import and export | Import LAZ | Reads a LAS or LAZ file into Rhino point clouds, placed in the model with HeronSRS and the EarthAnchorPoint |
| | Import LAZ Lite | The same, but keeps the file's own coordinates. It needs no Rhino document, so it also runs headless. |
| | Export LAZ | Writes a point cloud to a LAZ file |
| 2. Working with point clouds | Color Point Cloud | Colors a point cloud by elevation, intensity, classification and so on |
| | Point Cloud LAS Info | Shows the LAS data a point cloud carries, also after it was baked and referenced back from Rhino |
| 3. LAStools | Las Info | Runs lasinfo from LAStools, and gives the file's extents |
| | Las2Las | Runs las2las from LAStools with any options |
| | Las2Las Clip | Copies the points inside a boundary into a new file, losing nothing |

Their code is in `Components/Point Cloud`, one file per component, named after its class (for example `ImportLAZ.cs`).

## The files in this folder

| File | What it holds |
|---|---|
| `ImportLazBase.cs` | Everything Import LAZ and Import LAZ Lite do. The two components only differ in `PlaceWithEap`. |
| `LasParallelReader.cs` | Reads a file on several threads at once, and hands the results back in file order |
| `LasCloudData.cs` | Turns points into a Rhino point cloud (`LasPointBuffer`), and stores and reads the LAS data kept in the cloud (`LasCloudData`) |
| `LasCloudWriter.cs` | Writes a cloud and its LAS data back to a LAS or LAZ file |
| `LasClipCore.cs` | The clip behind Las2Las Clip, and the point-in-outline test used by the imports (`RingTester`) |
| `LasBoundary.cs` | Turns the boundary and height range inputs into plain numbers that every thread can test quickly |
| `LasTools.cs` | Runs the LAStools programs, and runs any long job in the background (`LasToolsRuns`) |

Two libraries do the heavy lifting:

- **LASzip.Net** reads and writes LAS and LAZ files.
- **GDAL** reprojects coordinates.

## How an import works

1. **Before Run.** `SolveInstance` reads only the file's header, which takes a moment even for a huge file. Info, SRS and Extents show straight away, and Zoom Extents works.
2. **Run.** `SolveInstance` asks `LasToolsRuns.Get` for the result. The first time, there is none, so it starts `Import` on a background thread and returns at once. Grasshopper stays usable, and the component shows "Running...".
3. **Reading.** `LasParallelReader` splits the file into blocks of about 200,000 points and gives them to up to 8 threads. Each thread:
   - reads its block,
   - skips points outside the boundary or not in the classes to keep,
   - puts the rest in a `LasPointBuffer` (one per class when splitting).

   With Import LAZ, each block is also reprojected to HeronSRS and moved into the model before the boundary test.
4. **Point clouds.** Each buffer becomes one Rhino point cloud, made from arrays in one call, which is far faster than adding points one at a time.
5. **Done.** When the background work finishes, the component is solved again. This time `LasToolsRuns.Get` hands back the finished clouds, and `SolveInstance` puts them in the outputs.

If any input changes while it runs, the old import is cancelled and a new one starts. That's what the "key" in `SolveInstance` is for: it describes every input that affects the result.

## What a point cloud carries

A Rhino point cloud holds, for each point:

- a location,
- a color,
- a normal,
- one number called the point value.

Each cloud also has a **user dictionary**, which can hold anything. Rhino keeps it when the cloud is copied, saved in a .3dm file or passed between components. Heron keeps the LAS data there, under the name `HeronLAS`.

- **Always:** the file's details. That's the version, point format, scale, offset, the VLRs and the SRS.
- **With Keep LAS Data on:** every point's LAS data. That's classification, intensity, returns, GPS time, 16-bit colors, scan angle and so on, with one list per field and one entry per point.
- **From Import LAZ only:** how the points were placed in the model, so Export LAZ can undo it.

### Point IDs

Rhino reorders the remaining points when some are removed, so a point's position in the cloud can't be used to find its LAS data. Instead, with Keep LAS Data on, each point's value is its **ID**, a long whole number:

```
850920 0000012345
└tag─┘ └position─┘
```

- The **position** says where the point's data is in the lists.
- The **tag** is made at random for each cloud, so points from a different cloud (after merging two clouds, say) can be told apart.

Rhino keeps point values with their points through removing, cropping and copying, so the IDs still find each point's data. That's done by `LasCloudData.Get`.

The data stays with the cloud when it's baked, saved in a .3dm file and opened again. Rhino's Properties panel doesn't show a cloud's user dictionary, so use **Point Cloud LAS Info** to see it: reference the baked cloud in Grasshopper with a Point Cloud parameter.

Without Keep LAS Data, the point value is the intensity instead.

## How an export works

Export LAZ checks what the cloud carries:

- **Placed by Import LAZ:** the points are moved back out of the model with the placement stored in the cloud, then reprojected to the original file's SRS, or to the SRS given.
- **Has LAS data:** `LasCloudWriter` writes a file with the same point format, scale, offset and VLRs, and every point's own data. It finds each point's data from its ID.
  - Points without data (from another cloud) are written with their location and color only, with a warning.
- **No LAS data:** the original export writes each point's location, color and intensity.

## Coordinates and the EarthAnchorPoint

- **Import LAZ Lite** keeps the file's own coordinates, for example Oregon LCC or UTM, often hundreds of thousands of meters from Rhino's origin.
- **Import LAZ** places the points the way Import Vector places vector data:
  1. Reproject from the file's SRS to HeronSRS with GDAL.
  2. Convert heights to HeronSRS's units. Some files keep heights in US feet even when x and y are in meters.
  3. Move and turn the points with the EarthAnchorPoint's transform (`Convert.GetUserSRSToHeronSRSTransform`).

If the EarthAnchorPoint isn't set, Run sets it to the center of the file's extents, so the points land around Rhino's origin. Point clouds far from the origin can display with jitter.

Las Info's **Model Extents** output shows where Import LAZ will place a file. Use it to draw a boundary for Import LAZ, since that component's boundary is in model coordinates.

## Speed notes

Each of these choices made a measurable difference on files of 15 to 21 million points:

- **Several threads.** LAZ files are compressed in chunks that can be unpacked separately, so each thread opens its own reader and unpacks its own blocks.
- **Arrays, not lists.** `PointCloud.AddRange` copies arrays in one go but adds list items one at a time.
- **Colors made once.** Making a `System.Drawing.Color` is slow in Rhino for Mac, so each distinct color is made once and reused.
- **Plain numbers on worker threads.** Boundaries are turned into numbers (`LasBoundary`) before reading starts, so worker threads never touch Rhino objects.
