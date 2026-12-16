#!/usr/bin/env python3
"""Make the zip of Mac GDAL files that Heron.csproj puts in the Mac version of Heron.

Only needed when GDAL is updated. Run it on a Mac with conda. See README.md in this folder.

    python3 make_bundle.py 3.12.1

Downloads that GDAL version from conda-forge, writes mac_gdal/gdal-3.12.1-mac.zip and
puts the version and the hash of the zip in Heron.csproj.
"""
import hashlib, json, os, re, shutil, subprocess, sys, tempfile, zipfile

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
PROJECT = os.path.join(ROOT, "Heron", "Heron.csproj")

WRAPPERS = ["libgdal_wrap.dylib", "libogr_wrap.dylib", "libosr_wrap.dylib", "libgdalconst_wrap.dylib"]
# TileDB alone adds about 40 MB per processor type and the Windows version of Heron does not have it either
SKIP_PLUGINS = {"gdal_TileDB.dylib"}


def package_files(env):
    """Map each file of a conda environment to the original file in the package cache.

    The installed copies have the path of the environment written into them, the originals do not."""
    files, packages = {}, {}
    meta = os.path.join(env, "conda-meta")
    for name in sorted(os.listdir(meta)):
        if not name.endswith(".json"):
            continue
        with open(os.path.join(meta, name)) as f:
            package = json.load(f)
        source = package["extracted_package_dir"]
        for path in package["files"]:
            original = os.path.join(source, path)
            if os.path.exists(original) or os.path.islink(original):
                files[path] = (original, package["name"])
        packages[package["name"]] = package
    return files, packages


def resolve(files, path):
    """Follow links inside the environment, which can cross from one package to another."""
    original, package = files[path]
    while os.path.islink(original):
        path = os.path.normpath(os.path.join(os.path.dirname(path), os.readlink(original)))
        original, package = files[path]
    return original, package


def linked_libraries(library):
    lines = subprocess.run(["otool", "-L", library], check=True, capture_output=True, text=True).stdout.splitlines()[1:]
    own = subprocess.run(["otool", "-D", library], check=True, capture_output=True, text=True).stdout.splitlines()[1:]
    names = [line.split(" (")[0].strip() for line in lines]
    for name in names:
        if name in own or name.startswith(("/usr/lib/", "/System/")):
            continue
        if not name.startswith(("@rpath/", "@loader_path/")):
            sys.exit(f"{library} links to {name}, which other computers will not have")
        yield os.path.basename(name)


def collect(env):
    files, packages = package_files(env)
    wanted = [("lib/" + name, name) for name in WRAPPERS]
    for path in sorted(files):
        folder, name = os.path.split(path)
        if folder == "lib/gdalplugins" and name.endswith(".dylib") and name not in SKIP_PLUGINS:
            wanted.append((path, "plugins/" + name))
    result, sources, used = {}, {}, set()
    while wanted:
        path, target = wanted.pop()
        if target in result:
            continue
        original, package = resolve(files, path)
        if original in sources:
            sys.exit(f"{target} and {sources[original]} are the same library, so it would be loaded twice")
        sources[original] = target
        result[target] = original
        used.add(package)
        wanted += [("lib/" + name, name) for name in linked_libraries(original)]
    result["plugins/drivers.ini"] = resolve(files, "lib/gdalplugins/drivers.ini")[0]
    return result, files, {name: packages[name] for name in used}


def make_bundle(arm64, x64, output):
    contents, notices = {}, []
    for platform, env in (("osx-arm64", arm64), ("osx-x64", x64)):
        libraries, files, used = collect(env)
        contents.update({f"{platform}/{target}": original for target, original in libraries.items()})
        notices += [f"{platform}  {p['name']} {p['version']}  {p.get('license')}  {p['url']}" for _, p in sorted(used.items())]
    # The data files are the same for both processor types
    for path in files:
        for source, target in (("share/gdal/", "data/"), ("share/proj/", "share/")):
            if path.startswith(source):
                contents[target + path[len(source):]] = resolve(files, path)[0]

    with zipfile.ZipFile(output, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        def add(name, data):
            info = zipfile.ZipInfo(name, (2000, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            z.writestr(info, data)
        for name in sorted(contents):
            with open(contents[name], "rb") as f:
                add(name, f.read())
        add("MAC-LIBRARIES.txt", "Mac libraries from conda-forge, with the license and source package of each\n\n" + "\n".join(notices) + "\n")

    with open(output, "rb") as f:
        digest = hashlib.sha256(f.read()).hexdigest()
    print(f"{output}: {len(contents)} files, {os.path.getsize(output) / 1e6:.0f} MB, SHA256 {digest}")
    return digest


def create_environment(folder, platform, version):
    conda = os.environ.get("CONDA_EXE") or shutil.which("conda")
    if not conda:
        sys.exit("conda was not found. Install Miniconda or Miniforge first")
    env = os.path.join(folder, platform)
    subprocess.run([conda, "create", "-y", "-q", "-p", env, "-c", "conda-forge", "--override-channels",
                    "--platform", platform, "gdal-csharp", "libgdal=" + version], check=True)
    return env


def update_project(version, digest):
    with open(PROJECT, "rb") as f:
        text = f.read()
    for name, value in (("MacGdalVersion", version), ("MacGdalHash", digest)):
        text, count = re.subn(f"<{name}>[^<]*</{name}>".encode(), f"<{name}>{value}</{name}>".encode(), text)
        if count != 1:
            sys.exit(f"{name} was not found in {PROJECT}")
    with open(PROJECT, "wb") as f:
        f.write(text)


def main(version):
    output = os.path.join(ROOT, "mac_gdal", f"gdal-{version}-mac.zip")
    os.makedirs(os.path.dirname(output), exist_ok=True)
    with tempfile.TemporaryDirectory() as folder:
        environments = [create_environment(folder, platform, version) for platform in ("osx-arm64", "osx-64")]
        digest = make_bundle(*environments, output)
    update_project(version, digest)


if __name__ == "__main__":
    if len(sys.argv) != 2 or not re.fullmatch(r"\d+\.\d+\.\d+", sys.argv[1]):
        sys.exit(__doc__)
    main(sys.argv[1])
