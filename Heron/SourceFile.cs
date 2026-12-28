// Checks a file input before it is read, so a component can say what is wrong in plain words.

using System.IO;

namespace Heron
{
    internal static class SourceFile
    {
        /// <summary>
        /// What is wrong with a file input, or null if nothing is. Only a full path on this computer can be checked. A web address, a
        /// file inside a zip (/vsizip/...) or a service (WMS:...) isn't one, so those are left for GDAL to open.
        /// </summary>
        public static string Problem(string file)
        {
            if (string.IsNullOrWhiteSpace(file)) return "The file location is empty.";
            if (!Path.IsPathRooted(file) || file.StartsWith("/vsi") || File.Exists(file) || Directory.Exists(file)) return null;
            return "There is no file at " + file;
        }
    }
}
