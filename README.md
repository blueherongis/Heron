# Heron
Heron is a Grasshopper add-on which enables the import and export of GIS data into the Rhino 3d/Grasshopper environment, located, scaled and cropped based on Rhino's EarthAnchorPoint and a clipping polygon.  Heron is built on GDAL libraries and can import many GIS vector, raster and topographic file types, export vector GIS data and consume GIS REST services over the web.

The add-on includes components in six categories.

![toolbar-v0_3_9](https://user-images.githubusercontent.com/13613796/147161114-da93d1f6-5e9b-4884-b33e-4ace94beb404.PNG)
# 
### GIS Import | Export
Components for importing and exporting GIS data.  
- **Import Vector**: Import vector GIS data clipped to a boundary, including SHP, GeoJSON, OSM, KML, MVT, GDB folders and HTTP sources.
- **Import Topo**: Create a topographic mesh from a raster file (IMG, HGT, ASCII, DEM, TIF, etc) clipped to a boundary.
- **Import Raster**: Import georeferenced raster data.
- **Import OSM**: Import vector OpenStreetMap data clipped to a boundary. Nodes, Ways and Relations are organized onto their own branches in the output.  Building massing will also be included if it exists in the OSM data.
- **Export Vector**: Export Grasshopper geometry to Shapefile, GeoJSON, KML and GML file formats in the spatial reference system from Set SRS.  KML is always in WGS84 (EPSG:4326).
# 
### Point Cloud
Components for LAS and LAZ point clouds, built on LASzip.Net and LAStools.  How they work is described in [Heron/PointCloud/README.md](Heron/PointCloud/README.md).
- **Import LAZ**: Import a LAS or LAZ file (or a URL to one, including COPC files) as Rhino point clouds placed with HeronSRS and the EarthAnchorPoint, filtered by a boundary, a height range and classes, and optionally split by class.  Points are read on several threads in the background.  With Keep LAS Data on, every point keeps its LAS data, such as classification, intensity and GPS time, even after points are removed, baked or saved.  If the EarthAnchorPoint is not set, Run sets it to the center of the file.
- **Import LAZ Lite**: The same as Import LAZ, but the points keep the file's own coordinates, so no EarthAnchorPoint is needed and it runs headless.
- **Import 3DEP Point Cloud**: Download USGS 3D Elevation Program lidar within a boundary as a point cloud with classification and intensity, placed with HeronSRS and the EarthAnchorPoint.  The newest survey over the boundary is used unless you pick one.  Points appear as they load, coarse first, and Keep LAS Data works with Color Point Cloud and Export LAZ.  Free, with no key; covers the United States.
- **Export LAZ**: Export a point cloud to a LAZ file.  A point cloud imported with Keep LAS Data is written with all of its LAS data, in the original file's format and coordinate system.
- **Color Point Cloud**: Color a point cloud by elevation, intensity, classification, return number, GPS time and other fields, using a gradient.
- **Point Cloud LAS Info**: Show the LAS data a point cloud carries, including one baked to Rhino and referenced back.
- **Las Info**: Detailed information about a LAS or LAZ file from lasinfo, with its extents in the file's coordinates and in the model.
- **Las2Las**: Filter, clip, thin or convert a LAS or LAZ file with las2las and any of its options.  Information about the options can be found at https://github.com/LAStools/LAStools/blob/v2.0.5/bin/las2las_README.md.
- **Las2Las Clip**: Clip a LAS or LAZ file to a box, Brep or closed curves, keeping every point's data and the file's coordinate system.
# 
### GIS Tools
Components for translating between Rhino and GIS coordinates and processing GIS data with GDAL programs.
- **Set EarthAnchorPoint**: Set the Rhino EarthAnchorPoint.  Setting the EAP is necessary for most Heron components to work properly.
- **Set Spatial Reference System**: Set the SRS Heron components work in (default WGS84).  Add a '+' and a vertical datum's name or EPSG code to choose the vertical datum Heron gives heights in: 'EPSG:26910+NAVD88' (or '+5703') gives NAVD88 (the US heights used by USGS data), other countries' datums work the same way (such as '+AHD' in Australia or '+ODN' in Great Britain), '+Ellipsoid' gives heights above the WGS84 ellipsoid as GPS gives them, and no '+' gives EGM2008 (worldwide sea level, the default).  Google 3D Tiles, Cesium, Import 3DEP Point Cloud, Mapbox and AWS Topography, and REST Topo with Import Topo follow it, so they line up by default.  Their right-click menus can also set the Heron SRS to their data's SRS and vertical datum.  Import Topo, Import Vector and Import LAZ also convert a file's heights when the file names its vertical datum; files that don't are left as they are.  The height grids are not shipped with Heron: PROJ downloads only the pieces a place needs from cdn.proj.org the first time, and keeps them.
- **XY to Decimal Degrees**: Convert XY to Decimal Degrees Longitude/Latitude in the WGS84 spatial reference system.
- **Decimal Degrees to XY**: Convert WGS84 Decimal Degrees Longitude/Latitude to X/Y.
- **Coordinate Transformation**: Transform points from a source SRS to a destination SRS. The source points should be in the coordinate system of the source SRS.
- **Gdal Ogr2Ogr**: Manipulate vector data with the GDAL OGR2OGR program given a source dataset, a destination dataset and a list of options. Information about conversion options can be found at https://gdal.org/programs/ogr2ogr.html.
- **Gdal Warp**: Manipulate raster data with the GDAL Warp program given a source dataset, a destination dataset and a list of options. Information about Warp options can be found at https://gdal.org/programs/gdalwarp.html.
- **Gdal Translate**: Manipulate raster data with the GDAL Translate program given a source dataset, a destination dataset and a list of options.  Information about Translate options can be found at https://gdal.org/programs/gdal_translate.html.
# 
### GIS REST
Components for interacting with REST web services.
- **ESRI REST Service Geocode**: Get coordinates based on a Point-of-Interest or Address using the ESRI geocode service.
- **ESRI REST Service Reverse Geocode**: Get the closest addresses to XY coordinates using the ESRI reverse geocode service.
- **Get REST Service Layers**: Discover ArcGIS REST Service Layers.
- **Get OGC Service Layers**: Discover the layers of a WMS (map images) or WFS (vector data) service.  These are standards of the Open Geospatial Consortium (OGC), used by many public agencies.
- **Get WMS Raster**: Download a layer of a WMS (Web Map Service) for each boundary, as one image in the Heron SRS cut to the boundary.
- **Get WFS Vector**: Download the features of a WFS (Web Feature Service) layer that are in each boundary, with their field values, in the Heron SRS.
- **Get REST Vector**: Get vector data from ArcGIS REST Services.
- **Get REST Topo**: Get STRM, ALOS and GMRT topographic data from web services.  These services include global coverage from the Shuttle Radar Topography Mission (SRTM GL3 90m and SRTM GL1 30m), Advanced Land Observing Satellite (ALOS World 3D - 30m) and Global Multi-Resolution Topography (GMRT including bathymetry). Sources are opentopography.org and gmrt.org.
- **Get REST Raster**: Get raster imagery from ArcGIS REST Services.
- **Get REST OSM**: Get an OSM vector file within a boundary from web services such as the Overpass API.  Use a search term to filter results and increase speed. 
#
### GIS API
Components for interacting with tile-based services and services requiring a token.
- **Slippy Viewport**: Projects the boundary of a given Viewport to the World XY plane and calculates a good Zoom level for use with tile-based map components.
- **Slippy Tiles**: Visualize boundaries of slippy map tiles within a given boundary at a given zoom level.  See https://en.wikipedia.org/wiki/Tiled_web_map for more information about map tiles.
- **Slippy Raster**: Get raster imagery from a tile-based map service (Esri, USGS, OpenStreetMap, Carto and others), as one image per boundary warped to the Heron SRS.  Pick the service from the component menu, or give any tile address with {z}, {x} and {y}.  Downloads run in the background; outputs match Google Raster and Cesium Raster.
- **Mapbox Vector**: Get vector data from a Mapbox service. Requires a Mapbox Token.
- **Mapbox Raster**: Get raster imagery from a Mapbox service. Requires a Mapbox Token.
- **Mapbox Topography**: Get mesh topography from Mapbox's Terrain-RGB service, in the background.  Heights follow the vertical datum set in Set SRS.  An image from a raster component can be draped on it.  Requires a Mapbox token.
- **AWS Topography**: Get mesh topography from the free Terrain Tiles on AWS (open data, no key): USGS 3DEP in the US, SRTM and national data elsewhere, in the background.  Heights follow the vertical datum set in Set SRS, converted from each tile's own datum.  An image from a raster component can be draped on it.
- **Google Street View Panorama**: Download the Google Street View panorama nearest a point as one 360 degree image, with a textured sphere around the camera to view it from inside.  Requires a Google Maps Platform API key with the Map Tiles API enabled.
- **Google Raster**: Download Google Maps 2D tiles (satellite, roadmap or terrain) from the Google Map Tiles API for each boundary as one image warped to the Heron SRS, with its frame and a textured rectangle.  Requires a Google Maps Platform API key.
- **Cesium ion Assets**: List the assets in your Cesium ion account with their IDs, names and types.  Requires a Cesium ion token with the assets:list scope.
- **Attribution**: Gather the Attribution outputs of Heron components into one credit text with each credit once, list the logos the services ask to be shown, and optionally draw the credits and logos in a corner of the Rhino viewports for captures and layouts.  Right-click > Gather Attribution outputs wires up every Attribution output on the canvas.
- **Cesium 3D Tiles AOI**: Download a Cesium ion 3D Tiles asset within a boundary, with the same detail throughout, such as Cesium OSM Buildings or a photogrammetry model, as meshes placed with the EarthAnchorPoint.  Feature properties, like each building's OpenStreetMap tags, are output as fields and values and kept as user text when baked.  Requires a Cesium ion token.
- **Cesium 3D Tiles POI**: Like Cesium 3D Tiles AOI, but with more detail near Points of Interest and less farther away, so large areas stay manageable.  Requires a Cesium ion token.
- **Cesium Topography AOI**: Download Cesium ion terrain, such as Cesium World Terrain, within a boundary at one level of detail, as meshes placed with the EarthAnchorPoint and trimmed to the boundary.  An image from a raster component can be draped on it.  Heights match the 3D Tiles components.  Requires a Cesium ion token.
- **Cesium Topography POI**: Like Cesium Topography AOI, but with more detail near Points of Interest and less farther away.  Skirts hide the cracks between tiles of different detail.  Requires a Cesium ion token.
- **Cesium Raster**: Download Cesium ion imagery, such as Bing Maps Aerial, Google Maps 2D or Sentinel-2, for each boundary as one image warped to the Heron SRS, with its frame and a textured rectangle.  Requires a Cesium ion token.
- **Cesium Point Cloud**: Download the points of a Cesium ion point cloud asset, such as the Melbourne Point Cloud or your own uploaded LAS or LAZ files, within a boundary as a colored point cloud placed with the EarthAnchorPoint.  Choose how many levels of detail to load.  Heights match the 3D Tiles components; Sea Level Heights fixes assets tiled with heights above sea level, such as Melbourne.  Where the points came from is kept in the cloud's user dictionary.  Requires a Cesium ion token.
#
### Utilities
Non-GIS components 
- **Cubemap from View**: Generate a cubemap from a given plane using the specified display mode.
- **Cubemap from View Plus**: Generate a cubemap from a given plane using the specified display mode.  This component is also able to visualize ray casting based on colors in the cubemap.
- **Cubemap to Equirectangular**: Convert a cube map panorama to an equirectangular panorama.
- **Image Filtered Colors**: Get a filtered pixel count of colors contained in an image based on color list.
- **Image Top Colors**: Get a sorted list of the top colors contained in an image.
- **Flip Image**: Flip an image along its vertical, horizontal axis or both.
- **Rotate Image**: Roate an image 90, 180 or 270 degrees.
- **Multi Mesh Patch**: Multithreaded creation of mesh patches from planar polylines. The first polyine in a branch will be considered the outer boundary, any others will be considered holes and should be completely within the outer boundary.
- **Multi SDiff**: This multithreaded boolean solid difference (SDiff) component spreads the branches of input over threads for the boolean operation. 
- **Multi Move to Topo**: Move breps, surfaces, meshes, polylines and points to a topography mesh.  Breps and closed meshes will be moved to the lowest point on the topography mesh within their footprint. Vertexes of curves and open meshes and control points of surfaces will be moved to the topography mesh. Geometry on a branch will be moved together as a group, but can be moved independently by deselecting 'Group' from the component menu. For a slower, but more detailed projection where curves and open meshes take on the vertexes of the topography mesh, select 'Detailed' from the component menu.
- **Decimate Topography**: Make a lighter copy of a topography mesh.  Every point inside the Keep Regions (curves or points) is kept as it is, and away from them the detail fades over a Falloff Distance, from Tolerance to Max Tolerance, shaped by an optional Falloff Curve.  Ridges, banks and breaks of slope are kept first, so flat ground gets large triangles.  Keep Outline keeps the mesh's edges whole, for meshes that must meet a neighbor.  Texture coordinates and vertex colors carry over, and the Image input drapes an image in the preview and bake.  Runs in the background so Rhino stays responsive; see docs/decimate-walkthrough.md for how it works.  Replaces Decimate Topography From Point.
- **Color to Hex**: Convert an RGBA color to hexidecimal format.
- **Hex to Color**: Convert a hexidecimal color to RGBA format.
- **Visual Center**: Find the visual center of closed planar curves. The resulting point will lie within the boundary of the curve and multiple curves on a branch will be treated as a surface with holes.
#
### Building
Every build makes both the Windows version (`Heron/bin/<Configuration>/win`) and the Mac version (`Heron/bin/<Configuration>/mac`), on either operating system. A Release build also makes a Yak package in each folder if Rhino 8 is installed. The package uses the manifest and icon in `Heron/Yak`. Its version is taken from `AssemblyFileVer` in `Heron/HeronConfiguration.cs`, so update that and the release notes in `Heron/Yak/manifest.yml` before each release.

To debug on a Mac, open the repository folder in VS Code with the C# extension and run **Rhino 8 - netcore**. It builds Heron, then starts Rhino 8 and Grasshopper with the Debug Mac version loaded.

The LAStools programs that Heron runs are in `Heron/LAStools`, one folder for Windows and one for Mac, and are copied into a `LAStools` folder next to Heron.gha.  `Heron/LAStools/README.md` says where they came from and how the Mac programs were built.

To upgrade GDAL, change the versions of the `GDAL.*` packages (Windows) and the `MaxRev.Gdal.*` packages (Mac) in `Heron/Heron.csproj` to the same GDAL release, then test on both.
#
### Licenses
Heron is released under the MIT License (see `LICENSE`).  It includes `lasinfo` and `las2las` from [LAStools](https://github.com/LAStools/LAStools) by rapidlasso GmbH, which are released under the GNU Lesser General Public License, version 2.1.  They are separate programs that Heron runs, and you may replace them with your own builds.  Their license and source details are in `Heron/LAStools`, and ship in the `LAStools` folder of each Heron package.
