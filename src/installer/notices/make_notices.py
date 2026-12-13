"""Writes src/WriteWatch/THIRD-PARTY-NOTICES.txt from what the release build actually ships.

Run after `dotnet restore` (or any build) of src/WriteWatch, and again whenever a package is added,
removed or updated:

    python src/installer/notices/make_notices.py

It reads src/WriteWatch/obj/project.assets.json for the win-x64 target and lists:
  - every NuGet package that puts runtime or native files into the build (build-only tools such as
    the trimming tasks and the test packages are left out), with the license its .nuspec declares;
  - the .NET runtime packs the app references (Microsoft.NETCore.App, Microsoft.WindowsDesktop.App),
    with their LICENSE and Microsoft's THIRD-PARTY-NOTICES.TXT from the runtime pack.
Everything is read from the local NuGet cache; nothing is downloaded. It stops with an error if a
package declares a license this script has no text for, so the notices can't silently go stale.
"""
import json
import os
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
SRC = HERE.parent.parent
ASSETS = SRC / "WriteWatch" / "obj" / "project.assets.json"
OUT = SRC / "WriteWatch" / "THIRD-PARTY-NOTICES.txt"
TARGET = "net10.0-windows/win-x64"
NUGET = Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget" / "packages")

MIT_BODY = """Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""

# Packages whose files include other people's work with its own terms (none at present).
EXTRA: dict = {}

RUNTIME_PACKS = {
    "Microsoft.NETCore.App": ".NET runtime",
    "Microsoft.WindowsDesktop.App": ".NET Windows Desktop runtime (Windows Forms)",
}


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig").replace("\r\n", "\n").strip("\n")


def nuspec(pkg_dir: Path) -> str:
    specs = list(pkg_dir.glob("*.nuspec"))
    if not specs:
        sys.exit(f"No .nuspec in {pkg_dir}: restore the project first.")
    return specs[0].read_text(encoding="utf-8-sig")


def tag(spec: str, name: str) -> str:
    m = re.search(rf"<{name}[^>]*>([^<]*)</{name}>", spec)
    return m.group(1).strip() if m else ""


def license_text(expr: str, copyright_line: str) -> str:
    if expr == "MIT":
        return f"MIT License\n\n{copyright_line}\n\n{MIT_BODY}"
    if expr == "Apache-2.0":
        return f"{copyright_line}\n\nLicensed under the Apache License, Version 2.0 (full text at the end of this file)."
    sys.exit(f"No license text for '{expr}'. Add it to make_notices.py before shipping.")


def main() -> None:
    assets = json.loads(ASSETS.read_text(encoding="utf-8"))
    target = assets["targets"][TARGET]
    frameworks = assets["project"]["frameworks"]
    fw = frameworks[next(iter(frameworks))]

    sections, summary, uses_apache = [], [], False

    for name, title in RUNTIME_PACKS.items():
        # A Windows Forms-only app references "Microsoft.WindowsDesktop.App.WindowsForms".
        refs = fw.get("frameworkReferences", {})
        if not any(r == name or r.startswith(name + ".") for r in refs):
            continue
        pack = next(d for d in fw["downloadDependencies"] if d["name"] == f"{name}.Runtime.win-x64")
        version = pack["version"].strip("[]").split(",")[0].strip()
        pack_dir = NUGET / f"{name}.runtime.win-x64".lower() / version
        lic = next(p for p in (pack_dir / "LICENSE.TXT", pack_dir / "LICENSE") if p.exists())
        body = read(lic)
        notices = pack_dir / "THIRD-PARTY-NOTICES.TXT"
        if notices.exists():
            body += "\n\n" + "-" * 72 + f"\n{title}: third-party notices (THIRD-PARTY-NOTICES.TXT from the runtime pack)\n" + "-" * 72 + "\n\n" + read(notices)
        summary.append((f"{title} {version} (Microsoft)", tag(nuspec(pack_dir), "license") or "MIT"))
        sections.append((f"{title} {version}", body))

    for key, entry in sorted(target.items(), key=lambda kv: kv[0].lower()):
        if entry.get("type") != "package" or not ({"runtime", "native"} & set(entry)):
            continue
        pkg, version = key.split("/")
        spec = nuspec(NUGET / pkg.lower() / version)
        expr = tag(spec, "license")
        uses_apache |= expr == "Apache-2.0"
        copyright_line = tag(spec, "copyright") or f"Copyright (c) the {pkg} authors"
        copyright_line = copyright_line.replace("©", "Copyright (c)")
        summary.append((f"{pkg} {version}", expr))
        sections.append((f"{pkg} {version}", license_text(expr, copyright_line)))
        if pkg in EXTRA:
            title, lic, text = EXTRA[pkg]
            summary.append((title, lic))
            sections.append((title, text))

    width = max(len(n) for n, _ in summary)
    out = [
        "Write Watch: third-party notices",
        "",
        "Write Watch is released under the MIT License (see LICENSE.txt). The release build is",
        "self-contained, so it also includes the open-source components below. Each one keeps",
        "its own license, reproduced in this file.",
        "",
    ]
    out += [f"  {n.ljust(width)}  {lic}" for n, lic in summary]
    for title, body in sections:
        out += ["", "", "=" * 72, title, "=" * 72, "", body]
    if uses_apache:
        out += ["", "", "=" * 72, "Apache License, Version 2.0", "=" * 72, "", read(HERE / "apache-2.0.txt")]
    OUT.write_text("\n".join(out) + "\n", encoding="utf-8", newline="\r\n")
    print(f"Wrote {OUT} ({len(summary)} components).")


if __name__ == "__main__":
    main()
