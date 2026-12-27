"""Makes the component pages of the documentation site.

MkDocs runs this while it builds (see "hooks" in mkdocs.yml). It reads docs/_data/components.json, which
export_components.py saved from Rhino, and makes one page per component plus the Components overview. The pages only
exist in the built site, so there are no generated Markdown files to keep up to date.

To add hand-written text to a component's page, put it in docs/_data/notes/<slug>.md, for example
docs/_data/notes/decimate-topography.md. It shows below the description.
"""
import html
import json
import re
from itertools import groupby
from pathlib import Path

from mkdocs.structure.files import File

# The order of the tabs on the Heron ribbon.
TABS = ["GIS Import | Export", "Point Cloud", "GIS Tools", "GIS REST", "GIS API", "Utilities"]


def load(config):
    path = Path(config["docs_dir"]) / "_data" / "components.json"
    return json.loads(path.read_text(encoding="utf-8"))


def rich(text):
    """A Grasshopper description as safe HTML: symbols escaped, line breaks kept, web addresses made into links."""
    text = html.escape((text or "").strip().replace("\r\n", "\n"), quote=False)
    # Leave a full stop or bracket after an address out of the link. Addresses with {z} are patterns, not real pages.
    text = re.sub(r"https?://[^\s<>]*[^\s<>.,;:)'\"]",
                  lambda m: m[0] if "{" in m[0] or text[m.end():m.end() + 1] == "{"
                  else f'<a href="{m[0]}">{m[0]}</a>', text)
    return text.replace("\n", "<br>")


def table(params, is_input):
    """The inputs or outputs as a table. Raw HTML, so symbols in the descriptions can't be mistaken for Markdown."""
    head = "<tr><th>Name</th><th>Nickname</th><th>Description</th><th>Type</th></tr>"
    rows = []
    for p in params:
        kind = html.escape(p["type"])
        if p["access"] != "item":
            kind += f' <small>({p["access"]})</small>'
        text = rich(p["description"])
        if is_input:
            if p["defaults"]:
                text += f'<br><small>Default: <code>{html.escape(", ".join(p["defaults"]))}</code></small>'
            elif p["optional"]:
                text += "<br><small>Optional</small>"
        rows.append(f'<tr><td>{html.escape(p["name"])}</td><td><code>{html.escape(p["nickname"])}</code></td>'
                    f"<td>{text}</td><td>{kind}</td></tr>")
    return ('<div class="params"><table><thead>'
            + head + "</thead><tbody>" + "".join(rows) + "</tbody></table></div>")


def link(c):
    """The component's icon and name as one link, for the overview and the lists of related components."""
    return f'[![](../assets/icons/{c["slug"]}.png) {c["name"]}]({c["slug"]}.md)'


def grid(components):
    return '<div class="components" markdown>\n' + "\n".join(link(c) for c in components) + "\n</div>\n"


def component_page(c, everything, notes):
    # Related components are the ones in the same group of the same tab on the ribbon.
    related = [o for o in everything
               if (o["tab"], o["exposure"]) == (c["tab"], c["exposure"]) and o is not c]
    width = c["image_size"][0] // 2      # the images are saved at twice their size, so they stay sharp
    first = re.split(r"(?<=\.)\s", c["description"].strip())[0]
    parts = ["---", "title: " + json.dumps(c["name"]), "description: " + json.dumps(first), "---", "",
             f'# ![](../assets/icons/{c["slug"]}.png){{ .icon }} {c["name"]}', "",
             f'<p class="tab">{html.escape(c["tab"])}</p>', "",
             f'![{c["name"]} on the Grasshopper canvas](../assets/components/{c["slug"]}.png)'
             f'{{ .component width="{width}" }}', "",
             f'<p>{rich(c["description"])}</p>', ""]
    if notes:
        parts += [notes, ""]
    if c["inputs"]:
        parts += ["## Inputs", "", table(c["inputs"], True), ""]
    if c["outputs"]:
        parts += ["## Outputs", "", table(c["outputs"], False), ""]
    if related:
        parts += ["## Related components", "", grid(related)]
    return "\n".join(parts)


def overview(data):
    parts = ["# Components", "",
             f'Heron {data["version"]} has {len(data["components"])} components, on six panels of the Heron tab in '
             "Grasshopper. Choose one to see what it does, with its inputs and outputs.", ""]
    for tab in TABS:
        parts += [f"## {tab}", ""]
        own = [c for c in data["components"] if c["tab"] == tab]
        for _, group in groupby(own, key=lambda c: c["exposure"]):
            parts.append(grid(list(group)))
    return "\n".join(parts)


def on_config(config):
    """Fills the empty Components section of the menu with a page per component, grouped by tab."""
    data = load(config)
    unknown = {c["tab"] for c in data["components"]} - set(TABS)
    if unknown:
        raise ValueError(f"Add these tabs to TABS in component_pages.py: {sorted(unknown)}")
    menu = ["components/index.md"]
    for tab in TABS:
        own = sorted((c for c in data["components"] if c["tab"] == tab), key=lambda c: c["name"].lower())
        menu.append({tab: [{c["name"]: f'components/{c["slug"]}.md'} for c in own]})
    for section in config["nav"]:
        if "Components" in section:
            section["Components"] = menu
    return config


def on_files(files, config):
    """Adds the generated pages to the site."""
    data = load(config)
    notes = Path(config["docs_dir"]) / "_data" / "notes"
    files.append(File.generated(config, "components/index.md", content=overview(data)))
    for c in data["components"]:
        note = notes / f'{c["slug"]}.md'
        text = note.read_text(encoding="utf-8") if note.exists() else ""
        files.append(File.generated(config, f'components/{c["slug"]}.md',
                                    content=component_page(c, data["components"], text)))
    return files
