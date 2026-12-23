// One place for everything Heron downloads and keeps: tiles, images and files from web services.
// By default it all goes under the system temp folder, in HeronCache, with a subfolder for each service:
//   %TEMP%\HeronCache\Google3DTiles, \Cesium3DTiles, \CesiumTopography, \CesiumRaster, \GoogleRaster, \SlippyRaster, ...
// A component's folder input can name another parent folder; the service subfolders are then made there instead.

using System;
using System.IO;
using System.Linq;

namespace Heron
{
    public static class HeronCache
    {
        /// <summary>The default parent folder: HeronCache in the system temp folder (on Windows, AppData\Local\Temp\HeronCache).</summary>
        public static string Root => Path.Combine(Path.GetTempPath(), "HeronCache");

        // Folder names that older versions of Heron used as defaults. A definition saved with one of them still holds
        // that path in its folder input, so it is read as "use the default" and the files go to the shared place.
        private static readonly string[] OldDefaultNames =
            { "Heron3DTilesCache", "HeronCesiumTilesCache", "HeronCesiumTerrainCache", "HeronCesiumImagery" };

        /// <summary>
        /// The folder for one service's files, created if needed. A blank folder input, the temp folder (the old default
        /// of most components) or an old default folder means the default parent; any other folder is used as the parent.
        /// If that folder can't be used, the default is used and a warning is returned.
        /// </summary>
        public static string Folder(string parent, string service, out string warning)
        {
            warning = null;
            string root = IsDefault(parent) ? Root : parent.Trim();
            string folder = Path.Combine(root, service);
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex)
            {
                warning = "Could not use folder " + root + " (" + ex.Message + ").  Using " + Root + " instead.";
                folder = Path.Combine(Root, service);
                Directory.CreateDirectory(folder);
            }
            return folder;
        }

        public static string Folder(string parent, string service) => Folder(parent, service, out _);

        private static bool IsDefault(string parent)
        {
            if (string.IsNullOrWhiteSpace(parent)) return true;
            string p = Trim(parent);
            if (string.Equals(p, Trim(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) return true;
            return OldDefaultNames.Contains(Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);
        }

        private static string Trim(string path) => path.Trim().TrimEnd('\\', '/');
    }
}
