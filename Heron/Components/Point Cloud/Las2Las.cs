using System;
using System.Collections.Generic;
using System.IO;
using Grasshopper.Kernel;

namespace Heron
{
    /// <summary>Runs las2las from LAStools on a LAS or LAZ file.  Grasshopper stays usable while it runs.</summary>
    public class Las2Las : HeronComponent
    {
        public Las2Las()
          : base("Las2Las", "Las2Las",
              "Filter, clip, thin or convert a LAS or LAZ file with las2las from LAStools by rapidlasso GmbH.",
              "Point Cloud")
        {
            runs = new LasToolsRuns(this);
        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("LAS/LAZ Point File", "filePath", "File location of the LAS or LAZ source.", GH_ParamAccess.item);
            pManager.AddTextParameter("Options", "options", "las2las options, such as '-keep_class 2' for ground points or '-keep_every_nth 10' to thin.  Use -h to list them all in Info.  " +
                "Do not include -i or -o, the files are already given.  Put paths with spaces in double quotes.  " +
                "See https://github.com/LAStools/LAStools/blob/master/bin/las2las_README.md", GH_ParamAccess.item);
            pManager.AddTextParameter("Output File", "outputFile", "Optional file to write.  The extension sets the format, for example .laz or .las.  " +
                "If not given, a .laz file ending in _1 is written next to the source.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Run", "run", "Run las2las and write the output file.", GH_ParamAccess.item, false);
            pManager[1].Optional = true;
            pManager[2].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Output File", "outputFile", "The file las2las wrote.", GH_ParamAccess.item);
            pManager.AddTextParameter("Info", "info", "What las2las printed, such as its help for -h or details for -v.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Steps: 1. the inputs, 2. the las2las arguments, 3. start las2las in the background or pick up its result, 4. the outputs
            string filename = string.Empty;
            if (!DA.GetData(0, ref filename)) return;
            if (!File.Exists(filename))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Cannot find " + filename);
                return;
            }

            string options = string.Empty;
            DA.GetData(1, ref options);

            string output = string.Empty;
            DA.GetData(2, ref output);
            if (string.IsNullOrWhiteSpace(output))
                output = Path.Combine(Path.GetDirectoryName(filename), Path.GetFileNameWithoutExtension(filename) + "_1.laz");
            if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(output))))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The folder for " + output + " does not exist.");
                return;
            }
            if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(filename), StringComparison.OrdinalIgnoreCase))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The output file cannot be the source file.");
                return;
            }

            bool run = false;
            DA.GetData(3, ref run);

            ///Step 2: the same arguments you would type after las2las64.exe on the command line
            var arguments = new List<string> { "-i", filename, "-o", output };
            arguments.AddRange(LasTools.SplitOptions(options));

            ///Help writes no file, so it does not wait for Run
            bool help = LasTools.AsksForHelp(arguments);
            run |= help;

            ///Without Run, a run that was started by a button is still shown when it finishes
            ///Step 3: the key changes when the arguments or the source file change, which starts a new run (see LasToolsRuns in LasTools.cs)
            string key = string.Join("\n", arguments) + "\n" + File.GetLastWriteTimeUtc(filename).Ticks;
            var result = runs.Get(key, run ? cancel => LasTools.RunAsync("las2las", arguments, cancel) : null, out string failure);

            if (failure != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failure); return; }
            if (result == null) return; // not run yet, or still running

            ///Step 4.  las2las prints its messages and help to the error stream, so that is what Info shows.
            result.AddMessages(this, "las2las");
            DA.SetData(1, result.Errors);
            if (help) return;
            ///Only give the output file if las2las wrote it during this run (allowing for small differences in file times)
            if (result.ExitCode == 0 && File.Exists(output) && File.GetLastWriteTimeUtc(output) >= result.StartedUtc.AddSeconds(-2))
                DA.SetData(0, output);
            else if (result.ExitCode == 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "las2las finished without writing " + output + ".  Check the options.");
        }

        private readonly LasToolsRuns runs;

        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            runs.BeforeSolution();
        }

        protected override void AfterSolveInstance()
        {
            runs.AfterSolution();
            base.AfterSolveInstance();
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_las2las;

        public override Guid ComponentGuid => new Guid("F4F514A3-48C0-4527-9FCC-0C5108ED48B4");
    }
}
