#!/usr/bin/env bash
# Builds what the flatpak manifest's "replays" module packages: the app, published for
# linux-x64 into ./publish, with the Decky plugin inside it.
#
#   packaging/flatpak/build.sh            publish only (runs on Windows too, from Git Bash)
#   packaging/flatpak/build.sh flatpak    then build RePlays.flatpak with flatpak-builder
#
# The flatpak step needs flatpak-builder, and the org.gnome.Platform and org.gnome.Sdk
# runtimes of the version the manifest names.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
python="${PYTHON:-$(command -v python3 || command -v python)}"

rm -rf "$here/publish"
dotnet publish "$root/RePlays.csproj" -r linux-x64 -c Release -o "$here/publish" "${@:2}"

(cd "$root/decky" && pnpm install --frozen-lockfile && pnpm run build)
"$python" "$root/decky/pack.py" "$here/publish/decky"

if [ "${1:-}" = "flatpak" ]; then
  cd "$here"
  flatpak-builder --user --force-clean --repo=repo build-dir io.github.lulzsun.RePlays.yml
  flatpak build-bundle repo RePlays.flatpak io.github.lulzsun.RePlays
  echo "built $here/RePlays.flatpak"
fi
