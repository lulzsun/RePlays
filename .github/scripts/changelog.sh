#!/usr/bin/env bash
# Writes the changelog of a build to stdout: the commits after a tag, newest first, under a
# heading for each day.
#
#   changelog.sh [--notes] [previous tag]
#
# Without --notes every commit is listed. That is the file bundled with the app (see
# Classes/Utils/Changelog.cs), which finds the build a user came from by its commit. With
# --notes only what a user would notice is, for the notes of the release.
# Without a tag the latest 200 commits are listed.
set -euo pipefail

notes=false
if [ "${1:-}" = "--notes" ]; then notes=true; shift; fi
previous="${1:-}"

if [ -n "$previous" ]; then range=("$previous..HEAD"); else range=(-n 200 HEAD); fi

git log --no-merges --date=short --format='%ad%x09%h%x09%s' "${range[@]}" \
  | { if $notes; then grep -E $'\t(feat|fix|perf)(\\([^)]*\\))?!?: ' || true; else cat; fi; } \
  | awk -F '\t' '
      $1 != day { if (day != "") print ""; day = $1; print "## " day }
      { print "- " $2 " " $3 }'
