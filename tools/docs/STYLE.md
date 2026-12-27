# Style guide for the documentation site and tutorials

Follow this for every page, example file, picture and GIF, so they look and read like one set. To change something here,
change it everywhere it is used. *Lighten a topography mesh* (`docs/tutorials/decimate-topography.md`) is the model to
copy.

## Colors

| Used for | Color | Where it is set |
|---|---|---|
| **Heron blue**, in the logo | `#0084B4` | `docs/assets/heron-icon.png` |
| **Icon blues**, in the component icons | about `#30C0F0` to `#90D8F0` | the add-in's icons |
| Site header | `#546D78` (the theme's *blue grey*) | `primary` in `mkdocs.yml` |
| Links in dark mode | `#5E8BDE` | comes with the theme's *blue grey* |
| Links in light mode | `#4051B5` | the theme's own |
| Links under the mouse | `#0091EB` (the theme's *light blue*) | `accent` in `mkdocs.yml` |
| Behind component pictures and definitions | `#E9E9E4` | `docs/assets/heron.css`; drawn into the definition pictures |
| Groups in Grasshopper | `#78A0BE`, alpha 60 | each example file |
| Note panels in Grasshopper | `#FAEBB4` | each example file |
| Input panels in Grasshopper | white | each example file |
| Mesh edges in GIFs | `#788A96` | drawn into the GIF |
| The thing to look at in a GIF | red, `#D71919` | drawn into the GIF |
| Caption bar in GIFs | `#263238`, white text | drawn into the GIF |

**To decide:** the bright icon blues may clash with the grayer blues of the header, links and groups. One way to settle it
is to build the site's colors from Heron blue.

## Writing

- Plain, short sentences, spoken to the reader: "Turn on **Run**."
- Say what something does before how it works. Leave the inner workings to a guide, and link to it.
- **Bold** for things to click or type into, as they are labeled in Grasshopper. `Code style` for values, such as
  `EPSG:2056`.
- Link a component's name to its page the first time it appears.
- American spelling. Meters in the text, with the unit always given.
- Only give numbers that were measured by running the example file as it is.

## Tutorial pages

About one or two screens long, in this order:

1. A title that says what you will do, such as *Lighten a topography mesh*.
2. Two sentences: the problem, and what you will make.
3. The GIF.
4. The download button, then whether an account or key is needed.
5. A picture of the whole definition, which opens larger when clicked.
6. Numbered steps, matching the numbered groups in the file.
7. *Try it*: two or three things to change, with what to expect.
8. A link to a guide for more, and the data's credits in small text.

## Example Grasshopper files

- Built for the tutorial, with nothing extra. Name the file like its page: `decimate-topography.gh`.
- One group per step, named `1 Location`, `2 Topography` and so on, from left to right.
- A note panel at the top of each group, starting with `STEP 1.` and a short title.
- Wires run left to right and as flat as possible. Nothing overlaps, and no wire runs behind a component.
- Every input that isn't the default has its own visible panel, slider or toggle, with a name.
- Panels are narrow and fit their text. Panels feeding the same component are stacked together.
- Saved with Run and Set EAP off, so opening the file downloads nothing.
- No keys or tokens, no paths from your own computer, and free data where possible.
- State the Rhino units the file needs, in the first note and on the page.

## Pictures and GIFs

- **GIFs** are 960 × 600 pixels: a 960 × 540 picture with a 60 pixel caption bar *below* it, never over it.
- Everything shown fits inside the picture, with a margin of about 7%. The view doesn't move between frames.
- The caption gives the setting on the left and the result on the right.
- About 0.9 s per frame, longer on the first and last. Keep the file under about 2 MB.
- Show one idea per GIF, with Grasshopper's own red preview turned off.
- **Definition pictures** are drawn by Grasshopper at 1.5 times size. **Component pictures** come from the export script.
- Every picture has alt text that says what it shows.
