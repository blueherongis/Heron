// The text for the Info output of Import Vector, Import Vector Lite and Get REST Vector.
//
// Each file (or each boundary of Get REST Vector) has its own branch with one line per item, so that it reads well in a Panel: first how much was
// imported, then notes about the file, and then each layer with its own notes.  What the user has to act on is also shown on the component.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

namespace Heron
{
    internal sealed class VectorInfo
    {
        private sealed class Part
        {
            public GH_Path Path;
            public string Name, Loading;
            public long Read, Total;
            public readonly List<string> Lines = new List<string>();
            public readonly List<Part> Layers = new List<Part>();
        }

        private readonly GH_Component _component;
        private readonly List<Part> _files = new List<Part>();
        // Where the next line goes: the last file, or its last layer
        private Part _current;

        public VectorInfo(GH_Component component) { _component = component; }

        /// <summary>Starts the branch of a file.</summary>
        /// <param name="name">A file path or an address.  Only the last part of a path is shown.</param>
        public void StartFile(GH_Path path, string name)
        {
            string shown = string.IsNullOrWhiteSpace(name) ? "No file path" : System.IO.Path.GetFileName(name.Trim().TrimEnd('/', '\\'));
            Start(path, string.IsNullOrEmpty(shown) ? name : shown);
        }

        /// <summary>Starts a branch with a name that is shown as it is.</summary>
        public void Start(GH_Path path, string name) => _files.Add(_current = new Part { Path = path, Name = WebErrors.HideKeys(name) });

        /// <summary>Says that the last file is still being downloaded, instead of how much was imported.</summary>
        public void Loading(string progress) => _files.Last().Loading = progress;

        /// <summary>The same for all files with features, while their shapes are being made.</summary>
        public void LoadingShapes(string progress) { foreach (var file in _files.Where(f => f.Layers.Count > 0)) file.Loading = progress; }

        /// <summary>Starts a layer of the last file.  Its notes come after those of the layers before it.</summary>
        /// <param name="path">The branch of the layer, without the number of a feature.</param>
        public void StartLayer(GH_Path path)
        {
            _current = new Part { Path = path };
            _files.Last().Layers.Add(_current);
        }

        /// <summary>How many features of this layer were imported, and how many it has.</summary>
        public void Count(long read, long total) { _current.Read = read; _current.Total = total; }

        /// <summary>Adds a line for the last file or layer.</summary>
        public void Say(string text) => _current.Lines.Add(OneLine(text));

        /// <summary>The same, and also shows it on the component.</summary>
        public void Warn(string text, GH_RuntimeMessageLevel level = GH_RuntimeMessageLevel.Warning)
        {
            _component.AddRuntimeMessage(level, text);
            Say(text);
        }

        /// <summary>Says how many features of a layer have values but no shape.</summary>
        /// <param name="layer">Such as "Layer #0 has ".</param>
        /// <param name="values">The name of the output with the values.</param>
        public void SayNoGeometry(string layer, int count, string values) => Say(layer + (count == 1
            ? "1 feature with no geometry.  Its attributes are in " + values + ", and its branch in Feature Geometry is empty."
            : count.ToString("N0") + " features with no geometry.  Their attributes are in " + values + ", and their branches in Feature Geometry are empty."));

        /// <summary>Says why a file couldn't be opened.</summary>
        /// <param name="gdalSays">The error from GDAL.  It often has none, and then the most common reason is looked for.</param>
        public void SayUnreadable(string file, string gdalSays)
        {
            // GDAL can also read web addresses and its own /vsi paths, and Windows can't find those
            bool isLocal = !file.Contains("://") && !file.StartsWith("/vsi", StringComparison.OrdinalIgnoreCase);
            if (isLocal && !System.IO.File.Exists(file) && !System.IO.Directory.Exists(file)) Say("There is no file at this path: " + file);
            else Say("This file couldn't be read as vector data." + (string.IsNullOrWhiteSpace(gdalSays) ? "" : "  GDAL says: " + gdalSays));
        }

        /// <summary>The finished text.</summary>
        /// <param name="shapes">What converted the features.  It knows which polygons need a note, and in which layer they are.</param>
        public GH_Structure<GH_String> ToTree(params VectorShapes[] shapes)
        {
            var tree = new GH_Structure<GH_String>();
            foreach (var file in _files)
            {
                long read = file.Layers.Sum(l => l.Read), total = file.Layers.Sum(l => l.Total);
                string how = file.Loading != null ? "NOT FINISHED, still downloading in the background.  The features aren't here yet, and the other outputs stay empty until this line says how many were imported.  " + file.Loading : file.Layers.Count == 0 ? "nothing was imported"
                    : (read == total ? read.ToString("N0") : read.ToString("N0") + " of " + total.ToString("N0")) + (total == 1 ? " feature" : " features") + " imported";
                var lines = new List<string> { file.Name + ": " + how };
                lines.AddRange(file.Lines);
                foreach (var layer in file.Layers)
                {
                    lines.AddRange(layer.Lines);
                    string start = file.Layers.Count > 1 ? "Layer #" + layer.Path[layer.Path.Length - 1] + ": " : "";
                    lines.AddRange(shapes.SelectMany(s => s.Notes(layer.Path, start)));
                }
                tree.AppendRange(lines.Select(line => new GH_String(line)), file.Path);
            }
            return tree;
        }

        /// <summary>Messages from GDAL can have line breaks, which would look like separate items in a Panel.  Web addresses can have keys in them.</summary>
        private static string OneLine(string text) => WebErrors.HideKeys(string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim())));
    }
}
