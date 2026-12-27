# Credit your data

Most map services ask you to credit them when you show their data. In this tutorial you drape imagery over Half Dome, and
[Attribution](../components/attribution.md) collects the credits and draws them in the Rhino viewport.

![Half Dome with four different maps draped over it: Esri World Imagery, USGS Topo, OpenStreetMap and OpenTopoMap. The credits
along the bottom of the viewport change with each one](../assets/tutorials/credit-your-data.webp){ .canvas }

[Download the Grasshopper file](credit-your-data.gh){ .md-button .md-button--primary download="credit-your-data.gh" }

It uses free data, so you don't need an account or a key.

[![The Grasshopper definition, in four groups: Location, Imagery, Terrain and
Credits](../assets/tutorials/credit-your-data-definition.png){ .canvas }](../assets/tutorials/credit-your-data-definition-large.png)

<small>Click the picture to enlarge it.</small>

## 1. Set the location

Start with a Rhino file in **meters**, then open the Grasshopper file.

Turn on **Set EAP**. [Set EarthAnchorPoint](../components/set-earthanchorpoint.md) puts Rhino's origin on Half Dome, in
Yosemite, and [Set SRS](../components/set-spatial-reference-system.md) makes Heron work in UTM coordinates, `EPSG:32611`.

## 2. Download the imagery

Turn on **Run** in the Imagery group. [Slippy Raster](../components/slippy-raster.md) downloads a picture of the 4 × 4 km
inside the rectangle. **Service** chooses where it comes from.

## 3. Download the terrain

Turn on **Run** in the Terrain group. [AWS Topography](../components/aws-topography.md) downloads the terrain and drapes the
picture over it.

## 4. Gather the credits

Slippy Raster and AWS Topography both have an **attribution** output, with the credits for what they downloaded. Connect them
all to one Attribution component. It lists each credit once, even when several components give the same one.

The credits show up in a corner of every Rhino viewport. Turn off **Show** to hide them.

In your own files, you don't have to connect the wires yourself. Right-click Attribution and choose **Gather Attribution
outputs** to connect every one on the canvas.

## 5. Try it

- **Change Service.** The credits change with the map, as in the picture at the top:

    | Service | Credits, with the terrain's two |
    |---|---|
    | ESRI ArcGIS World Imagery | 4 |
    | USGS Topo | 9 |
    | OSM Basemap | 3 |
    | OpenTopoMap | 4 |

- **Drag Corner.** `0` is bottom left, `1` bottom right, `2` top left and `3` top right.
- **Use the text elsewhere.** The **credits** output has everything in one line, ready for a caption or a drawing.

Google and Cesium ion also ask for their logo. When you use their components, Attribution draws the logo next to the
credits. For Mapbox it draws the name as a stand-in. The **logoImages** output has the logos to use elsewhere.

<small>Terrain Tiles on AWS (Mapzen/Tilezen). United States 3DEP (formerly NED) and global GMTED2010 and SRTM terrain data
courtesy of the U.S. Geological Survey. Esri World Imagery: Esri, Vantor, Earthstar Geographics, and the GIS User Community;
Powered by Esri. USGS Topo: USGS The National Map. OpenStreetMap: © [OpenStreetMap
contributors](https://www.openstreetmap.org/copyright). OpenTopoMap: map data © OpenStreetMap contributors, SRTM; map style ©
[OpenTopoMap](https://opentopomap.org) (CC-BY-SA).</small>
