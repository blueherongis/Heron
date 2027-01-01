// Yelp: searches for businesses. The search runs in the background (see BackgroundJobs.cs), one job for each set of inputs.
//
// The results are kept until the inputs or menu choices change, so recomputing the definition doesn't use up the daily limit
// of Yelp searches. Search Again, in the right-click menu, asks Yelp again.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Newtonsoft.Json.Linq;

namespace Heron
{
    public class Yelp : HeronComponent
    {
        /// <summary>What a background search gives back: Yelp's answer, or what went wrong (or both, if only some pages arrived).</summary>
        private sealed class Answer
        {
            public string Json;
            public string Problem;
        }

        private readonly BackgroundJobs<Answer> _jobs;
        private bool _anyError;

        /// <summary>
        /// Initializes a new instance of the Yelp class.
        /// </summary>
        public Yelp()
          : base("Yelp", "Yelp",
              "Search business on Yelp.",
              "GIS API")
        {
            _jobs = new BackgroundJobs<Answer>(this);
        }
        public override Grasshopper.Kernel.GH_Exposure Exposure
        {
            get { return GH_Exposure.quinary; }
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Term", "term", "Search term, for example 'food' or 'restaurant'. " +
                "The term may also be business names, such as 'Starbucks'. If term is not included the endpoint will default to " +
                "searching across businesses from a small number of popular categories.", GH_ParamAccess.item);
            pManager[0].Optional = true;

            pManager.AddTextParameter("Location", "location", "Required if either latitude or longitude is not provided. " +
                "This string indicates the geographic area to be used when searching for businesses. " +
                "Examples: 'New York City', 'NYC', '350 5th Ave, New York, NY 10118'. " +
                "Businesses returned in the response may not be strictly within the specified location.", GH_ParamAccess.item);
            pManager[1].Optional = true;

            pManager.AddNumberParameter("Latitude", "LAT", "Required if location is not provided. Latitude of the location you want to search nearby.", GH_ParamAccess.item);
            pManager[2].Optional = true;

            pManager.AddNumberParameter("Longitude", "LON", "Required if location is not provided. Longitude of the location you want to search nearby.", GH_ParamAccess.item);
            pManager[3].Optional = true;

            pManager.AddIntegerParameter("Returns", "returns", "Number of business results to return. By default, it will return 20. " +
                "Maximum is 1000, however every 50 will count as another API call which will count against the 5,000 daily call limit.", GH_ParamAccess.item, 20);

            pManager.AddTextParameter("Yelp API Key", "key", "Yelp API key string for access to Yelp resources. " +
                "Or set an Environment Variable 'YELPAPIKEY' with your key as the string.", GH_ParamAccess.item, "");

        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Yelp JSON", "json", "Yelp's JSON response", GH_ParamAccess.item);
            pManager.AddTextParameter("URL", "Url", "URL queried", GH_ParamAccess.item);
        }

        // ---- Solving ----

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            // Under the component: progress while searching, then how it ended
            if (_anyError) Message = "Error";
            else if (_jobs.Count == 0) Message = "";
            else Message = _jobs.AllDone ? "Done" : _jobs.ProgressMessage();
            base.AfterSolveInstance();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string term = "", location = "", apiKey = "";
            double? lat = null, lon = null;
            int returns = 0;
            DA.GetData(0, ref term);
            DA.GetData(1, ref location);
            DA.GetData(2, ref lat);
            DA.GetData(3, ref lon);
            DA.GetData(4, ref returns);
            DA.GetData(5, ref apiKey);

            void Fail(string message) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, message); }

            string url = @"https://api.yelp.com/v3/businesses/search?";
            if (!String.IsNullOrEmpty(term)) { url = url + "term=" + term; }
            if (!String.IsNullOrEmpty(location)) { url = url + "&location=" + location; }
            // Only send what is set: without an input, lat and lon are null, and "none" isn't one of Yelp's ways to sort
            if (lat != null && lat != 0.0) { url = url + "&latitude=" + lat; }
            if (lon != null && lon != 0.0) { url = url + "&longitude=" + lon; }
            if (!String.IsNullOrEmpty(SortBy) && SortBy != "none") { url = url + "&sort_by=" + SortBy; }
            int dollars = (Price ?? "").Count(f => f == '$');
            if (dollars > 0) { url = url + "&price=" + dollars; }

            DA.SetData(1, url);

            if (String.IsNullOrEmpty(location) && (lat == null || lon == null))
            {
                Fail("Yelp needs to know where to search.  Add a Location, or both a Latitude and a Longitude.");
                return;
            }

            ///Make sure there's an API key
            if (String.IsNullOrEmpty(apiKey)) { apiKey = HeronHttp.EnvironmentValue("YELPAPIKEY"); }
            if (String.IsNullOrEmpty(apiKey))
            {
                Fail("No Yelp API key is specified.  Please get a valid key from yelp.com, and use it as an input or in the environment variable YELPAPIKEY.");
                return;
            }

            // The key of the job has everything that changes the answer in it, so a change to any of it starts a new search
            string jobKey = String.Join("\n", url, returns, apiKey);
            bool done = _jobs.Get(jobKey,
                (cancel, progress) => Search(url, returns, apiKey, progress, cancel),
                error => new Answer { Problem = error.Message },
                out Answer answer, out _);
            if (!done) return; // the component is solved again when the search has finished

            if (answer.Problem != null)
            {
                string problem = answer.Problem + "  To try again, right-click the component and choose Search Again.";
                if (answer.Json == null) Fail(problem);
                else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, problem);
            }
            if (answer.Json != null) DA.SetData(0, answer.Json);
        }

        /// <summary>
        /// Asks Yelp for the businesses, up to 50 at a time, and joins the answers into one.  Runs in the background, so it must not
        /// touch the component.  Each page counts against the limit of 5,000 searches a day.
        /// </summary>
        private static Answer Search(string url, int returns, string apiKey, Action<string> progress, CancellationToken cancel)
        {
            var all = new JObject();
            string problem = null;
            for (int offset = 0; offset < returns; offset += 50)
            {
                cancel.ThrowIfCancellationRequested();
                progress(offset + " of " + returns);
                string pageUrl = url + "&limit=" + Math.Min(50, returns - offset) + "&offset=" + offset;
                try
                {
                    all.Merge(WebErrors.GetJson(pageUrl, null, ("Accept", "application/json"), ("Authorization", "Bearer " + apiKey)));
                }
                catch (Exception e)
                {
                    // Explain hides the API key, in case the message repeats it
                    string message = WebErrors.Explain(e, 100, apiKey).Message;
                    if (offset == 0) return new Answer { Problem = message };
                    ///Keep the results that did arrive
                    problem = "Only the first " + offset + " results were downloaded.  " + message;
                    break;
                }
            }
            return new Answer { Json = all.ToString(), Problem = problem };
        }

        // ---- Right-click menu ----

        private bool IsSortBySelected(string sortByString)
        {
            return sortByString.Equals(sortBy);
        }
        private bool IsPriceSelected(string priceString)
        {
            return priceString.Equals(price);
        }
        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            Yelp.Menu_AppendSeparator(menu);

            //base.AppendAdditionalMenuItems(menu);
            Menu_AppendItem(menu, "Cancel", (s, e) =>
            {
                _jobs.CancelAll();
                Message = "Cancelled";
                OnDisplayExpired(true);
            });
            var again = Menu_AppendItem(menu, "Search Again", (s, e) =>
            {
                _jobs.CancelAll();
                ExpireSolution(true);
            });
            again.ToolTipText = "Ask Yelp again with the same inputs.  Counts against the daily limit of searches.";

            Yelp.Menu_AppendSeparator(menu);

            ///Add sort by... to menu
            ToolStripMenuItem sortByMenu = new ToolStripMenuItem("Sort by...");
            sortByMenu.ToolTipText = "Suggestion to the search algorithm that the results be sorted by one of the these modes: " +
                "best_match, rating, review_count or distance.The default is best_match.Note that specifying the sort_by is a suggestion (not strictly enforced)" +
                " to Yelp's search, which considers multiple input parameters to return the most relevant results. " +
                "For example, the rating sort is not strictly sorted by the rating value, but by an adjusted rating value that takes into account the number of ratings, " +
                "similar to a Bayesian average. This is to prevent skewing results to businesses with a single review.";

            var sortByList = new List<string> { "none", "distance", "best_match", "rating", "review_count" };
            foreach (var s in sortByList)
            {
                ToolStripMenuItem sortByName = new ToolStripMenuItem(s);
                sortByName.Checked = IsSortBySelected(s);
                sortByName.Click += SortByItemOnClick;
                sortByName.Tag = s;
                sortByMenu.DropDownItems.Add(sortByName);
            }

            menu.Items.Add(sortByMenu);

            ///Add price to menu
            ToolStripMenuItem priceMenu = new ToolStripMenuItem("Filter by price...");
            priceMenu.ToolTipText = "Pricing levels to filter the search result with: 1 = $, 2 = $$, 3 = $$$, 4 = $$$$. " +
                "The price filter can be a list of comma delimited pricing levels. For example, '1, 2, 3' will filter the results to show the ones that are $, $$, or $$$.";

            var priceList = new List<string> { "None", "$", "$$", "$$$", "$$$$" };
            foreach (var p in priceList)
            {
                ToolStripMenuItem priceName = new ToolStripMenuItem(p);
                priceName.Checked = IsPriceSelected(p);
                priceName.Click += PriceItemOnClick;
                priceName.Tag = p;
                priceMenu.DropDownItems.Add(priceName);
            }

            menu.Items.Add(priceMenu);

            base.AppendAdditionalComponentMenuItems(menu);
        }

        private void SortByItemOnClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null)
                return;

            string sCode = (string)item.Tag;
            if (IsSortBySelected(sCode))
                return;

            RecordUndoEvent("SortBy");

            sortBy = sCode;
            ExpireSolution(true);
        }

        private void PriceItemOnClick(object sender, EventArgs e)
        {
            ToolStripMenuItem priceItem = sender as ToolStripMenuItem;
            if (priceItem == null)
                return;

            string pCode = (string)priceItem.Tag;
            if (IsPriceSelected(pCode))
                return;

            RecordUndoEvent("Price");

            ///Convert number of dollars signs to integer
            price = pCode;
            ExpireSolution(true);
        }


        ///Sticky parameters
        ///https://developer.rhino3d.com/api/grasshopper/html/5f6a9f31-8838-40e6-ad37-a407be8f2c15.htm
        ///

        private static string sortBy = "none";
        private static string price = "None";


        public static string SortBy
        {
            get { return sortBy; }
            set
            {
                sortBy = value;
            }
        }

        public static string Price
        {
            get { return price; }
            set
            {
                price = value;
            }
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetString("SortBy", SortBy);
            writer.SetString("Price", Price);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            SortBy = reader.GetString("SortBy");
            Price = reader.GetString("Price");
            return base.Read(reader);
        }


        /////////////////////////

        /// <summary>
        /// Provides an Icon for the component.
        /// </summary>
        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                //You can add image files to your project resources and access them like this:
                // return Resources.IconForThisComponent;
                return Properties.Resources.icon_yelp;
            }
        }

        /// <summary>
        /// Gets the unique ID for this component. Do not change this ID after release.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("8a9b856a-0506-4ad6-8cce-d69cb4829529"); }
        }
    }
}
