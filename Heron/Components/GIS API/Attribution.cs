// Attribution component: gathers the credits from Heron's map and 3D data components into one text, lists the logos
// those services ask to be shown, and can draw the credits in a corner of the Rhino viewports, so they appear in
// view captures and on layouts.
//
// Services ask for credit when their data is shown: Google (Map Tiles, 3D Tiles, Street View) asks for its text and the
// Google Maps logo, Cesium ion for its logo and the data owners' credits, Mapbox for its logo and text, and OpenStreetMap for its text.
// The logos are the services' official files (see AttributionLogos.cs).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Display;
using Rhino.Geometry;

namespace Heron
{
    public class Attribution : HeronComponent
    {
        public Attribution()
          : base("Attribution", "Attribution",
                 "Gather the Attribution outputs of Heron components into one credit text, with each credit listed once, " +
                 "and list the logos the services ask to be shown with their data.  " +
                 "Optionally draws the credits in a corner of the Rhino viewports, so they show in view captures and on layouts.  " +
                 "Right-click > Gather Attribution outputs connects every Attribution output on the canvas.",
                 "GIS API")
        { }

        public override Guid ComponentGuid => new Guid("4f0b5c3e-8a61-4d2f-9c7e-2b6d1e9a7f45");
        public override GH_Exposure Exposure => GH_Exposure.senary; // its own group, after the Cesium components
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_attribution;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("Attribution", "attribution", "Attribution outputs of Heron components (Google Raster, Cesium Raster, Google and Cesium 3D Tiles, " +
                "Cesium Topography, Street View, Mapbox and others).  Connect as many as you like; a tree is fine.", GH_ParamAccess.tree);
            p.AddBooleanParameter("Show in Viewport", "show", "Draw the credits and logos in a corner of the Rhino viewports.", GH_ParamAccess.item, true);
            p.AddIntegerParameter("Corner", "corner", "Viewport corner for the credits: 0 bottom left, 1 bottom right, 2 top left, 3 top right.", GH_ParamAccess.item, 0);
            p.AddIntegerParameter("Text Size", "size", "Height of the credit text in the viewport, in pixels.  The logos grow and shrink with it.  " +
                "In a layout it is the size on paper instead, on screen and in prints: 12 is like 9 point text.  " +
                "At 12, the default, each logo has the size its service recommends or uses.  Google asks for its logo to be 16 to 19 pixels high, " +
                "which is a text size of 11 or 12.", GH_ParamAccess.item, DefaultSize);
            p.AddColourParameter("Box Color", "color", "Color of the box behind the credit text; its alpha sets how see-through it is.  " +
                "Default: white, a little see-through.  The text turns white on a dark box.", GH_ParamAccess.item, DefaultBox);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Credits", "credits", "All credits in one line, each once, separated by semicolons.", GH_ParamAccess.item);
            p.AddTextParameter("Credit Lines", "lines", "Each credit once, one per item.", GH_ParamAccess.list);
            p.AddTextParameter("Logos", "logos", "Names of the logos the services ask to be shown with their data.", GH_ParamAccess.list);
            p.AddGenericParameter("Logo Images", "logoImages", "Each logo as an image with a transparent background, in the order of Logos: " +
                "the official Google Maps, Cesium ion, Microsoft Bing and Mapbox logos.  Mapbox's is white for satellite images or a dark box color, and black otherwise.", GH_ParamAccess.list);
        }

        // What the viewport drawing needs, from the last solve
        private List<string> _lines = new List<string>();
        private List<string> _drawLines = new List<string>(); // _lines without credits that only repeat a logo's text
        private List<Bitmap> _logos = new List<Bitmap>();      // drawn at the default text size
        private List<DisplayBitmap> _logoDisplay = new List<DisplayBitmap>();
        private List<Bitmap> _logosLarge = new List<Bitmap>(); // the sharpest version of each logo, for other sizes
        private (Bitmap Image, DisplayBitmap Display, double Scale)[] _logosScaled; // those at another size than the default, and that size
        private List<string> _logoNames = new List<string>();
        private bool _whiteLogo; // whether Mapbox's logo is the white one
        private bool _show;
        // The text size at which every logo has the size its service recommends or uses, which is the size its image is made at:
        //   Google Maps: 16 to 19 pixels high (its image is 22 with the light outline, and 18 without)
        //   Microsoft Bing: at least 20 pixels high (21).  Mapbox: 23 pixels high, as in its own web maps (Mapbox GL JS).
        //     Its brand guidelines ask for at least 30, or 0.4 inch in print, which looks too big next to the other logos.
        //   Cesium ion: no size given, so the size of the image it supplies (28)
        // 12 is also the smallest text Google allows for its credits in its web maps. The other services only ask for readable text.
        private const int DefaultSize = 12;
        private int _corner, _size = DefaultSize;
        private static readonly Color DefaultBox = Color.FromArgb(200, 255, 255, 255);
        private Color _box = DefaultBox;

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            if (!DA.GetDataTree(0, out Grasshopper.Kernel.Data.GH_Structure<GH_String> tree)) tree = null;
            bool show = true; int corner = 0, size = DefaultSize;
            DA.GetData(1, ref show);
            DA.GetData(2, ref corner);
            DA.GetData(3, ref size);
            Color box = DefaultBox;
            DA.GetData(4, ref box);

            // Split each attribution into single credits. Components separate them with new lines (Cesium ion) or
            // semicolons (Google), so both count as breaks.
            var raw = new List<string>();
            if (tree != null)
                foreach (var s in tree.AllData(true).OfType<GH_String>().Select(g => g.Value).Where(v => !string.IsNullOrWhiteSpace(v)))
                    raw.AddRange(s.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0));

            // Each credit once. "Google" and "© Google" are the same credit: compare without the © sign and case,
            // and keep the first way it was written.
            var lines = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in raw)
                if (seen.Add(CompareKey(c))) lines.Add(c);

            // Logos asked for by the services found in the credits
            var logoNames = new List<string>();
            string all = string.Join(" ", lines);
            if (all.IndexOf("Google", StringComparison.OrdinalIgnoreCase) >= 0) logoNames.Add("Google Maps");
            if (all.IndexOf("Cesium", StringComparison.OrdinalIgnoreCase) >= 0) logoNames.Add("Cesium ion");
            // Microsoft Bing: Bing imagery (from Cesium ion) credits Microsoft Corporation for its maps.
            if (all.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) logoNames.Add("Microsoft Bing");
            // Mapbox: only for Heron's Mapbox components, whose credits link to mapbox.com. Other services list
            // "© Mapbox" among their data providers (Bing does) without asking for its logo.
            if (all.IndexOf("mapbox.com", StringComparison.OrdinalIgnoreCase) >= 0) logoNames.Add("Mapbox");

            if (lines.Count == 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "No attribution yet: connect the Attribution outputs of Heron components.");

            // In the viewport a credit that only says what a shown logo says ("Google", "© Google", "Cesium ion") is
            // left out: the logo gives that credit. Not Mapbox's: it asks for both its logo and its text. The outputs keep every credit.
            var logoWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (logoNames.Contains("Google Maps")) { logoWords.Add("Google"); logoWords.Add("Google Maps"); }
            if (logoNames.Contains("Cesium ion")) { logoWords.Add("Cesium"); logoWords.Add("Cesium ion"); }
            if (logoNames.Contains("Microsoft Bing")) { logoWords.Add("Bing"); logoWords.Add("Microsoft Bing"); }
            _drawLines = lines.Where(c => !logoWords.Contains(CompareKey(c))).ToList();

            foreach (var b in _logos) b?.Dispose();
            // Mapbox's logo may only be black or white: white over satellite images (which credit Maxar) and with a dark box color
            bool white = IsDark(box) || all.IndexOf("Maxar", StringComparison.OrdinalIgnoreCase) >= 0;
            _logos = logoNames.Select(n => LogoImage(n, false, white)).ToList();
            foreach (var b in _logosLarge) b?.Dispose();
            _logosLarge = logoNames.Select(n => LogoImage(n, true, white)).ToList();
            _logoNames = logoNames; _whiteLogo = white;
            _logosScaled = new (Bitmap, DisplayBitmap, double)[logoNames.Count]; // made when needed
            _wrapFor = (-1, 0); // the text is wrapped again when next drawn
            _logoDisplay = null; // made again when next drawn
            _lines = lines; _show = show; _corner = Math.Max(0, Math.Min(3, corner)); _size = Math.Max(6, Math.Min(72, size)); _box = box;
            Message = show ? "Shown in viewport" : "";

            DA.SetData(0, JoinCredits(lines));
            DA.SetDataList(1, lines);
            DA.SetDataList(2, logoNames);
            DA.SetDataList(3, logoNames.Select(n => new GH_ObjectWrapper(LogoImage(n, true, white))));
        }

        /// <summary>Credits in one line, separated by semicolons; a credit that already ends a sentence gets just a space.</summary>
        private static string JoinCredits(List<string> credits)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < credits.Count; i++)
            {
                if (i > 0) sb.Append(".;!?".IndexOf(credits[i - 1][credits[i - 1].Length - 1]) >= 0 ? " " : "; ");
                sb.Append(credits[i]);
            }
            return sb.ToString();
        }

        /// <summary>A credit without its ©, (c) or "Copyright" and spaces, for finding the same credit written two ways.</summary>
        private static string CompareKey(string credit)
        {
            var k = credit.Replace("©", "").Replace("(c)", "").Replace("(C)", "");
            if (k.TrimStart().StartsWith("Copyright", StringComparison.OrdinalIgnoreCase)) k = k.TrimStart().Substring(9);
            return string.Join(" ", k.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>
        /// The official image of a logo. large: Google's and Mapbox's bigger than on screen, for the output and other sizes;
        /// otherwise at the size it is drawn in the viewport. white: Mapbox's in white instead of black.
        /// </summary>
        private static Bitmap LogoImage(string name, bool large, bool white)
        {
            if (name == "Google Maps") return large ? AttributionLogos.GoogleMaps() : AttributionLogos.GoogleMapsSmall();
            if (name == "Cesium ion") return AttributionLogos.CesiumIon();
            if (name == "Microsoft Bing") return AttributionLogos.MicrosoftBing();
            var mapbox = AttributionLogos.Mapbox(white);
            if (large) return mapbox;
            using (mapbox) return Resized(mapbox, (int)Math.Round(23.0 * mapbox.Width / mapbox.Height), 23);
        }

        /// <summary>A copy of an image at another size.</summary>
        private static Bitmap Resized(Bitmap image, int width, int height)
        {
            var bmp = new Bitmap(Math.Max(1, width), Math.Max(1, height));
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(image, new Rectangle(0, 0, bmp.Width, bmp.Height));
            }
            return bmp;
        }

        /// <summary>Whether a box color is dark and solid enough for white text and logos.</summary>
        private static bool IsDark(Color box) => box.A >= 100 && 0.299 * box.R + 0.587 * box.G + 0.114 * box.B < 128;

        // ---- Right-click menu: connect every Attribution output on the canvas ----
        protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendItem(menu, "Gather Attribution outputs", (s, e) => GatherAttribution(), true)
                .ToolTipText = "Connect the Attribution output of every component on the canvas to this component's Attribution input.";
        }

        /// <summary>
        /// Wires every component output named "Attribution" in this definition to the Attribution input, skipping those
        /// already connected. One undo step takes them all off again.
        /// </summary>
        private void GatherAttribution()
        {
            var doc = OnPingDocument();
            if (doc == null) return;
            var input = Params.Input[0];
            var outputs = doc.Objects.OfType<IGH_Component>()
                .Where(c => c != this)
                .SelectMany(c => c.Params.Output)
                .Where(o => o.Name.EndsWith("Attribution") && !input.Sources.Contains(o)) // also "Slippy Attribution", "Mapbox Attribution"
                .ToList();
            if (outputs.Count == 0) { Rhino.RhinoApp.WriteLine("Attribution: no new Attribution outputs to connect."); return; }

            RecordUndoEvent("Gather Attribution outputs", new Grasshopper.Kernel.Undo.Actions.GH_WireAction(input));
            foreach (var o in outputs) input.AddSource(o);
            Rhino.RhinoApp.WriteLine($"Attribution: connected {outputs.Count} Attribution output(s).");
            ExpireSolution(true);
        }

        // ---- Viewport drawing: 2D text and logos over the view, in the chosen corner ----
        // Drawn by a display conduit in Rhino's foreground pass, after everything else, so it sits on top of the model
        // like Rhino's own viewport labels. It is on while Show is true; nothing is drawn while the component is hidden or disabled.
        private CreditsConduit _conduit;

        protected override void AfterSolveInstance()
        {
            base.AfterSolveInstance();
            UpdateConduit();
        }

        private void UpdateConduit()
        {
            bool on = _show && OnPingDocument() != null;
            if (on && _conduit == null) _conduit = new CreditsConduit(this);
            if (_conduit != null) _conduit.Enabled = on;
            Rhino.RhinoDoc.ActiveDoc?.Views.Redraw();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            if (_conduit != null) _conduit.Enabled = false;
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            // Closing (or switching away from) the definition takes the credits off the viewports.
            if (context == GH_DocumentContext.Close || context == GH_DocumentContext.Unloaded) { if (_conduit != null) _conduit.Enabled = false; }
            else if (context == GH_DocumentContext.Loaded) UpdateConduit();
            base.DocumentContextChanged(document, context);
        }

        private sealed class CreditsConduit : DisplayConduit
        {
            private readonly Attribution _owner;
            public CreditsConduit(Attribution owner) { _owner = owner; }
            protected override void DrawForeground(DrawEventArgs e)
            {
                // A layout draws each detail, and then its page on top. The credits belong to the details, because the data is
                // in them, but they are drawn with the page. While a detail is drawn, where 0,0 is changes: it can be the
                // corner of the detail, of the page, or of the tile being drawn (see below), depending on the kind of print.
                if (e.Viewport.ViewportType == ViewportType.DetailViewport) return;
                if (e.Viewport.ViewportType == ViewportType.PageViewMainViewport)
                {
                    double scale = PaperScale(e.Viewport, e.RhinoDoc);
                    foreach (var frame in DetailFrames(e.Viewport, e.RhinoDoc)) _owner.DrawCredits(e.Display, e.Viewport, frame, scale);
                    return;
                }

                // The size of the whole picture being drawn, and the part of it being drawn now. On screen both are the
                // viewport. In a capture, the picture can be any size, and Rhino makes a large one in tiles, one at a time.
                // (Viewport.Size is always the size on screen, so it can't be used here.)
                e.Display.IsInTiledDraw(out Size picture, out Rectangle tile);
                _owner.DrawCredits(e.Display, e.Viewport, new Rectangle(-tile.X, -tile.Y, picture.Width, picture.Height), 1);
            }

            /// <summary>
            /// How many pixels to draw for each pixel of the credits in a layout, so that they have the same size on its paper
            /// at any zoom and in any print, like everything else on the page. The credits count as 96 pixels to an inch.
            /// </summary>
            private static double PaperScale(RhinoViewport page, Rhino.RhinoDoc doc)
            {
                if (doc == null) return 1;
                double pixels = page.WorldToClient(new Point3d(0, 0, 0)).DistanceTo(page.WorldToClient(new Point3d(100, 0, 0)));
                double inches = 100 * Rhino.RhinoMath.UnitScale(doc.PageUnitSystem, Rhino.UnitSystem.Inches);
                // Rounded, because it differs a tiny bit between the tiles of a big print, and the text needs one size in all of them
                double scale = Math.Round(pixels / inches / 96, 4);
                return Rhino.RhinoMath.IsValidDouble(scale) && scale > 0 ? scale : 1;
            }

            /// <summary>Where the visible details of a layout are, in pixels of the part of the page being drawn now.</summary>
            private static IEnumerable<Rectangle> DetailFrames(RhinoViewport page, Rhino.RhinoDoc doc)
            {
                var view = page.ParentView as RhinoPageView
                    ?? doc?.Views.GetPageViews().FirstOrDefault(v => v.MainViewport.Id == page.Id);
                if (view == null) yield break;
                foreach (var detail in view.GetDetailViews())
                {
                    if (!detail.Visible) continue;
                    var box = detail.Geometry.GetBoundingBox(true);
                    var a = page.WorldToClient(new Point3d(box.Min.X, box.Max.Y, 0)); // top left
                    var b = page.WorldToClient(new Point3d(box.Max.X, box.Min.Y, 0)); // bottom right
                    yield return Rectangle.FromLTRB((int)Math.Round(a.X), (int)Math.Round(a.Y), (int)Math.Round(b.X), (int)Math.Round(b.Y));
                }
            }
        }

        // The credit text wrapped for a viewport width, kept until the width or the credits change
        private List<string> _wrapped = new List<string>();
        private (int Width, int Size) _wrapFor = (-1, 0);

        /// <summary>
        /// Draws the credits in the chosen corner of the view. view: where the whole view (or a layout's detail) is, in pixels
        /// of the part being drawn now. It starts at 0,0 unless it is a detail, or Rhino draws the picture in tiles. The pieces
        /// outside the tile are cut off. scale: how much bigger or smaller than in a normal view to draw them, for a layout.
        /// </summary>
        private void DrawCredits(DisplayPipeline d, RhinoViewport viewport, Rectangle view, double scale)
        {
            // Hiding the component's preview, or disabling it, also hides the credits.
            if (Hidden || Locked || (_drawLines.Count == 0 && _logos.Count == 0)) return;
            // The text box sits right against the viewport edges. The logos keep their proportion
            // to the text, so their scale also counts the text size.
            double logoScale = scale * _size / DefaultSize;
            int pad = (int)Math.Round(4 * scale), size = Math.Max(1, (int)Math.Round(_size * scale));
            bool right = _corner == 1 || _corner == 3, top = _corner >= 2;

            // The credits are one line. It only wraps, at spaces, when it would be wider than the viewport.
            int maxW = Math.Max((int)Math.Ceiling(50 * scale), view.Width - 2 * pad);
            if (_wrapFor != (maxW, size))
            {
                _wrapped = Wrap(d, JoinCredits(_drawLines), maxW, size);
                _wrapFor = (maxW, size);
            }
            int lineH = (int)Math.Ceiling(size * 1.3);
            // Only the lines there is room for, so the credits don't run out of a small detail onto the page
            var lines = _wrapped.Take(Math.Max(0, (view.Height - 2 * pad) / lineH)).ToList();
            int textW = lines.Count > 0 ? lines.Max(l => Width(d, l, size)) : 0;
            int textH = lines.Count * lineH;
            var logoSizes = _logos.Select(b => new Size(Math.Max(1, (int)Math.Round(b.Width * logoScale)), Math.Max(1, (int)Math.Round(b.Height * logoScale)))).ToList();
            // The clear space left and right of each logo, to the edges and the other logos. Google asks for 10 pixels.
            // Mapbox asks for the size of its logo's round icon, which is as high as the logo. It grows with the logos, but it
            // doesn't get smaller than those 10 pixels.
            int minClear = (int)Math.Round(10 * Math.Max(scale, logoScale));
            var clear = _logoNames.Select((n, i) => n == "Mapbox" ? Math.Max(minClear, logoSizes[i].Height) : minClear).ToList();
            // Above the row of logos, the 10 pixels. Below it, 7, as on maps.google.com, so the logos sit close to the text
            // under them. Google asks for at least 5 there, so it doesn't get smaller than that.
            int above = minClear, below = (int)Math.Round(Math.Max(5 * scale, 7 * logoScale));
            // Between two logos, the bigger of their clear spaces. Gap(0) and the last one are to the edges of the view.
            int Gap(int i) => Math.Max(i > 0 ? clear[i - 1] : 0, i < clear.Count ? clear[i] : 0);
            int rowW = logoSizes.Sum(s => s.Width) + Enumerable.Range(0, clear.Count + 1).Sum(Gap);
            int logosH = logoSizes.Count > 0 ? logoSizes.Max(s => s.Height) : 0;

            // A vector print (a PDF, for example) is made of lines, areas and text, so text and logos are drawn another way there.
            // Rhino prints a layout with shaded details twice, as an image and then as vectors on top, so the credits are drawn
            // twice too. The two ways of drawing them have to land on each other.
            bool vector = !d.SupportsShading;

            // Text box in the corner, against the edges; the logos stacked beyond it (or in the corner when there is
            // no text), with clear space all round. No text box at all when the logos give every credit.
            int boxW = textW + 2 * pad, boxH = textH > 0 ? textH + 2 * pad : 0;
            if (lines.Count > 1) boxW = view.Width; // wrapped text: the box spans the whole viewport, edge to edge
            int boxY = top ? view.Top : view.Bottom - boxH;
            int logosY = top ? view.Top + boxH + above : view.Bottom - boxH - below - logosH;

            // Logos: drawn as they are, with their transparent backgrounds (no box behind them), if there is room for them
            if (_logos.Count > 0 && rowW <= view.Width && boxH + above + logosH + below <= view.Height)
            {
                if (_logoDisplay == null) _logoDisplay = _logos.Select(b => new DisplayBitmap(b)).ToList();
                int cx = right ? view.Right - rowW : view.Left;
                for (int i = 0; i < _logos.Count; i++)
                {
                    cx += Gap(i);
                    int cy = logosY + (logosH - logoSizes[i].Height) / 2;
                    // The logo is made at the print's own resolution, or an even part of it (to keep the file small), because
                    // its pixels would get uneven sizes otherwise, and rough edges
                    if (vector) DrawLogoAsAreas(d, logoScale == 1 ? _logos[i] : ScaledLogo(i, logoScale / Math.Ceiling(logoScale / 3.5)).Image, new Rectangle(new System.Drawing.Point(cx, cy), logoSizes[i]),
                        _logoNames[i] == "Mapbox" ? (_whiteLogo ? Color.White : Color.Black) : Color.Empty);
                    // On a Mac, Rhino 8 puts the bottom of the bitmap at the height it is given, not the top. Rhino 9 doesn't.
                    else d.DrawBitmap(logoScale == 1 ? _logoDisplay[i] : ScaledLogo(i, logoScale).Display, cx,
                        Rhino.Runtime.HostUtils.RunningOnOSX && Rhino.RhinoApp.ExeVersion < 9 ? cy + logoSizes[i].Height : cy);
                    cx += logoSizes[i].Width;
                }
            }

            // Text: on a light box so it can be read over any image
            if (boxH > 0)
            {
                int bx = right ? view.Right - boxW : view.Left;
                // In a vector print, a nearly solid box is drawn fully solid, to hide the image copy of the text behind it
                Color box = vector && _box.A >= 200 ? OnPaper(_box, false) : _box;
                d.Draw2dRectangle(new Rectangle(bx, boxY, boxW, boxH), Color.Transparent, 0, box);
                // Dark text, or white on a box that is dark and solid enough to show through it
                Color textColor = IsDark(_box) ? Color.White : Color.FromArgb(40, 40, 40);
                int cy = boxY + pad;
                foreach (var l in lines)
                {
                    // Rhino starts centered 2D text half its measured width left of the point, but ends it about 0.5% of the
                    // width too far right. Counting on that, every line starts (or ends) at the same distance from the edge.
                    double lw = Measure(d, l, size), lx = right ? bx + boxW - pad - lw * 1.005 : bx + pad;
                    // Drawn centered on the middle of its line, so the text sits in the middle of the box, not at its top
                    if (vector) DrawTextAsGeometry(d, viewport, l, textColor, lx, cy + lineH / 2.0, size);
                    else d.Draw2dText(l, textColor, new Point2d(lx + lw / 2.0, cy + lineH / 2.0), true, size, "Arial");
                    cy += lineH;
                }
            }
        }

        /// <summary>A logo made scale times as big as at the default text size in a normal view. Kept until another size is asked for.</summary>
        private (Bitmap Image, DisplayBitmap Display, double Scale) ScaledLogo(int index, double scale)
        {
            var logo = _logosScaled[index];
            if (logo.Image == null || logo.Scale != scale)
            {
                logo.Display?.Dispose();
                logo.Image?.Dispose();
                var image = Resized(_logosLarge[index], (int)Math.Round(_logos[index].Width * scale), (int)Math.Round(_logos[index].Height * scale));
                _logosScaled[index] = logo = (image, new DisplayBitmap(image), scale);
            }
            return logo;
        }

        /// <summary>
        /// Draws a logo in a vector print, which leaves out bitmaps: each row of pixels as thin filled rectangles, one for each
        /// stretch of the same color. See-through pixels are mixed with white, the color of paper, because not every print
        /// can draw see-through colors. frame: where the logo goes, which can be bigger than the logo has pixels.
        /// only: the color of a logo that has one color. Its edges are then drawn in that color or not at all, because a white
        /// logo would get too bold with edges mixed with white, and a black one would get a light rim over an image.
        /// </summary>
        private static void DrawLogoAsAreas(DisplayPipeline d, Bitmap logo, Rectangle frame, Color only)
        {
            int X(int x) => frame.Left + (int)Math.Round((double)x * frame.Width / logo.Width);
            int Y(int y) => frame.Top + (int)Math.Round((double)y * frame.Height / logo.Height);
            // The color to draw a pixel in, or nothing where the logo is see-through
            bool mac = Rhino.Runtime.HostUtils.RunningOnOSX;
            Color? Ink(int x, int y)
            {
                var c = logo.GetPixel(x, y);
                if (only != Color.Empty) return c.A >= 128 ? only : (Color?)null;
                return c.A >= 8 ? OnPaper(c, mac) : (Color?)null;
            }
            for (int y = 0; y < logo.Height; y++)
                for (int x = 0, n; x < logo.Width; x += n)
                {
                    var c = Ink(x, y);
                    for (n = 1; x + n < logo.Width && Ink(x + n, y) == c;) n++;
                    if (c == null) continue;
                    // One pixel into the next row, which is drawn over it, so that no thin gaps show between the rows
                    int overlap = y + 1 < logo.Height && Enumerable.Range(x, n).All(i => Ink(i, y + 1) != null) ? 1 : 0;
                    d.Draw2dRectangle(Rectangle.FromLTRB(X(x), Y(y), X(x + n), Y(y + 1) + overlap), Color.Transparent, 0, c.Value);
                }
        }

        /// <summary>
        /// The solid color a see-through color has on white paper. multiplied: the color is already multiplied by how solid it
        /// is, which is how the pixels of a bitmap come on a Mac.
        /// </summary>
        private static Color OnPaper(Color c, bool multiplied)
        {
            int Mix(int v) => Math.Min(255, (multiplied ? v : v * c.A / 255) + 255 - c.A);
            return Color.FromArgb(Mix(c.R), Mix(c.G), Mix(c.B));
        }

        /// <summary>
        /// Draws a line of text in a vector print, where Rhino makes 2D text bigger than asked for (1.6 times on a Mac). Text
        /// placed in the model has an exact size, so it is put on a plane facing the camera, as big as it should look.
        /// left and middle: the left end and the middle of the line, in pixels, as is size.
        /// </summary>
        private void DrawTextAsGeometry(DisplayPipeline d, RhinoViewport viewport, string text, Color color, double left, double middle, int size)
        {
            // The plane is halfway between the nearest and the farthest things the camera sees, so the text isn't cut off
            if (!viewport.GetFrustum(out _, out _, out _, out _, out double near, out double far)) return;
            var forward = viewport.CameraDirection;
            if (!forward.Unitize()) return;
            var plane = new Plane(viewport.CameraLocation + forward * (near + far) / 2, viewport.CameraX, viewport.CameraY);

            // The left end of the baseline, and how big a pixel is there. Arial's capitals are 0.716 of the text size, and 0.9%
            // more makes the line as long as Draw2dText's. The 0.263 was measured, to put it at the same height too.
            double baseline = middle + 0.263 * size;
            if (!OnPlane(viewport, plane, left, baseline, out Point3d origin) || !OnPlane(viewport, plane, left + 100, baseline, out Point3d along)) return;
            plane.Origin = origin;
            using (var text3d = new Text3d(text, plane, 0.7225 * size * origin.DistanceTo(along) / 100) { FontFace = "Arial" })
                d.Draw3dText(text3d, color);
        }

        /// <summary>The point of a plane seen at a pixel of the viewport.</summary>
        private static bool OnPlane(RhinoViewport viewport, Plane plane, double x, double y, out Point3d point)
        {
            var ray = viewport.ClientToWorld(new Point2d(x, y));
            bool hit = Rhino.Geometry.Intersect.Intersection.LinePlane(ray, plane, out double t);
            point = hit ? ray.PointAt(t) : Point3d.Unset;
            return hit;
        }

        /// <summary>Rhino's measure of the width of a line of text, in pixels.</summary>
        private static int Measure(DisplayPipeline d, string text, int size) => d.Measure2dText(text, new Point2d(0, 0), false, 0, size, "Arial").Width;

        /// <summary>Room to leave for the text: 2% more than Rhino's measure, so its end can't run past the box or the viewport edge.</summary>
        private static int Width(DisplayPipeline d, string text, int size) => (int)Math.Ceiling(Measure(d, text, size) * 1.02) + 2;

        /// <summary>Breaks text into lines no wider than maxWidth, at spaces (a single long word gets a line of its own).</summary>
        private static List<string> Wrap(DisplayPipeline d, string text, int maxWidth, int size)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;
            if (Width(d, text, size) <= maxWidth) { lines.Add(text); return lines; }
            string current = "";
            foreach (var word in text.Split(' '))
            {
                string tryLine = current.Length == 0 ? word : current + " " + word;
                if (current.Length > 0 && Width(d, tryLine, size) > maxWidth) { lines.Add(current); current = word; }
                else current = tryLine;
            }
            if (current.Length > 0) lines.Add(current);
            return lines;
        }
    }
}
