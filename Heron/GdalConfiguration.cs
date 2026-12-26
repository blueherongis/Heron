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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Linq;
using Grasshopper.Kernel;
using Gdal = OSGeo.GDAL.Gdal;
using Ogr = OSGeo.OGR.Ogr;

namespace Heron
{
    public static partial class GdalConfiguration
    {
        private static volatile bool _configured;
        private static volatile bool _usable;

        /// <summary>
        /// The GDAL C# wrappers. Each one imports from its own native library.
        /// </summary>
        private static readonly string[] _wrappers = { "gdal_wrap", "gdalconst_wrap", "ogr_wrap", "osr_wrap" };

        /// <summary>
        /// GDAL and the libraries it depends on (Windows), ordered so that a library comes after the ones it needs.
        /// The C++ runtime is left out on purpose, Rhino has already loaded it.
        /// </summary>
        private static readonly string[] _coreLibraries =
        {
            "zlib*.dll", "zstd*.dll", "iconv*.dll", "libexpat*.dll", "libcrypto*.dll", "libssl*.dll", "libcurl*.dll",
            "libpng*.dll", "tiff*.dll", "sqlite3*.dll", "proj*.dll", "geos.dll", "geos_c.dll", "libxml2*.dll",
            "freexl*.dll", "spatialite*.dll", "pcre*.dll", "openjp2*.dll", "xerces*.dll", "libpq*.dll", "libmysql*.dll", "gdal.dll"
        };

        /// <summary>
        /// Construction of Gdal/Ogr
        /// </summary>
        static GdalConfiguration()
        {
            string executingDirectory = null;

            try
            {
                executingDirectory = HeronLocation.GetHeronFolder();
                Setup(executingDirectory);
                _usable = true;
            }
            catch (Exception e)
            {
                // A TypeInitializationException says nothing useful, the cause is inside it
                SetupError = "GDAL setup failed: " + e.GetBaseException().Message;
                string conflict = e.GetBaseException() is DllNotFoundException ? FindConflictingLibrary(executingDirectory) : null;
                if (conflict != null)
                    SetupError += $" Another plugin has already loaded its own copy of {Path.GetFileName(conflict)} from '{conflict}'."
                        + " Restart Rhino and run a Heron component before that plugin.";
                Trace.WriteLine(e, "error");
                Trace.WriteLine($"Executing directory: {executingDirectory}", "error");
            }
        }

        /// <summary>
        /// Loads the native libraries and sets the GDAL options.  Throws with a readable message if something is missing.
        /// </summary>
        /// <remarks>
        /// Nothing may call into Gdal/Ogr/Osr until the native libraries have loaded.  If the first call fails,
        /// .NET reports "The type initializer for 'OSGeo.GDAL.GdalPINVOKE' threw an exception" until Rhino is restarted.
        /// This is not part of the static constructor so that a missing GDAL C# assembly is caught there too.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Setup(string heronFolder)
        {
            if (string.IsNullOrEmpty(heronFolder))
                throw new InvalidOperationException("the folder Heron is installed in was not found.");

            string gdalPath = Path.Combine(heronFolder, "gdal");
            string nativePath = Path.Combine(gdalPath, GetNativeFolderName());
            if (!Directory.Exists(nativePath))
                throw new DirectoryNotFoundException($"native library folder not found at '{nativePath}'.");

            foreach (string wrapper in _wrappers)
            {
                string wrapperPath = GetWrapperPath(nativePath, wrapper);
                if (!File.Exists(wrapperPath))
                    throw new FileNotFoundException($"{Path.GetFileName(wrapperPath)} not found at '{wrapperPath}'.");
            }

            string pluginsPath = Path.Combine(nativePath, "plugins");
            if (IsWindows) PreloadWindowsLibraries(nativePath, pluginsPath);

            // Load the wrappers here rather than on first use, to get the real error if one of their dependencies is missing.
            // On the Mac the wrappers find the other libraries themselves since they are all in the same folder.
            foreach (string wrapper in _wrappers)
                NativeLibrary.Load(GetWrapperPath(nativePath, wrapper));

            // Windows has four GDAL C# assemblies, the Mac has one
            var assemblies = new[] { typeof(Gdal).Assembly, typeof(OSGeo.GDAL.GdalConst).Assembly, typeof(Ogr).Assembly, typeof(OSGeo.OSR.Osr).Assembly };
            foreach (Assembly gdalAssembly in assemblies.Distinct())
                NativeLibrary.SetDllImportResolver(gdalAssembly, (name, assembly, searchPath) =>
                    _wrappers.Contains(name) ? NativeLibrary.Load(GetWrapperPath(nativePath, name)) : IntPtr.Zero);

            // Set these as GDAL options only. As environment variables they would also reach the GDAL and PROJ of other plugins,
            // such as Gismo, and point them at data files for a different version.
            string gdalData = Path.Combine(gdalPath, "data");
            Gdal.SetConfigOption("GDAL_DATA", gdalData);
            Gdal.SetConfigOption("GDAL_DRIVER_PATH", IsWindows ? pluginsPath : nativePath);
            Gdal.SetConfigOption("GEOTIFF_CSV", gdalData);

            string projSharePath = Path.Combine(gdalPath, "share");
            Gdal.SetConfigOption("PROJ_LIB", projSharePath);
            OSGeo.OSR.Osr.SetPROJSearchPaths(new[] { projSharePath });

            // cert.pem comes with macOS
            Gdal.SetConfigOption("GDAL_CURL_CA_BUNDLE", IsWindows ? Path.Combine(gdalPath, "curl-ca-bundle.crt") : "/etc/ssl/cert.pem");

            // PROJ downloads grid pieces with its own copy of curl, and doesn't read GDAL's option above.  On Windows that curl
            // uses OpenSSL, which has no certificates of its own, so without this every download from cdn.proj.org fails and
            // heights can't be converted (see VerticalDatums.cs).
            string caBundle = Path.Combine(gdalPath, "curl-ca-bundle.crt");
            if (IsWindows && File.Exists(caBundle)) PointProjAtCertificates(projSharePath, caBundle);

            ///Custom configuration options
            Gdal.SetConfigOption("GDAL_HTTP_UNSAFESSL", "YES");
            ///To be backwards compatible with the way Heron uses coordinate order
            Gdal.SetConfigOption("OSR_DEFAULT_AXIS_MAPPING_STRATEGY", "TRADITIONAL_GIS_ORDER"); //or use AUTHORITY_COMPLIANT
            Gdal.SetConfigOption("SHAPE_RESTORE_SHX", "YES");
        }

        /// <summary>
        /// Tells PROJ where Heron's list of trusted certificates is, two ways.  PROJ reads proj.ini in Heron's gdal\share folder
        /// (Heron's own copy, which other plugins don't use), so ca_bundle_path is filled in there and network turned on.  PROJ
        /// also reads the PROJ_CURL_CA_BUNDLE environment variable, but through the C runtime's own copy of the environment,
        /// which .NET's Environment.SetEnvironmentVariable doesn't change; _putenv_s does.  Each step may fail (a read-only
        /// folder, a different C runtime) without stopping the other.
        /// </summary>
        private static void PointProjAtCertificates(string projSharePath, string caBundle)
        {
            try
            {
                string ini = Path.Combine(projSharePath, "proj.ini");
                if (File.Exists(ini))
                {
                    var lines = File.ReadAllLines(ini);
                    bool changed = false;
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string t = lines[i].TrimStart();
                        // The commented example line, or a line Heron wrote before for a different folder
                        if (t.StartsWith("; ca_bundle_path") || (t.StartsWith("ca_bundle_path") && !t.EndsWith(caBundle)))
                        { lines[i] = "ca_bundle_path = " + caBundle; changed = true; }
                        else if (t.StartsWith("network") && t.Contains("off")) { lines[i] = "network = on"; changed = true; }
                    }
                    if (changed) File.WriteAllLines(ini, lines);
                }
            }
            catch (Exception) { }
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PROJ_CURL_CA_BUNDLE")))
                {
                    Environment.SetEnvironmentVariable("PROJ_CURL_CA_BUNDLE", caBundle);
                    _putenv_s("PROJ_CURL_CA_BUNDLE", caBundle);
                }
            }
            catch (Exception) { }
        }

        [DllImport("ucrtbase.dll", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
        private static extern int _putenv_s(string name, string value);

        /// <summary>
        /// Loads GDAL and its dependencies by full path, so that Heron's copies are used rather than ones found on the search path.
        /// This leaves the DLL search order of the Rhino process alone, since changing it affects every other plugin.
        /// </summary>
        /// <remarks>
        /// Windows matches a dependency to a library already in memory by file name only.  If another plugin has loaded
        /// a library with the same file name before this runs, GDAL may still get that copy.  GDAL Details shows which were loaded.
        /// </remarks>
        private static void PreloadWindowsLibraries(string nativePath, string pluginsPath)
        {
            foreach (string pattern in _coreLibraries)
                foreach (string library in Directory.GetFiles(nativePath, pattern))
                    NativeLibrary.Load(library);

            // GDAL loads its driver plugins (gdal_*.dll and ogr_*.dll) itself, but Windows does not look in the
            // plugins folder for the libraries they need, so those have to be in memory already.
            // Failing here only costs the driver that needs the library.
            if (!Directory.Exists(pluginsPath)) return;
            foreach (string library in Directory.GetFiles(pluginsPath, "*.dll"))
            {
                string name = Path.GetFileName(library);
                bool isDriver = name.StartsWith("gdal_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ogr_", StringComparison.OrdinalIgnoreCase);
                if (isDriver || File.Exists(Path.Combine(nativePath, name))) continue;
                if (!NativeLibrary.TryLoad(library, out _))
                    Trace.WriteLine($"Could not load '{library}'", "error");
            }
        }

        /// <summary>
        /// Full path of one of the native GDAL C# wrappers, such as gdal_wrap.dll or libgdal_wrap.dylib.
        /// </summary>
        private static string GetWrapperPath(string nativePath, string wrapper)
        {
            return Path.Combine(nativePath, IsWindows ? wrapper + ".dll" : "lib" + wrapper + ".dylib");
        }

        /// <summary>
        /// The folder inside the gdal folder with the native libraries for this computer.
        /// </summary>
        private static string GetNativeFolderName()
        {
            if (IsWindows) return GetPlatform();
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        }

        /// <summary>
        /// Path of a library another plugin loaded that has the same file name as one of Heron's, or null if there is none.
        /// </summary>
        private static string FindConflictingLibrary(string heronFolder)
        {
            if (!IsWindows || string.IsNullOrEmpty(heronFolder)) return null;
            string nativePath = Path.Combine(heronFolder, "gdal", GetNativeFolderName());
            return GetLoadedLibraries().FirstOrDefault(path => !path.StartsWith(nativePath, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(nativePath, Path.GetFileName(path))));
        }

        /// <summary>
        /// Why GDAL could not be set up, or null if it was.
        /// </summary>
        public static string SetupError { get; private set; }

        /// <summary>
        /// Gets GDAL and OGR ready for a component.  If GDAL could not be set up, adds the reason to the component as an error and returns false.
        /// </summary>
        /// <remarks>Call this before using Gdal/Ogr/Osr in a component: if (!Heron.GdalConfiguration.Configure(this)) return;</remarks>
        public static bool Configure(GH_Component component)
        {
            if (!_usable)
            {
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, SetupError);
                return false;
            }

            Configure();
            return true;
        }

        /// <summary>
        /// Full paths of the GDAL, PROJ, SQLite, curl and GEOS libraries in the Rhino process, including any from other plugins.
        /// </summary>
        public static List<string> GetLoadedLibraries()
        {
            string[] names = { "gdal", "ogr", "osr", "proj", "sqlite", "curl", "geos" };
            var paths = new List<string>();

            if (IsWindows)
            {
                using (var process = Process.GetCurrentProcess())
                    foreach (ProcessModule module in process.Modules)
                        paths.Add(module.FileName);
            }
            else
            {
                // Process.Modules does not list the dylibs on the Mac
                for (uint i = 0; i < _dyld_image_count(); i++)
                    paths.Add(Marshal.PtrToStringUTF8(_dyld_get_image_name(i)));
            }

            return paths.Where(path =>
            {
                string name = Path.GetFileName(path ?? "");
                if (name.StartsWith("lib", StringComparison.OrdinalIgnoreCase)) name = name.Substring(3);
                return names.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase))
                    && !name.EndsWith("_csharp.dll", StringComparison.OrdinalIgnoreCase);
            }).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        [DllImport("/usr/lib/libSystem.dylib")]
        private static extern uint _dyld_image_count();

        [DllImport("/usr/lib/libSystem.dylib")]
        private static extern IntPtr _dyld_get_image_name(uint index);

        /// <summary>
        /// Gets a value indicating if the GDAL package is set up properly.
        /// </summary>
        public static bool Usable
        {
            get { return _usable; }
        }

        /// <summary>
        /// Gets GDAL and OGR ready for code that has no component to show an error on, such as Heron.Convert.
        /// If GDAL could not be set up, throws the reason.  Grasshopper shows it on the component that is running.
        /// </summary>
        public static void Configure()
        {
            if (!_usable) throw new InvalidOperationException(SetupError);
            if (_configured) return;

            // Register drivers
            Gdal.AllRegister();
            Ogr.RegisterAll();
            // Let PROJ download the pieces of grids it needs (such as the EGM2008 and GEOID18 height grids) from its official
            // server, cdn.proj.org, and keep them in its cache, instead of Heron shipping whole grids.  See VerticalDatums.cs.
            try { OSGeo.OSR.Osr.SetPROJEnableNetwork(true); } catch (Exception) { }
            _configured = true;

            PrintDriversGdal();
            PrintDriversOgr();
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