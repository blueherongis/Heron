# Documentation site

The site is built with [MkDocs Material](https://squidfunk.github.io/mkdocs-material/) from the `docs` folder and `mkdocs.yml`.
Pushing to master publishes it to GitHub Pages.

**Preview it** from the repository folder:

```
pip install -r tools/docs/requirements.txt
mkdocs serve
```

**Update the component pages** after components change, for example at each release. This needs a Mac with Rhino 8 and a
current build of Heron:

1. Run `tools/docs/run_export.sh <an empty folder>`. It opens Rhino and saves every component's image, icon and text. If it
   reports an error because Rhino was still starting, run it again.
2. Copy `components.json` to `docs/_data`, the files in `images` to `docs/assets/components` and those in `icons` to
   `docs/assets/icons`.
3. Preview the site, then commit the changes.

**Add your own text to a component's page** in `docs/_data/notes/<component>.md`, such as `decimate-topography.md`.

**Writing a page or tutorial?** Follow the [style guide](STYLE.md).
