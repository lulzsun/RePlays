#!/usr/bin/env bash
# Builds what the flatpak manifest's "replays" module packages: the app, published for
# linux-x64 into ./publish, with the Decky plugin inside it.
#
#   packaging/flatpak/build.sh            publish only (runs on Windows too, from Git Bash)
#   packaging/flatpak/build.sh flatpak    then build RePlays.flatpak with flatpak-builder
#
# Anything after that goes to dotnet publish, such as /p:Version=1.2.3.
#
# With FLATPAK_REPO_URL set to where ./repo will be served from, an install of the bundle
# takes its updates from there.
#
# The flatpak step needs flatpak-builder and the flathub remote added for the user; the
# runtime and SDK the manifest names are installed from it.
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
  flatpak-builder --user --install-deps-from=flathub --force-clean --repo=repo build-dir io.github.lulzsun.RePlays.yml
  # the bundle says where its runtime is, for an install on a system without it
  flatpak build-bundle --runtime-repo=https://dl.flathubusercontent.com/repo/flathub.flatpakrepo ${FLATPAK_REPO_URL:+--repo-url="$FLATPAK_REPO_URL"} \
    repo RePlays.flatpak io.github.lulzsun.RePlays
  echo "built $here/RePlays.flatpak"
fi
