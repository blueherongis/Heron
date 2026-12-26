# Datums in Heron: a primer

Where is a point, and how high is it? It sounds simple, but every GIS file answers this against a **datum**: a reference that
the coordinates are measured from. Two files can describe the same spot with numbers that differ by a meter or two
sideways, or by tens of meters in height, simply because they use different datums.

Heron's default settings make all of this go away for most work. Read on when you are combining data from different
sources and want it to line up exactly, or when you need heights in your country's official system.

## The short version

- **Set SRS sets both.** The coordinate system you type into Set SRS sets the *horizontal* datum (for example NAD83 in
  `EPSG:26910`). A `+` and a name after it sets the *vertical* datum, the heights: `EPSG:26910+NAVD88`.
- **Leave it alone and everything still matches.** With no `+`, heights are EGM2008, a worldwide sea level. Every Heron
  component that knows its source's datum converts to it, so data from different services lines up vertically.
- **For US work, use a NAD83 system** (such as `EPSG:26910` in San Francisco, or a state plane system) if you combine USGS
  data with Google 3D Tiles. See [Horizontal datums](#horizontal-datums) for why.
- **Not sure what a file uses?** Right-click Import Topo, Import Vector, Import LAZ, REST Topo or Import 3DEP Point Cloud and
  choose *Set Heron SRS to this data's SRS* (or *Set Heron vertical datum to this data's*). Heron fills in Set SRS for you.

## Vertical datums: what "height" means

A height needs a "zero". There are three common kinds:

1. **The ellipsoid.** The Earth is modelled as a smooth, slightly squashed ball (the WGS84 ellipsoid). GPS measures
   heights above it. It's simple, but it isn't level: water doesn't flow "downhill" on it, and in San Francisco the
   ellipsoid sits about 32 m *above* sea level, so a beach has an ellipsoid height of about -32 m.
2. **A worldwide sea level (a geoid model).** Gravity makes an uneven surface that matches mean sea level, called the
   geoid. EGM2008 is the standard worldwide model. Google 3D Tiles and most global elevation services give heights
   above it, or close to it.
3. **A national datum.** Each country fixed its own zero, usually from a tide gauge, and levelled heights across the
   country from there. Examples: NAVD88 (USA), CGVD2013 (Canada), AHD (Australia), ODN (Great Britain), NAP
   (Netherlands), DHHN2016 (Germany). Surveys, lidar and official elevation models use these.

The differences are usually small between the last two (tens of centimeters to about a meter) but large against the
ellipsoid (tens of meters). Some measured examples:

| Place | Datum | Difference from EGM2008 |
|---|---|---|
| San Francisco | NAVD88 | +0.89 m |
| San Francisco | Ellipsoid | -32.13 m |
| Melbourne | AHD | -0.12 m |
| Melbourne | AVWS | -0.03 m |
| London | ODN | +0.54 m |

### Setting the vertical datum

Add it after a `+` in Set SRS, by name or EPSG code:

- `EPSG:26910+NAVD88` (or `+5703`)
- `EPSG:7855+AHD`, `EPSG:27700+ODN`, `EPSG:25832+DHHN2016`
- `WGS84+Ellipsoid` for raw GPS heights
- With nothing after it, heights are EGM2008.

Heron knows many names (NAVD88, NGVD29, CGVD2013, AHD, AVWS, NZVD2016, ODN, NAP, DHHN2016, NGF-IGN69, RH2000, NN2000, N2000,
EVRF2019, JGD2011 and others) and will also look up any vertical datum in PROJ's database by its name, such as
`+Ostend`. Any EPSG vertical datum that PROJ can convert works.

### How the conversion works

Heron uses PROJ, the library behind most GIS software. PROJ converts heights with grids published by each country's
mapping agency (GEOID18 for NAVD88, AUSGeoid2020 for AHD, and so on). **Heron doesn't ship these grids.** PROJ downloads
just the small pieces it needs from its official server, cdn.proj.org, the first time they are needed, and keeps them in a
cache (`%LOCALAPPDATA%\proj` on Windows, `~/Library/Application Support/proj` on a Mac). After that they work offline.

If the computer can't reach cdn.proj.org, or a datum has no grid at a place (NAVD88 in Europe, for example), the
component warns you and leaves heights in EGM2008. The warning ends with what PROJ said, to help track down the cause.

### Which components follow the vertical datum

| Component | Source datum | Follows Set SRS |
|---|---|---|
| Google 3D Tiles | EGM2008 (close to it) | yes |
| Cesium Topography, Cesium Point Cloud | ellipsoid, converted | yes |
| Import 3DEP Point Cloud | NAVD88 | yes |
| REST Topo + Import Topo | marked in each file (NAVD88 for USGS, EGM96 for SRTM, EGM2008 for Copernicus, ellipsoid for `_E` sources) | yes |
| Import Topo, Import Vector, Import LAZ | whatever the file says | yes, when the file names its datum |
| AWS Topography | NAVD88 (USGS 3DEP) in the US, ellipsoid (ArcticDEM) in the far north, EGM96 elsewhere: read from each tile's sources | yes |
| Mapbox Topography | EGM2008 | yes |
| The *Lite* components | | no: they keep the file's numbers exactly |
| Export LAZ | | converts back to the file's datum |

A file that doesn't name a vertical datum is left as it is, and the component's Info says so.

## Horizontal datums

The same idea applies sideways. Latitude and longitude are measured against a datum too, and there is more than one
"WGS84-like" datum.

- **WGS84** is the worldwide datum GPS uses. Today it is effectively the same as the international frame ITRF2014. It
  is fixed to the Earth as a whole, so the continents slowly drift across it, by a few centimeters a year.
- **Continental datums** are fixed to one tectonic plate, so coordinates of buildings don't change year to year:
  NAD83 (USA and Canada), ETRS89 (Europe), GDA94 and GDA2020 (Australia), NZGD2000 (New Zealand), and others.

When these were defined they matched WGS84. Since then the plates have moved, so today they differ by about a meter
or two:

| Set SRS | Place | Google 3D Tiles move by |
|---|---|---|
| NAD83 (EPSG:26910, state plane, NAD83(2011)) | San Francisco | 1.34 m east, 0.38 m south |
| ETRS89 (EPSG:25832) | Germany | 0.50 m west, 0.40 m south |
| GDA94 (EPSG:28355) | Melbourne | 0.52 m west, 1.46 m south |
| WGS84 or WGS84 UTM | anywhere | not at all |

### Why GIS software usually ignores this

GDAL and PROJ, by default, treat NAD83, ETRS89 and similar datums as identical to WGS84 (a "ballpark" conversion that
moves nothing). For web maps and most planning work, a meter or two doesn't matter, so nearly everyone does the same.

Sources: the official EPSG conversion from NAD83 to WGS84, [EPSG:1188 "NAD83 to WGS 84 (1)"](https://epsg.io/1188), has
all its shifts set to zero (in PROJ, `+proj=noop`) and a stated accuracy of 2 m; and PROJ's
[ballpark transformation](https://proj.org/en/latest/glossary.html#term-Ballpark-transformation), which it uses when it
has nothing better, makes no datum shift at all. In Heron's GDAL, NAD83(2011) to WGS84 at Coit Tower moves a point by 0 m,
while PROJ's proper, time-dependent conversion from NAD83(2011) to ITRF2014 moves it by 1.34 m east-west, 0.38 m
north-south and 0.52 m in height.

That shortcut is also why **USGS data is labelled WGS84 even though it is really NAD83.** USGS converted all of its 3DEP
lidar into Web Mercator (a web map system defined on WGS84) so every project shares one coordinate system, treating NAD83
as WGS84 along the way. The coordinates are still NAD83; only the label changed. The USGS elevation service does the
same. Most US county and state data is NAD83 as well.

It only becomes visible with very detailed data. At Coit Tower, the USGS point cloud and topography sit about 1.3 m
west of the tower in Google 3D Tiles when Set SRS is WGS84.

### What Heron does

Google 3D Tiles (and Cesium Topography) follow the horizontal datum of Set SRS. When the Set SRS coordinate system uses a
continental datum, Heron asks PROJ for the proper conversion from WGS84 (ITRF2014) and moves the tiles by the
difference. Google's tiles are only accurate to about a meter anyway, so they are the ones that move, and your survey
data stays exactly where its file says.

So, for US work with USGS data, **set Set SRS to a NAD83 system**, for example `EPSG:26910` (NAD83 / UTM zone 10N) in San
Francisco, or your state plane system. Google 3D Tiles then line up with the USGS point cloud and topography, and with
county GIS data. In San Francisco, the best match measured was `EPSG:7131+NAVD88` (NAD83(2011) / San Francisco CS13,
with NAVD88 heights): a local system built for the city, so its distances are closest to true on the ground.

A plain "NAD83" system (most US systems) is treated as NAD83(2011), the version current US data uses. Where PROJ has no
proper conversion (such as GDA2020, OSGB36 or NZGD2000), the tiles aren't moved.

## Units

State plane and some other systems use feet. Heron gives heights in the same units as the horizontal coordinates, and
then scales everything to the Rhino model's units, so a 132 m height reads 132 m in a meter model whether Set SRS is in
meters or feet.

## Quick reference

| You want | Set SRS |
|---|---|
| Don't care, just make it match | leave it (WGS84), or any coordinate system with no `+` |
| US project, matching USGS, county data and Google tiles | a NAD83 system, e.g. `EPSG:26910` or state plane |
| US heights as surveyors use them | add `+NAVD88` |
| Australia | `EPSG:7855+AHD` (GDA2020 / MGA zone 55) |
| Great Britain | `EPSG:27700+ODN` |
| Raw GPS heights | add `+Ellipsoid` |
| Match a file you have | right-click its import component, *Set Heron SRS to this data's SRS* |
