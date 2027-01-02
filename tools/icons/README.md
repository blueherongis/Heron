# Component icons

Every current Heron component has its own icon. The drawings are code, so they can be changed and drawn again.

| What | Where |
|---|---|
| The drawings, and the list of which component gets which one | `icon_drawings.py` |
| The terrain shapes used in the topography icons, calculated from a small height surface | `terrain.py` |
| SVG copies, for print, the web or a later Rhino version | `svg` |
| The 24 x 24 pixel PNGs that Heron shows | `Heron/Resources/Icons` |

Only the PNGs go into the add-in. The scripts and the SVGs stay in this folder.

**The look**

- Tilted tiles and simple shapes in Heron blue with dark blue lines, and one subject per icon.
- Green is only for land. A white fill means the Lite version.
- An arrow above the subject is import (down) or export (up). The mark at the lower right is the service, such as a cloud for REST or a G for Google.
- Grasshopper shows the same picture in light and dark mode, so check both at the real size of 24 x 24 pixels.
- No company logos or logo colors. Google and Amazon don't allow them here without permission.

**Change an icon**

1. Edit its drawing in `icon_drawings.py`.
2. Run `python3 tools/icons/make_icons.py`. It needs Google Chrome.
3. Rebuild Heron, with Rebuild and not only Build, so the new picture gets in.

**Add an icon for a new component**

1. Add the component to the list `ICONS` at the end of `icon_drawings.py`, with a drawing and a mark, and run the script.
2. Add the new PNG to `Heron/Properties/Resources.resx`, the way the others are there.
3. In the component, return it as `Icon`: `Properties.Resources.icon_` and the name of the component in small letters.

Components in `Components/Deprecated` keep the icons they had.
