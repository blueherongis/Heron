# LAStools programs used by Heron

Heron runs two programs from [LAStools](https://github.com/LAStools/LAStools) by rapidlasso GmbH:

- `lasinfo` reports what is in a LAS or LAZ file.
- `las2las` filters, clips and converts LAS and LAZ files.

Both are open source under the GNU Lesser General Public License, version 2.1 (see `COPYING.txt`).
`LICENSE.txt` is LAStools' own licence summary, which lists them among its open-source tools.
Heron includes no other LAStools programs.

## Version and source

LAStools 2.0.5 (version 260505), from the release at https://github.com/LAStools/LAStools/releases/tag/v2.0.5.
The source code is at https://github.com/LAStools/LAStools/tree/v2.0.5.

- `win`: `las2las64.exe` and `lasinfo64.exe`, unchanged from `LAStools.zip` in that release
  (SHA-256 of the zip: `a8c628794cbe1f1a3702850b1a346350199a06755aaaee3afaeda232b6f8a3c7`).
  They need the Microsoft Visual C++ 2015-2022 runtime.
- `mac`: `las2las` and `lasinfo`, built from that source for Intel and Apple Silicon (macOS 12 or later).
  The release has no Mac programs.

## Building the Mac programs

From the `LAStools-2.0.5` source folder, compile `las2las.cpp` or `lasinfo.cpp` from `src`, together with
`wktparser.cpp`, `geoprojectionconverter.cpp`, `proj_loader.cpp` and `proj_wrapper.cpp` from `src` and the
LASlib and LASzip sources listed in `LASlib/src/CMakeLists.txt`, using:

```
clang++ -O3 -std=c++17 -DNDEBUG -DUNORDERED -DHAVE_UNORDERED_MAP -arch arm64 -arch x86_64 -mmacosx-version-min=12.0 \
  -ILASzip/include/laszip -ILASzip/src -ILASlib/inc -Isrc ...
```

Then `strip -x` and `codesign -f -s -` each program.

You may replace these programs with your own builds of the same tools.
