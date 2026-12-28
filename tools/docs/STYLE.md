# Style guide for the documentation site and tutorials

Follow this for every page, example file, picture and GIF, so they look and read like one set. To change something here,
change it everywhere it is used. *Lighten a topography mesh* (`docs/tutorials/decimate-topography.md`) is the model to
copy.

## Colors

| Used for | Color | Where it is set |
|---|---|---|
| **Heron blue**, in the logo | `#0084B4` | `docs/assets/heron-icon.png` |
| **Icon blues**, in the component icons | about `#30C0F0` to `#90D8F0` | the add-in's icons |
| Site header and buttons | `#00658A`, a darker Heron blue | `docs/assets/heron.css` |
| Links in dark mode | `#5CC4EC` | `docs/assets/heron.css` |
| Links in light mode | `#00719A` | `docs/assets/heron.css` |
| Links under the mouse | `#0084B4`, or `#90D8F0` in dark mode | `docs/assets/heron.css` |
| Canvas behind animations and pictures of Grasshopper | `#F1F1EC`, 50% transparent, or `#8C9BA3`, 75% transparent, in dark mode | `docs/assets/heron.css` |
| Groups in Grasshopper | `#0084B4`, alpha 50 | each example file |
| Note panels in Grasshopper | `#FAEBB4` | each example file |
| Input panels in Grasshopper | white | each example file |
| Mesh edges in animations | `#467D94` | drawn into the animation |
| The thing to look at in an animation | red, `#FF0000` | drawn into the animation |
| Caption bar in animations | `#00384E`, white text | drawn into the animation |

The blues are all shades of Heron blue, so they go with the logo and the icons. Pick any new blue the same way.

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
3. The animation.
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

## Pictures and animations

- **Animations** are animated WebP files, which work like GIFs in every current browser. A GIF pixel is either fully
  transparent or not at all, so its edges look jagged. WebP edges are smooth, and it has full color.
- They are 1600 x 1000 pixels: a 1600 x 900 picture with a 100 pixel caption bar *below* it, never over it. That is about
  twice the size they show at, so lines stay sharp.
- Capture the frames from Rhino at 4800 x 2700 with a transparent background and scaled lines, then shrink them. That
  smooths the mesh edges.
- The background is transparent, and the `.canvas` style puts the same canvas color behind it as the Grasshopper pictures.
  Check it in light and dark mode.
- Everything shown fits inside the picture, with a margin of about 7%. The view doesn't move between frames.
- The caption gives the setting on the left and the result on the right.
- About 0.9 s per frame, longer on the first and last. Keep the file under about 2 MB.
- Show one idea per animation, with Grasshopper's own red preview turned off.
- **Definition pictures** have a transparent background and the `.canvas` style, because black wires would disappear on a
  dark page. Clicking one opens a larger copy with a solid background.
- **Component pictures** come from the export script, and get the same canvas color.
- Pictures and buttons have the same rounded corners, set once as `--heron-radius` in `docs/assets/heron.css`.
- Every picture has alt text that says what it shows.
