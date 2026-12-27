#! python3
# Exports everything the documentation site needs to know about Heron's components, from inside Rhino 8.
#
# For every visible Heron component it saves:
#   images/<slug>.png   the component as it looks on the Grasshopper canvas, at twice its normal size
#   icons/<slug>.png    its toolbar icon
#   components.json     its name, nickname, tab, description, inputs and outputs, exactly as Grasshopper reports them
#
# Run it with rhinocode after each release (see run_export.sh). HERON_DOCS_EXPORT sets the output folder.
import json, os, re, traceback
import clr, System, Rhino

OUT = "__OUT__"          # run_export.sh fills this in
ZOOM = 2.0               # image pixels per canvas unit
PAD_X, PAD_Y = 14, 8     # room round the component, so the wire grips at its sides aren't cut off
TAG = 20                 # extra room below for the black tag some components show, such as "WGS84" on Set SRS

log = open(os.path.join(OUT, "export.log"), "w")
def say(*a):
    log.write(" ".join(str(x) for x in a) + "\n"); log.flush()

def slug(name):
    """'Get REST Raster' -> 'get-rest-raster', used for file names and page addresses."""
    return re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-")

def plain(text):
    """Some defaults are folders on the computer running this script. Show them as a general description instead."""
    temp = System.IO.Path.GetTempPath()
    if text.startswith(temp):
        rest = text[len(temp):].strip("/\\")
        return ("HeronCache in the temporary folder" if rest == "HeronCache" else "The temporary folder" + ("/" + rest if rest else ""))
    return text

def default_values(p):
    """The values an input holds when nothing is wired to it, as text. Empty for inputs without defaults."""
    try:
        data = p.PersistentData
        return [plain(str(g)) for g in data.AllData(True) if str(g)]
    except Exception:
        return []

def describe(p):
    return {"name": p.Name, "nickname": p.NickName, "description": p.Description, "type": p.TypeName,
            "access": str(p.Access), "optional": bool(p.Optional), "defaults": default_values(p)}

try:
    gh = Rhino.RhinoApp.GetPlugInObject("Grasshopper"); gh.ShowEditor()
    clr.AddReference("Grasshopper")
    import Grasshopper
    from Grasshopper.Kernel import GH_Document, GH_Exposure, IGH_Component
    from System.Drawing import PointF, Color
    for d in ("images", "icons"):
        os.makedirs(os.path.join(OUT, d), exist_ok=True)

    srv = Grasshopper.Instances.ComponentServer
    canvas = Grasshopper.Instances.ActiveCanvas
    doc = GH_Document()
    doc.Enabled = False   # the components are only drawn, so nothing should solve or download
    Grasshopper.Instances.DocumentServer.AddDocument(doc)
    canvas.Document = doc

    result, version, seen = [], None, set()
    for proxy in list(srv.ObjectProxies):
        if proxy.Desc.Category != "Heron": continue
        name = proxy.Desc.Name
        # Old versions of components stay in Heron so old files still open, but they are hidden from the ribbon.
        if proxy.Obsolete or proxy.Exposure == GH_Exposure.hidden:
            say("skipped (hidden or old):", name); continue
        # Only components from Heron.gha itself: another add-in on this computer may also use the Heron tab.
        lib = srv.FindAssembly(proxy.LibraryGuid)
        if lib is None or lib.Name != "Heron":
            say("skipped (another add-in):", name, lib.Name if lib else None); continue
        try:
            obj = srv.EmitObject(proxy.Guid)
            s = slug(name)
            if s in seen: say("WARNING two components share the name", name); s += "-" + str(proxy.Guid)[:4]
            seen.add(s)
            obj.CreateAttributes(); obj.Attributes.Pivot = PointF(100, 100)
            doc.AddObject(obj, False)
            obj.Attributes.ExpireLayout(); obj.Attributes.PerformLayout()
            b = obj.Attributes.Bounds
            tag = TAG if getattr(obj, "Message", None) else 0
            vp = Grasshopper.GUI.Canvas.GH_Viewport()
            vp.Width = int((b.Width + 2 * PAD_X) * ZOOM); vp.Height = int((b.Height + tag + 2 * PAD_Y) * ZOOM)
            vp.Zoom = ZOOM
            vp.MidPoint = PointF(b.X + b.Width / 2, b.Y + (b.Height + tag) / 2)
            vp.ComputeProjection()
            bmp = canvas.GenerateHiResImageTile(vp, Color.Transparent)
            bmp.Save(os.path.join(OUT, "images", s + ".png"))
            size = [bmp.Width, bmp.Height]; bmp.Dispose()
            if obj.Icon_24x24 is not None: obj.Icon_24x24.Save(os.path.join(OUT, "icons", s + ".png"))
            ps = obj.Params
            result.append({"slug": s, "name": name, "nickname": proxy.Desc.NickName, "tab": proxy.Desc.SubCategory,
                "description": proxy.Desc.Description, "guid": str(proxy.Guid), "exposure": int(proxy.Exposure),
                "class": obj.GetType().FullName, "image_size": size,
                "inputs": [describe(p) for p in ps.Input], "outputs": [describe(p) for p in ps.Output]})
            doc.RemoveObject(obj, False)
        except Exception:
            say("FAILED", name, traceback.format_exc())
    for lib in srv.Libraries:
        if lib.Name == "Heron" or "Heron" in str(lib.Location): version = str(lib.Version); say("library", lib.Name, version, lib.Location)
    result.sort(key=lambda c: (c["tab"], c["exposure"], c["name"]))
    with open(os.path.join(OUT, "components.json"), "w", encoding="utf-8") as f:
        json.dump({"version": version, "components": result}, f, indent=1, ensure_ascii=False)
    say("exported", len(result))
    Grasshopper.Instances.DocumentServer.RemoveDocument(doc)
except Exception:
    say(traceback.format_exc())
say("DONE"); log.close()
