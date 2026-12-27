# Lighten a topography mesh

Topography meshes are often much heavier than a model needs. In this tutorial you download the Matterhorn and use
[Decimate Topography](../components/decimate-topography.md) to keep every point at the summit, while the mountain around it
gets lighter with distance.

![The Matterhorn as a mesh. As Max Tolerance rises from 1 to 60 m, the triangles away from the summit get larger, while the
summit inside the red square keeps every point](../assets/tutorials/decimate-topography.webp){ .canvas }

[Download the Grasshopper file](decimate-topography.gh){ .md-button .md-button--primary download="decimate-topography.gh" }

It uses free data from AWS, so you don't need an account or a key.

[![The Grasshopper definition, in three groups: Location, Topography and
Decimate](../assets/tutorials/decimate-topography-definition.png){ .canvas }](../assets/tutorials/decimate-topography-definition-large.png)

<small>Click the picture to enlarge it.</small>

## 1. Set the location

Start with a Rhino file in **meters**, then open the Grasshopper file.

Turn on **Set EAP**. [Set EarthAnchorPoint](../components/set-earthanchorpoint.md) puts Rhino's origin on the summit, and
[Set SRS](../components/set-spatial-reference-system.md) makes Heron work in Swiss coordinates, `EPSG:2056`.

## 2. Download the topography

Turn on **Run**. [AWS Topography](../components/aws-topography.md) downloads the 4 × 4 km inside the rectangle, about
92,000 points. It works in the background, so you can keep using Rhino.

For more detail, raise **Zoom**. Each level has about four times as many points.

## 3. Decimate it

Decimate Topography starts by itself once the mesh arrives. Its **Info** output shows the result. With the settings in the
file, 92,416 points become 5,665, which is about 6%.

Four inputs decide which points stay:

- **Keep Regions**: every point inside stays. Here it is an 800 m square around the summit.
- **Tolerance**: how far the new mesh may be from the original, up or down, at the edge of the region.
- **Max Tolerance**: the same, far away from the region.
- **Falloff**: the distance over which one becomes the other.

## 4. Try it

- **Drag Max Tolerance.** The mountain gets coarser, but the summit doesn't change, as in the picture at the top:

    | Max Tolerance | Points kept |
    |---|---|
    | 1 m | 28,224 (31%) |
    | 5 m | 9,868 (11%) |
    | 20 m | 5,665 (6%) |
    | 60 m | 4,572 (5%) |

- **Drag Falloff.** A longer distance keeps more detail around the summit.
- **Use your own region.** Replace the rectangle with any closed curve, such as your site boundary.

To see how the component chooses its points, read [How Decimate Topography works](../decimate-walkthrough.md).

<small>Terrain Tiles on AWS (Mapzen/Tilezen). Europe terrain data produced using Copernicus data and information funded by the
European Union - EU-DEM layers.</small>
