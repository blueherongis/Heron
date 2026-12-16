# Mac GDAL libraries

The Mac version of Heron uses the GDAL libraries from [conda-forge](https://conda-forge.org) for Apple Silicon and Intel. They are called through the same `gdal_csharp.dll`, `ogr_csharp.dll` and `osr_csharp.dll` from the `GDAL.Native` NuGet package as on Windows.

`Heron.csproj` downloads them as one zip from the Heron releases page into `mac_gdal` the first time Heron is built, on Windows or Mac. Nobody needs conda to build Heron.

## Updating GDAL

Nothing is compiled. Both ways below download the GDAL that conda-forge has already built. Use a version that the `GDAL.Native` NuGet package also has, so Windows and Mac match.

**On GitHub** (needs write access to the repository): open Actions, choose **Update Mac GDAL**, and run it with the version number. It publishes the zip as the release `mac-gdal-<version>` and pushes a branch with the new version and hash in `Heron.csproj`.

**On a Mac** with Miniconda or Miniforge:

```
python3 tools/mac-gdal/make_bundle.py 3.12.1
```

This writes the zip to `mac_gdal` and updates `Heron.csproj`, so Heron can be built and tested right away. To share it, attach the zip to a GitHub release with the tag `mac-gdal-<version>`.

Then update the `GDAL.Native`, `GDAL.Applications` and `GDAL.Plugins` versions in `Heron.csproj`, build, and test on both Windows and Mac.

## Drivers

These drivers of the Windows packages are not in the conda-forge build: ECW and JP2ECW, MrSID, FileGDB (file geodatabases are still read and written by OpenFileGDB), MySQL, ODBC and PGeo.
