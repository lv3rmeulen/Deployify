#!/usr/bin/env bash
# Writes the release notes for a tag from CHANGELOG.md, as Markdown on stdout.
#
#   tools/release-notes.sh <tag> [<previous tag>]
#
# Deployify keeps every change under "## [Unreleased]" in CHANGELOG.md. The notes for a release
# are the entries the changelog at <tag> has and the changelog at the previous tag doesn't,
# grouped under the Keep a Changelog headings (Added, Changed, ...). An entry whose wording
# changed between the tags counts as new.
#
# Unless it's given, the previous tag is the newest earlier stable tag for a stable release (so
# 1.1.0 lists what every 1.1.0 prerelease added), or the newest earlier tag of any kind for a
# prerelease or when there is no earlier stable tag. With GITHUB_REPOSITORY set (as it is in
# Actions), the notes end with a link that compares the two tags.
#
# Needs the tags and enough history to reach both of them (fetch-depth: 0).
set -euo pipefail
cd "$(dirname "$0")/.."

tag="${1:?usage: tools/release-notes.sh <tag> [<previous tag>]}"
previous="${2:-}"

if [[ -z "$previous" ]]; then
  # Oldest to newest, with prereleases before their release (1.0.0-rc.1 < 1.0.0).
  mapfile -t earlier < <(
    git -c versionsort.suffix=- tag --list 'v*' --sort=v:refname \
      | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$' \
      | awk -v t="$tag" '$0 == t { exit } { print }'
  )
  for ((i = ${#earlier[@]} - 1; i >= 0; i--)); do
    if [[ "$tag" == *-* || "${earlier[i]}" != *-* ]]; then
      previous="${earlier[i]}"
      break
    fi
  done
  if [[ -z "$previous" && ${#earlier[@]} -gt 0 ]]; then
    previous="${earlier[-1]}"
  fi
fi

# One line per entry under [Unreleased]: section, entry with spaces collapsed (to compare by),
# and the entry as written, its line breaks as \001. Prints nothing for a ref without the file.
entries() {
  { git show "$1:CHANGELOG.md" 2>/dev/null || true; } | tr -d '\r' | awk '
    function close_entry() {
      if (entry != "" && section != "") {
        sub(/(\001[ \t]*)+$/, "", entry)
        key = entry
        gsub(/[\001 \t]+/, " ", key)
        print section "\t" key "\t" entry
      }
      entry = ""
    }
    /^## / {
      close_entry()
      if (inside) exit
      inside = (tolower($0) ~ /^## \[unreleased\][ \t]*$/)
      next
    }
    !inside { next }
    /^### / { close_entry(); section = substr($0, 5); next }
    /^- / { close_entry(); entry = $0; next }
    entry != "" && (/^  / || /^[ \t]*$/) { entry = entry "\001" $0; next }
    { close_entry() }
    END { close_entry() }'
}

old="$(mktemp)"
trap 'rm -f "$old"' EXIT
if [[ -n "$previous" ]]; then
  entries "$previous" | cut -f2 > "$old"
fi

entries "$tag" | awk -F '\t' -v since="${previous:-the first release}" '
  FILENAME == ARGV[1] { seen[$0] = 1; next }
  $2 in seen { next }
  {
    if (!($1 in count)) { sections[++n] = $1 }
    body[$1, ++count[$1]] = $3
  }
  END {
    split("Added Changed Deprecated Removed Fixed Security", known, " ")
    for (k = 1; k <= 6; k++) { order[++m] = known[k]; listed[known[k]] = 1 }
    for (k = 1; k <= n; k++) if (!(sections[k] in listed)) order[++m] = sections[k]
    for (k = 1; k <= m; k++) {
      s = order[k]
      if (!(s in count)) continue
      printf "%s### %s\n\n", (printed++ ? "\n" : ""), s
      for (i = 1; i <= count[s]; i++) {
        text = body[s, i]
        gsub(/\001/, "\n", text)
        print text
      }
    }
    if (!printed) print "No changelog entries were added since " since "."
  }' "$old" -

if [[ -n "$previous" && -n "${GITHUB_REPOSITORY:-}" ]]; then
  printf '\n**Full changelog**: https://github.com/%s/compare/%s...%s\n' \
    "$GITHUB_REPOSITORY" "$previous" "$tag"
fi
