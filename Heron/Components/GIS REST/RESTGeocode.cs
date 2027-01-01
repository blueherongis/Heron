using System;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using System.Linq;
using System.Data;
using System.Drawing;
using System.Reflection;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using GH_IO;
using GH_IO.Serialization;

using Newtonsoft.Json.Bson;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using Newtonsoft.Json.Serialization;

namespace Heron
{
    public class RESTGeocode : HeronComponent
    {
        //Class Constructor
        public RESTGeocode() : base("ESRI REST Service Geocode", "RESTGeocode", "Get coordinates based on a Point-of-Interest or Address using the ESRI geocode service.", "GIS REST")
        {

        }


        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Addresses", "addresses", "POI or Address string(s) to geocode", GH_ParamAccess.tree);

        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Candidates", "Candidates", "List of Candidate locations", GH_ParamAccess.tree);
            pManager.AddTextParameter("Latitude", "LAT", "Latitude of Candidate location", GH_ParamAccess.tree);
            pManager.AddTextParameter("Longitude", "LON", "Longitude of Candidate location", GH_ParamAccess.tree);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            GH_Structure<GH_String> Addresses = new GH_Structure<GH_String>();

            DA.GetDataTree<GH_String>("Addresses", out Addresses);

            GH_Structure<GH_String> addr = new GH_Structure<GH_String>();
            GH_Structure<GH_String> latx = new GH_Structure<GH_String>();
            GH_Structure<GH_String> lony = new GH_Structure<GH_String>();

            ///Addresses that got no answer, and the reason.  After three in a row the service itself has a problem, so the rest aren't asked
            int failed = 0, failedInARow = 0, asked = 0;
            string reason = null;
            var warnings = new List<string>();

            for (int a = 0; a < Addresses.Branches.Count; a++)
            {
                IList branch = Addresses.Branches[a];
                GH_Path path = Addresses.Paths[a];
                int count = 0;
                foreach (GH_String addressString in branch)
                {
                    ///An empty item, such as a missing value from Import Vector, has nothing to look up.  Keep a place for it
                    if (addressString?.Value == null)
                    {
                        addr.Append(new GH_String("There is no address here"), path);
                        lony.Append(new GH_String(""), path);
                        latx.Append(new GH_String(""), path);
                        continue;
                    }
                    string address = System.Net.WebUtility.UrlEncode(addressString.Value);
                    asked++;
                    JObject ja = null;
                    if (failedInARow < 3)
                    {
                        try
                        {
                            ja = WebErrors.GetJson("https://geocode.arcgis.com/arcgis/rest/services/World/GeocodeServer/findAddressCandidates?Address=" + address + "&f=pjson");
                            failedInARow = 0;
                        }
                        catch (WebServiceException e)
                        {
                            reason = e.Message;
                            failedInARow = e.ServiceIsDown ? failedInARow + 1 : 0;
                            warnings.Add("\"" + addressString.Value + "\" couldn't be looked up.  " + e.Message);
                        }
                    }

                    if (ja == null)
                    {
                        ///Keep a place for it, like an address without candidates has
                        failed++;
                        addr.Append(new GH_String("This address couldn't be looked up"), path);
                        lony.Append(new GH_String(""), path);
                        latx.Append(new GH_String(""), path);
                    }
                    else if (ja["candidates"] == null || ja["candidates"].Count() < 1)
                    {
                        addr.Append(new GH_String("No Cadidate location found for this address"), path);
                        lony.Append(new GH_String(""), path);
                        latx.Append(new GH_String(""), path);
                    }
                    else
                    {
                        for (int i = 0; i < ja["candidates"].Count(); i++)
                        {
                            if (ja["candidates"][i]["score"].Value<int>() > 99)
                            {
                                addr.Append(new GH_String(ja["candidates"][i]["address"].ToString()), new GH_Path(path[count], i));
                                addr.Append(new GH_String("LON: " + ja["candidates"][i]["location"]["x"].ToString()), new GH_Path(path[count], i));
                                addr.Append(new GH_String("LAT: " + ja["candidates"][i]["location"]["y"].ToString()), new GH_Path(path[count], i));
                                lony.Append(new GH_String(ja["candidates"][i]["location"]["y"].ToString()), new GH_Path(path[count], i));
                                latx.Append(new GH_String(ja["candidates"][i]["location"]["x"].ToString()), new GH_Path(path[count], i));
                            }
                        }
                    }
                }
            }

            ///One error if nothing worked, otherwise a warning for each that failed
            if (failed < asked) foreach (string warning in warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);
            if (failedInARow >= 3 || (failed > 0 && failed == asked))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failed + " of " + asked + " addresses couldn't be looked up.  " + reason);

            if (addr == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No Candidate locations found");
                return;
            }
            else
            {
                DA.SetDataTree(0, addr);
                DA.SetDataTree(1, lony);
                DA.SetDataTree(2, latx);
            }


        }

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_esri_rest_service_geocode;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{019FCF0D-08A1-4CB0-A0D7-EDD6F840378E}"); }
        }
    }
}
