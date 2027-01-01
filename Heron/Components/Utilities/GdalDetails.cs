using System;
using System.Collections.Generic;
using Gdal = OSGeo.GDAL.Gdal;
using Ogr = OSGeo.OGR.Ogr;

using Grasshopper;
using Grasshopper.Kernel;
using Rhino.Geometry;

namespace Heron
{
    public class GdalDetails : HeronComponent
    {
        /// <summary>
        /// Each implementation of GH_Component must provide a public 
        /// constructor without any arguments.
        /// Category represents the Tab in which the component will appear, 
        /// Subcategory the panel. If you use non-existing tab or panel names, 
        /// new tabs/panels will automatically be created.
        /// </summary>
        public GdalDetails()
          : base("GDAL Details", "GD",
            "This component enumerates the current version of GDAL and it's available raster and vector drivers.",
            "Utilities")
        {
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("D", "GDAL Details", "", GH_ParamAccess.list);
        }

        /// <summary>
        /// This is the method that actually does the work.
        /// </summary>
        /// <param name="DA">The DA object can be used to retrieve data from input parameters and 
        /// to store data in output parameters.</param>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var info = new List<string>();

            info.Add("Heron Version: " + HeronVersion.AssemblyFileVer);

            string executingDirectory = HeronLocation.GetHeronFolder();
            info.Add("Heron Location: " + executingDirectory);

            if (!Heron.GdalConfiguration.Configure(this))
            {
                info.Add(Heron.GdalConfiguration.SetupError);
                AddLoadedLibraries(info);
                DA.SetDataList(0, info);
                return;
            }

            try
            {
                string gdalVersion = Gdal.VersionInfo("");
                info.Add("Gdal Version: " + gdalVersion);

                AddLoadedLibraries(info);

                ///Add Gdal driver info
                Gdal.AllRegister();
                var driverCount = Gdal.GetDriverCount();
                List<string> gdrivers = new List<string>();
                info.Add("----------");
                info.Add("GDAL drivers (" + driverCount + "):");

                for (int drv = 0; drv < Gdal.GetDriverCount(); drv++)
                {
                    gdrivers.Add(Gdal.GetDriver(drv).ShortName + " (" + Gdal.GetDriver(drv).LongName + ")");
                }
                gdrivers.Sort();
                info.AddRange(gdrivers);

                ///Add Ogr driver info
                Ogr.RegisterAll();
                var ogrDriverCount = Ogr.GetDriverCount();
                List<string> odrivers = new List<string>();
                info.Add("----------");
                info.Add("OGR drivers (" + ogrDriverCount + ") :");
                for (int odrv = 0; odrv < Ogr.GetDriverCount(); odrv++)
                {
                    odrivers.Add(Ogr.GetDriver(odrv).GetName());
                }
                odrivers.Sort();
                info.AddRange(odrivers);
            }
            catch (Exception ex)
            {
                info.Add("Error getting GDAL details: " + ex.Message);
            }

            DA.SetDataList(0, info);
        }

        /// <summary>
        /// Lists where the native libraries were loaded from, to find conflicts with other plugins.
        /// </summary>
        private static void AddLoadedLibraries(List<string> info)
        {
            var libraries = Heron.GdalConfiguration.GetLoadedLibraries();
            info.Add("----------");
            info.Add("Loaded libraries (" + libraries.Count + "):");
            info.AddRange(libraries);
        }

        /// <summary>
        /// Provides an Icon for every component that will be visible in the User Interface.
        /// Icons need to be 24x24 pixels.
        /// </summary>
        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                // You can add image files to your project resources and access them like this:
                //return Resources.IconForThisComponent;
                return Properties.Resources.icon_gdal_details;
            }
        }

        /// <summary>
        /// Each component must have a unique Guid to identify it. 
        /// It is vital this Guid doesn't change otherwise old ghx files 
        /// that use the old ID will partially fail during loading.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("bf25d013-6042-4b5d-a20f-8ba37c96a24c"); }
        }
    }
}
