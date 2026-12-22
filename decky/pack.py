"""Packs the built plugin the way Decky Loader installs one: a zip with a single folder.

usage: pack.py <output folder>   (writes RePlays.zip and version.txt there)
"""
import json
import os
import sys
import zipfile

here = os.path.dirname(os.path.abspath(__file__))
out = sys.argv[1]
os.makedirs(out, exist_ok=True)
files = ["plugin.json", "package.json", "main.py", "dist/index.js"]
with zipfile.ZipFile(os.path.join(out, "RePlays.zip"), "w", zipfile.ZIP_DEFLATED) as plugin:
    for name in files:
        # fixed timestamps, so the same sources give the same zip
        info = zipfile.ZipInfo("RePlays/" + name, date_time=(2020, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        with open(os.path.join(here, name), "rb") as source:
            plugin.writestr(info, source.read())
    with open(os.path.join(here, "..", "LICENSE"), "rb") as source:
        info = zipfile.ZipInfo("RePlays/LICENSE", date_time=(2020, 1, 1, 0, 0, 0))
        info.external_attr = 0o644 << 16
        plugin.writestr(info, source.read())
with open(os.path.join(here, "package.json"), encoding="utf-8") as package:
    version = json.load(package)["version"]
with open(os.path.join(out, "version.txt"), "w", encoding="utf-8", newline="\n") as file:
    file.write(version + "\n")
print("packed RePlays.zip", version)
