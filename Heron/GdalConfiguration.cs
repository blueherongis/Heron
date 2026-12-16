/******************************************************************************
 *
 * Name:     GdalConfiguration.cs.pp
 * Project:  GDAL CSharp Interface
 * Purpose:  A static configuration utility class to enable GDAL/OGR.
 * Author:   Felix Obermaier
 *
 ******************************************************************************
 * Copyright (c) 2012-2018, Felix Obermaier
 *
 * Permission is hereby granted, free of charge, to any person obtaining a
 * copy of this software and associated documentation files (the "Software"),
 * to deal in the Software without restriction, including without limitation
 * the rights to use, copy, modify, merge, publish, distribute, sublicense,
 * and/or sell copies of the Software, and to permit persons to whom the
 * Software is furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included
 * in all copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS
 * OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL
 * THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
 * FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
 * DEALINGS IN THE SOFTWARE.
 *****************************************************************************/

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Linq;
using Gdal = OSGeo.GDAL.Gdal;
using Ogr = OSGeo.OGR.Ogr;

namespace Heron
{
    public static partial class GdalConfiguration
    {
        private static volatile bool _configuredOgr;
        private static volatile bool _configuredGdal;
        private static volatile bool _usable;

        [DllImport("kernel32", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetDefaultDllDirectories(uint directoryFlags);
        //               LOAD_LIBRARY_SEARCH_DEFAULT_DIRS
        private const uint DllSearchFlags = 0x00001000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AddDllDirectory(string lpPathName);
        
        /// <summary>
        /// Construction of Gdal/Ogr
        /// </summary>
        static GdalConfiguration()
        {
            string executingDirectory = null, gdalPath = null, nativePath = null;

            try
            {
                executingDirectory = HeronLocation.GetHeronFolder();

                if (!IsWindows)
                {
                    //const string notSet = "_Not_set_";
                    //string tmp = Gdal.GetConfigOption("GDAL_DATA", notSet);

                    if (string.IsNullOrEmpty(executingDirectory))
                        throw new InvalidOperationException("cannot get executing directory");

                    string osxPlatform = "";
                    var arch = RuntimeInformation.ProcessArchitecture;
                    var isOSX = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
                    if (arch == Architecture.X64 && isOSX == true) { osxPlatform = "osx-x64"; }
                    if (arch == Architecture.Arm64 && isOSX == true) { osxPlatform = "osx-arm64"; }

                    gdalPath = Path.Combine(executingDirectory, "gdal");
                    nativePath = Path.Combine(gdalPath, osxPlatform);
                    if (!Directory.Exists(nativePath))
                        throw new DirectoryNotFoundException($"GDAL native directory not found at '{nativePath}'");

                    // There is no AddDllDirectory on the Mac, so tell .NET where the GDAL wrappers are.
                    // The other libraries are found by the wrappers themselves since they are all in the same folder.
                    DllImportResolver findWrapper = (name, assembly, searchPath) =>
                    {
                        string library = Path.Combine(nativePath, "lib" + name + ".dylib");
                        return File.Exists(library) ? NativeLibrary.Load(library) : IntPtr.Zero;
                    };
                    NativeLibrary.SetDllImportResolver(typeof(Gdal).Assembly, findWrapper);
                    NativeLibrary.SetDllImportResolver(typeof(Ogr).Assembly, findWrapper);
                    NativeLibrary.SetDllImportResolver(typeof(OSGeo.OSR.Osr).Assembly, findWrapper);
                    NativeLibrary.SetDllImportResolver(typeof(OSGeo.GDAL.GdalConst).Assembly, findWrapper);

                    // Set the additional GDAL environment variables.
                    // TODO: Look into wrapping paths in quotes in case there are spaces in the path.
                    string gdalDataMac = Path.Combine(gdalPath, "data");
                    Environment.SetEnvironmentVariable("GDAL_DATA", gdalDataMac);
                    Gdal.SetConfigOption("GDAL_DATA", gdalDataMac);

                    string driverPathMac = Path.Combine(nativePath, "plugins");
                    Environment.SetEnvironmentVariable("GDAL_DRIVER_PATH", driverPathMac);
                    Gdal.SetConfigOption("GDAL_DRIVER_PATH", driverPathMac);

                    Environment.SetEnvironmentVariable("GEOTIFF_CSV", gdalDataMac);
                    Gdal.SetConfigOption("GEOTIFF_CSV", gdalDataMac);

                    string projSharePathMac = Path.Combine(gdalPath, "share");
                    Environment.SetEnvironmentVariable("PROJ_LIB", projSharePathMac);
                    Gdal.SetConfigOption("PROJ_LIB", projSharePathMac);
                    OSGeo.OSR.Osr.SetPROJSearchPaths(new[] { projSharePathMac });

                    string certificateFileMac = "/etc/ssl/cert.pem"; // comes with macOS
                    Gdal.SetConfigOption("GDAL_CURL_CA_BUNDLE", certificateFileMac);

                    ///Custom configuration options
                    OSGeo.GDAL.Gdal.SetConfigOption("GDAL_HTTP_UNSAFESSL", "YES");
                    ///To be backwards compatible with the way Heron uses coordinate order
                    OSGeo.GDAL.Gdal.SetConfigOption("OSR_DEFAULT_AXIS_MAPPING_STRATEGY", "TRADITIONAL_GIS_ORDER"); //or use AUTHORITY_COMPLIANT
                    OSGeo.GDAL.Gdal.SetConfigOption("SHAPE_RESTORE_SHX", "YES");

                    _usable = true;// tmp != notSet;
                    return;
                }

                if (string.IsNullOrEmpty(executingDirectory))
                    throw new InvalidOperationException("cannot get executing directory");


                // modify search place and order
                SetDefaultDllDirectories(DllSearchFlags);

                gdalPath = Path.Combine(executingDirectory, "gdal");
                nativePath = Path.Combine(gdalPath, GetPlatform());
                if (!Directory.Exists(nativePath))
                    throw new DirectoryNotFoundException($"GDAL native directory not found at '{nativePath}'");
                if (!File.Exists(Path.Combine(nativePath, "gdal_wrap.dll")))
                    throw new FileNotFoundException(
                        $"GDAL native wrapper file not found at '{Path.Combine(nativePath, "gdal_wrap.dll")}'");

                // Add directories
                AddDllDirectory(nativePath);
                AddDllDirectory(Path.Combine(nativePath, "plugins"));

                // Set the additional GDAL environment variables.
                string gdalData = Path.Combine(gdalPath, "data");
                Environment.SetEnvironmentVariable("GDAL_DATA", gdalData);
                Gdal.SetConfigOption("GDAL_DATA", gdalData);

                string driverPath = Path.Combine(nativePath, "plugins");
                Environment.SetEnvironmentVariable("GDAL_DRIVER_PATH", driverPath);
                Gdal.SetConfigOption("GDAL_DRIVER_PATH", driverPath);

                Environment.SetEnvironmentVariable("GEOTIFF_CSV", gdalData);
                Gdal.SetConfigOption("GEOTIFF_CSV", gdalData);

                string projSharePath = Path.Combine(gdalPath, "share");
                Environment.SetEnvironmentVariable("PROJ_LIB", projSharePath);
                Gdal.SetConfigOption("PROJ_LIB", projSharePath);
                OSGeo.OSR.Osr.SetPROJSearchPaths(new[] { projSharePath });
				
				string certificateFile = Path.Combine(gdalPath, "curl-ca-bundle.crt");
                Gdal.SetConfigOption("GDAL_CURL_CA_BUNDLE", certificateFile);

                ///Custom configuration options
                OSGeo.GDAL.Gdal.SetConfigOption("GDAL_HTTP_UNSAFESSL", "YES");
                ///To be backwards compatible with the way Heron uses coordinate order
                OSGeo.GDAL.Gdal.SetConfigOption("OSR_DEFAULT_AXIS_MAPPING_STRATEGY", "TRADITIONAL_GIS_ORDER"); //or use AUTHORITY_COMPLIANT
                OSGeo.GDAL.Gdal.SetConfigOption("SHAPE_RESTORE_SHX", "YES");

                _usable = true;
            }
            catch (Exception e)
            {
                _usable = false;
                Trace.WriteLine(e, "error");
                Trace.WriteLine($"Executing directory: {executingDirectory}", "error");
                Trace.WriteLine($"gdal directory: {gdalPath}", "error");
                Trace.WriteLine($"native directory: {nativePath}", "error");

                //throw;
            }
        }

        /// <summary>
        /// Gets a value indicating if the GDAL package is set up properly.
        /// </summary>
        public static bool Usable
        {
            get { return _usable; }
        }

        /// <summary>
        /// Method to ensure the static constructor is being called.
        /// </summary>
        /// <remarks>Be sure to call this function before using Gdal/Ogr/Osr</remarks>
        public static void ConfigureOgr()
        {
            if (!_usable) return;
            if (_configuredOgr) return;

            // Register drivers
            Ogr.RegisterAll();
            _configuredOgr = true;

            PrintDriversOgr();
        }

        /// <summary>
        /// Method to ensure the static constructor is being called.
        /// </summary>
        /// <remarks>Be sure to call this function before using Gdal/Ogr/Osr</remarks>
        public static void ConfigureGdal()
        {
            if (!_usable) return;
            if (_configuredGdal) return;

            // Register drivers
            Gdal.AllRegister();
            _configuredGdal = true;

            PrintDriversGdal();
        }


        /// <summary>
        /// Function to determine which platform we're on
        /// </summary>
        public static string GetPlatform()
        {
            return Environment.Is64BitProcess ? "x64" : "x86";
        }

        /// <summary>
        /// Gets a value indicating if we are on a windows platform
        /// </summary>
        public static bool IsWindows
        {
            get
            {
                var res = !(Environment.OSVersion.Platform == PlatformID.Unix ||
                            Environment.OSVersion.Platform == PlatformID.MacOSX);

                return res;
            }
        }
        private static void PrintDriversOgr()
        {
#if DEBUG
            if (_usable)
            {
                var num = Ogr.GetDriverCount();
                for (var i = 0; i < num; i++)
                {
                    var driver = Ogr.GetDriver(i);
                    Trace.WriteLine($"OGR {i}: {driver.GetName()}", "Debug");
                }
            }
#endif
        }

        private static void PrintDriversGdal()
        {
#if DEBUG
            if (_usable)
            {
                var num = Gdal.GetDriverCount();
                for (var i = 0; i < num; i++)
                {
                    var driver = Gdal.GetDriver(i);
                    Trace.WriteLine($"GDAL {i}: {driver.ShortName}-{driver.LongName}");
                }
            }
#endif
        }
    }
}