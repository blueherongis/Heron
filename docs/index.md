# Heron

Heron brings GIS data into Rhino and Grasshopper: imagery, topography, building footprints, point clouds and 3D tiles,
located, scaled and cropped to your site. It is free and [open source](https://github.com/blueherongis/Heron), and it is
built on the [GDAL](https://gdal.org) libraries.

- **[Install Heron](install.md)** from Rhino's Package Manager.
- **[Browse the components](components/index.md)**, with every input and output explained.
- **[Follow a tutorial](tutorials/index.md)**, with an example file to download.
- **[Read the datums primer](datums-primer.md)** if data from different sources doesn't line up.

## How Heron places data

Most Heron components need two things:

1. **An EarthAnchorPoint**, the spot on Earth that Rhino's origin stands for. Set it with
   [Set EarthAnchorPoint](components/set-earthanchorpoint.md).
2. **A boundary**, a closed curve around the area you want. Data is clipped to it.

[Set Spatial Reference System](components/set-spatial-reference-system.md) chooses the coordinate system to work in. The
default, WGS84, is fine for most work.
