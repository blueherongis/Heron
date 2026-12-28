# Why tiles and images moved in UTM and State Plane

From v0.6.1, Heron's map tiles, images and terrain line up with your vector data, such as buildings and property lines. If you work in UTM or State Plane, they may land in a slightly different place than in an older model.

![Before v0.6.1: a street image is turned slightly against the building outlines, and the gap grows away from the anchor point. From v0.6.1:
they match everywhere](assets/guides/grid-north.svg){ .canvas }

<small>The turn is drawn much larger than it really is.</small>

## Does it affect me?

It depends on the coordinate system in [Set SRS](components/set-spatial-reference-system.md):

| Set SRS | What changes |
|---|---|
| WGS84, Heron's default | Nothing |
| UTM, State Plane or another flat grid | Tiles, images and terrain turn slightly around the EarthAnchorPoint |
| Web Mercator | Only Slippy Tiles, Mapbox Vector, Mapbox Isochrone and Google Street View move, and they move a lot |

You are most likely to notice it in models made before v0.6.1 with a Slippy or Mapbox component. They didn't follow Set
SRS, so the farther you were from the EarthAnchorPoint, the more they drifted from your vectors. Near the edge of a UTM zone,
that was about 39 m at 1 km.

## Why did it change?

There are two kinds of north:

- **True north** is the direction to the North Pole.
- **Grid north** is straight up on a flat map grid, such as UTM or State Plane.

The Earth is round and the grid is flat, so the two only agree along the middle line of each zone. At the latitude of Seattle,
they are about 2.2° apart at the edge of a UTM zone.

[Import Vector](components/import-vector.md) uses grid north, while before v0.6.1 the tile and image components used true north, or came close
to it. A few ignored Set SRS altogether. From v0.6.1, everything follows Set SRS and uses grid north. That is the usual way to work in UTM or State Plane, and your model matches survey
drawings and GIS files.

## What to do with an older model

If the Grasshopper file has components marked OLD, replace them with the current ones, because old components keep the old
placement. Then turn on **Run** again, and replace the tiles, images and terrain you baked before v0.6.1. Old and new pieces won't line up with each
other. Anything you traced over the old ones needs the same small turn around the EarthAnchorPoint.

## What if I need true north?

For a sun study, the direction of the sun depends on true north. You have two choices:

- **Set the sun's north** in Rhino to allow for the angle between the two.
- **Use a coordinate system made for your city or county.** Its grid north is often very close to true north. See
  [Import buildings at true size and true north](tutorials/import-vector-data.md).

A gap of a meter or two that stays the same everywhere has a different cause, the datum. The [datums primer](datums-primer.md)
explains it.
