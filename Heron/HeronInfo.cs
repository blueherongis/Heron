using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Grasshopper;
using Grasshopper.Kernel;

namespace Heron
{
    public class HeronInfo : GH_AssemblyInfo
    {
        public override string Name
        {
            get
            {
                return "Heron";
            }
        }
        public override string AuthorName
        {
            get
            {
                return "Brian Washburn; feat: K.Zhu, A.Heumann, C.Connock, N.Azel";
            }
        }

        public override string Version
        {
            get
            {
                return HeronVersion.AssemblyFileVer;
            }
        }

        public override string AuthorContact
        {
            get
            {
                return "blueheronGIS@gmail.com";
            }
        }

        public override Guid Id
        {
            get
            {
                return new System.Guid("{94830583-1656-43FB-8415-6FD290548DD1}");
            }
        }

        public override Bitmap Icon
        {
            get
            {
                return Properties.Resources.heron_favicon;
            }
        }
    }

    /// <summary>
    /// https://discourse.mcneel.com/t/add-a-custom-icon-image-to-grasshopper-plugin-tabs/61777/14
    /// </summary>
    public class HeronCategoryIcon : Grasshopper.Kernel.GH_AssemblyPriority
    {
        public override Grasshopper.Kernel.GH_LoadingInstruction PriorityLoad()
        {
            Grasshopper.Instances.ComponentServer.AddCategoryIcon("Heron", Properties.Resources.heron_favicon);
            Grasshopper.Instances.ComponentServer.AddCategorySymbolName("Heron", 'H');
            MakeFirstBrep();
            return Grasshopper.Kernel.GH_LoadingInstruction.Proceed;
        }

        /// <summary>
        /// Makes one small Brep and throws it away, because of a bug in Rhino 8.  When the first Brep after starting Rhino is made, Rhino reads a setting
        /// and adds it to a list, without checking that only one thread does so.  If several threads make the first Brep at the same moment, they get the error
        /// "An item with the same key has already been added. Key: ComputeBrepCacheOnConstruct".  (Programmers call this a race condition.)
        /// Grasshopper calls PriorityLoad once, before it can solve anything.  So the first Brep is always made here, on one thread, and every Heron component
        /// can make Breps on several threads, or in the background, without doing anything about it.
        /// </summary>
        private static void MakeFirstBrep()
        {
            try { Rhino.Geometry.Brep.CreateFromBox(new Rhino.Geometry.BoundingBox(0, 0, 0, 1, 1, 1))?.Dispose(); }
            catch (Exception) { }   // Heron still has to load.  Without this Brep it works too, but the error above could come back
        }
    }
}
