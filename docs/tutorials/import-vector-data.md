# Import buildings at true size and true north

Map data often comes in longitude and latitude, but Rhino works in flat meters. In this tutorial you import buildings with
[Import Vector](../components/import-vector.md), and choose a coordinate system in
[Set SRS](../components/set-spatial-reference-system.md) that keeps them at their true size, with north pointing up.

![Building footprints in downtown San Francisco from above, with the Transamerica Pyramid in red, in five coordinate systems.
San Francisco CS13 is the best, with size off by 0.001% and north by 0.03 degrees. In Web Mercator everything is 26% too
big](../assets/tutorials/import-vector-data.webp){ .canvas }

[Download the Grasshopper file](import-vector-data.gh){ .md-button .md-button--primary download="import-vector-data.gh" }
[Download the buildings](san-francisco-buildings.geojson){ .md-button .md-button--primary download="san-francisco-buildings.geojson" }

You don't need an account or a key. The buildings are a 1 MB GeoJSON file.

[![The Grasshopper definition, in two groups: Location and
Buildings](../assets/tutorials/import-vector-data-definition.png){ .canvas }](../assets/tutorials/import-vector-data-definition-large.png)

<small>Click the picture to enlarge it.</small>

## 1. Set the location and coordinate system

Start with a Rhino file in **meters**, then open the Grasshopper file.

Turn on **Set EAP**. [Set EarthAnchorPoint](../components/set-earthanchorpoint.md) puts Rhino's origin at the Transamerica
Pyramid, in San Francisco.

**SRS** chooses the coordinate system Heron works in. It starts on UTM zone 10N, `EPSG:26910`, which is made for this part of
the world.

## 2. Import the buildings

Right-click **File Path**, choose **Select one existing file**, and pick the `san-francisco-buildings.geojson` you downloaded.

Import Vector reads the file's own coordinate system, here longitude and latitude, and converts the buildings to the one in
Set SRS. It only imports the buildings that touch the rectangle: 496 of the 1,762 in the file. It reads shapefiles (`.shp`),
OpenStreetMap files and geodatabases (`.gdb`) in the same way.

The information stored with each building comes along too. **fields** has the names, and **values** has one list for each
building, in the same order.

## 3. Compare coordinate systems

Choose **Web Mercator** in **SRS**, then click **Update**. Set SRS only tells the other Heron components about a change when
you click it.

The real buildings haven't changed, but in Rhino they are now too big. Every coordinate system flattens the round Earth in its
own way. Some stretch it, and some turn it, so that straight up in Rhino isn't quite true north.

This is how the Transamerica Pyramid comes in with each one:

| SRS | Width of its base | Size is off by | True north is off by |
|---|---|---|---|
| **San Francisco CS13, `EPSG:7131`** | 54.05 m | **0.001%** | **0.03°** |
| California zone 3, `EPSG:2227` | 54.05 m | 0.01% | 1.2° |
| UTM zone 10N, `EPSG:26910` | 54.03 m | 0.04% | 0.4° |
| WGS84, `EPSG:4326` | 53.92 m | 0.2% | 0° |
| Web Mercator, `EPSG:3857` | 68.32 m | 26% | 0° |

These errors come from the coordinate system alone. They compare the building in Rhino with the same outline measured along the
curved surface of the Earth, from its longitudes and latitudes. How closely the city's outline follows the real building is a
separate question.

**San Francisco CS13 is the best choice here.** It was made for the city alone, so it has the truest size, and its north is
off by only 5 cm over 100 m. In California zone 3 that is about 2 m, and in UTM about 60 cm.

For your own site:

1. **Look for a system made for your city or county.** It is often the best for both size and north. You can search for one at
   [epsg.io](https://epsg.io).
2. **Otherwise, use your UTM zone.** There is one for almost any place on Earth. Size is never off by more than about 0.1%
   inside the zone. North is best near the middle of the zone, and turns more toward its edges and away from the equator.
3. **Don't measure in Web Mercator.** It is made for web maps. It is only true to size at the equator, and stretches more the
   farther you go from it.

WGS84 is longitude and latitude, in degrees, and it is what Heron uses until you choose something else. Heron turns the degrees
into meters around the point you gave Set EAP. That works well close to that point, and gets less accurate farther away.

California zone 3 is measured in feet, but Heron converts it to your Rhino file's units.

## 4. Try it

- **Make the rectangle bigger.** Change both panels to `-600 To 600` for most of the buildings in the file. It takes longer.
- **Use your own data.** Pick your file in **File Path**, and change **LAT** and **LON** to a point near it. Then choose an SRS
  made for that place.
- **Use your file's own SRS.** Right-click Import Vector and choose **Set Heron SRS to this data's SRS**. This disconnects the
  list from Set SRS, so the list doesn't change it back.

For heights above sea level and vertical datums, see the [datums primer](../datums-primer.md).

<small>Building footprints: [City and County of San Francisco](https://data.sfgov.org/d/ynuv-fyni), Public Domain Dedication and
License. This file is a small part of the data, with only the lot number and height kept.</small>
