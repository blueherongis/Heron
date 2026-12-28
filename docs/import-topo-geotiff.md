# How Import Topo reads a GeoTIFF

[Import Topo](components/import-topo.md) turns an elevation file into a terrain mesh. This page explains where the mesh points
go, why the mesh stops just inside the file's edge, and how to join neighboring files without a gap.

## The short version

- Each pixel's height is placed at the **center** of the pixel. Before v0.6.1, it was at the upper left corner.
- Terrain in models made before v0.6.1 moves by half a pixel: 5 m east and 5 m south for a file with 10 m pixels.
- If your site crosses several files, connect them all to **one** Import Topo. It joins them without a gap.

## A pixel is a small square

An elevation GeoTIFF is a picture where each pixel holds a height instead of a color. With 10 m pixels, each height stands for a
10 m by 10 m square of ground.

The file also says where the picture goes on the map: the position of the **upper left corner of the first pixel**, and the size
of a pixel. GDAL, the library Heron uses to read these files, calls this the
[geotransform](https://gdal.org/en/stable/tutorials/geotransforms_tut.html).

That corner is where the square starts. The height belongs to the whole square, so the best single place for it is the middle,
half a pixel to the right and half a pixel down.

![Before v0.6.1: the mesh points sit on the upper left corners of the pixels. From v0.6.1: they sit in the middle of the
pixels](assets/guides/topo-pixel-centers.svg){ .canvas }

Before v0.6.1, Import Topo put the heights at the corners, so the whole terrain sat half a pixel too far north and west.

### Pixel is area, pixel is point

Some GeoTIFFs are marked *pixel is area* and others *pixel is point*. In the second kind, the position in the file is the
pixel's center instead of its corner. You don't need to check: GDAL adjusts for it when it opens the file, so Import Topo
places both kinds correctly. GDAL describes this in
[RFC 33](https://gdal.org/en/stable/development/rfc/rfc33_gtiff_pixelispoint.html), and the USGS has a
[drawing of the two](https://www.usgs.gov/media/images/differences-between-pixel-area-and-pixel-point-designations).

## Why the mesh stops short of the file's edge

The outermost heights are half a pixel inside the file, so that is where the mesh ends. Heron doesn't make up heights beyond
them.

- **No boundary, or one that reaches the edge of the file:** the terrain ends half a pixel inside the file.
- **A boundary inside the file:** the terrain ends exactly on the boundary. Heights along it are worked out from the pixels on
  both sides.

## Joining several files

Elevation data often comes as tiles, and a site rarely fits in just one. In this picture from GDAL's terrain tutorial, the green
area needs four files:

![A green area drawn over a grid of elevation tiles, crossing four of them](assets/guides/gdal-tiles-boundary.png){ .canvas }

<small>Picture: [Working with a Digital Terrain Model](https://gdal.org/en/stable/tutorials/raster_dtm_tut.html), GDAL
documentation, [MIT license](https://github.com/OSGeo/gdal/blob/master/LICENSE.TXT).</small>

If you import each tile with its own Import Topo, each mesh stops at its own last pixel centers. Between tiles that only touch,
that leaves a gap one pixel wide. Connect all the files to one Import Topo instead, and the mesh runs straight across.

![Two components leave a gap one pixel wide between the files. One component with both files leaves no
gap](assets/guides/topo-joined-tiles.svg){ .canvas }

1. Download every tile your boundary touches.
2. Put all the file paths in one list, and connect it to **topoFile**.
3. Connect your boundary.

Behind the scenes, GDAL makes a
[virtual mosaic](https://gdal.org/en/stable/programs/gdalbuildvrt.html): one large picture that points to your files without
copying them. Where files overlap, the last one in the list is used.

- **Different coordinate systems:** the first file in the list sets the coordinate system and pixel size. From v0.6.1, the other
  files are converted to match it, and a message names each one. Before v0.6.1, they were left out without a message.
- **Different pixel sizes, same coordinate system:** the whole mesh uses the average size.
- **Files that can't be joined:** a warning names any file that is left out. This happens when a file doesn't say which coordinate
  system it uses, or when its heights use a different vertical datum or unit than the first file. The
  [datums primer](datums-primer.md) explains vertical datums.

You need Heron v0.5.0 or newer for this. Before v0.5.0, tiles had to be merged in another program first.

## If you see "One or more boundaries may be outside the bounds of the topo dataset"

The boundary isn't completely inside the file. The usual causes are:

- **It crosses into the next tile.** Add the neighboring files to the list.
- **You have the wrong tile.** Right-click Import Topo and turn off **Clip topography to boundary** to see where the file really
  is. Large files can take a while.
- **The location is wrong.** Check the EarthAnchorPoint in [Set EAP](components/set-earthanchorpoint.md).

## What to do with a model made before v0.6.1

- **Import Topo** uses the new positions the next time it runs. Replace any terrain you baked before v0.6.1, because old and new pieces
  won't line up.
- **Import Topo Lite** marked OLD keeps the old positions. Replace it with the current one to get the new ones.
