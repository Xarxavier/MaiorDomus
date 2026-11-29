#!/usr/bin/env bash
# Blocks personal or machine-identifying data from entering this public repository.
#
# Usage:
#   scripts/privacy-check.sh --staged          scan lines added in the staged diff (pre-commit)
#   scripts/privacy-check.sh --all             scan every tracked file (CI / manual audit)
#   scripts/privacy-check.sh --message <file>  scan a commit message (commit-msg)
#
# Extra private terms (project names, usernames, domains...) go in `.privacy-denylist`
# at the repository root, one per line. That file is gitignored so the terms
# themselves never get published. CI can supply it through PRIVACY_DENYLIST.

set -euo pipefail

mode="${1:---staged}"
root="$(git rev-parse --show-toplevel)"
self="scripts/privacy-check.sh"

patterns=(
  'abs-windows-user-path|[A-Za-z]:[\\/]+Users[\\/]+[A-Za-z0-9_]'
  'abs-unix-home-path|/home/[A-Za-z0-9_]'
  'abs-macos-user-path|/Users/[A-Za-z0-9_]'
  'email|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}'
  'phone|\+[0-9]{8,15}'
  'ipv4|(^|[^0-9.])([0-9]{1,3}\.){3}[0-9]{1,3}([^0-9.]|$)'
  'private-key|-----BEGIN [A-Z ]*PRIVATE KEY-----'
)

# Placeholders that are safe to publish.
allow='@example\.(com|org|net)|noreply@|\+1555[0-9]*|(^|[^0-9.])(127\.0\.0\.1|0\.0\.0\.0)([^0-9.]|$)'

denylist=()
if [[ -f "$root/.privacy-denylist" ]]; then
  while IFS= read -r term; do
    term="${term%$'\r'}"
    [[ -z "$term" || "$term" == \#* ]] && continue
    denylist+=("$term")
  done < "$root/.privacy-denylist"
fi
if [[ -n "${PRIVACY_DENYLIST:-}" ]]; then
  IFS=',' read -ra extra <<< "$PRIVACY_DENYLIST"
  denylist+=("${extra[@]}")
fi

findings=0

report() { # location, rule
  echo "privacy-check: [$2] $1" >&2
  findings=$((findings + 1))
}

scan_line() { # location, text
  local loc="$1" text="$2" entry rule regex term hit
  for entry in "${patterns[@]}"; do
    rule="${entry%%|*}"
    regex="${entry#*|}"
    hit="$(grep -oE -- "$regex" <<< "$text" || true)"
    [[ -z "$hit" ]] && continue
    hit="$(grep -vE -- "$allow" <<< "$hit" || true)"
    [[ -n "$hit" ]] && report "$loc" "$rule"
  done
  for term in "${denylist[@]}"; do
    grep -qiF -- "$term" <<< "$text" && report "$loc" "denylisted-term"
  done
  return 0
}

case "$mode" in
  --staged)
    file=""
    lineno=0
    while IFS= read -r line; do
      case "$line" in
        '+++ b/'*) file="${line#+++ b/}" ;;
        '@@'*) lineno="$(sed -E 's/^@@ -[0-9,]+ \+([0-9]+).*/\1/' <<< "$line")" ;;
        '+'*)
          [[ "$file" != "$self" ]] && scan_line "$file:$lineno" "${line#+}"
          lineno=$((lineno + 1))
          ;;
      esac
    done < <(git diff --cached -U0 --no-color --diff-filter=ACMR)
    # Staged file names can leak too.
    while IFS= read -r name; do scan_line "path:$name" "$name"; done \
      < <(git diff --cached --name-only --diff-filter=ACR)
    if command -v gitleaks >/dev/null 2>&1; then
      gitleaks git --pre-commit --staged --redact --no-banner "$root" || findings=$((findings + 1))
    fi
    ;;
  --all)
    # One grep pass per rule over the whole tree; per-line scanning is too slow here.
    cd "$root"
    files=()
    while IFS= read -r name; do
      [[ "$name" == "$self" ]] && continue
      files+=("$name")
      scan_line "path:$name" "$name"
    done < <(git ls-files --cached --others --exclude-standard)
    (( ${#files[@]} == 0 )) && exit 0
    for entry in "${patterns[@]}"; do
      rule="${entry%%|*}"
      regex="${entry#*|}"
      while IFS= read -r hit; do
        # hit = file:line:match
        match="${hit#*:*:}"
        grep -qE -- "$allow" <<< "$match" && continue
        report "${hit%:"$match"}" "$rule"
      done < <(grep -nHoIE -- "$regex" "${files[@]}" || true)
    done
    for term in "${denylist[@]}"; do
      while IFS= read -r hit; do
        report "$(cut -d: -f1,2 <<< "$hit")" "denylisted-term"
      done < <(grep -nHiIF -- "$term" "${files[@]}" || true)
    done
    ;;
  --message)
    n=0
    while IFS= read -r line || [[ -n "$line" ]]; do
      n=$((n + 1))
      [[ "$line" == \#* ]] && continue
      scan_line "commit-message:$n" "$line"
    done < "$2"
    ;;
  *)
    echo "usage: $0 --staged | --all | --message <file>" >&2
    exit 2
    ;;
esac

if (( findings > 0 )); then
  echo "privacy-check: $findings finding(s). Remove personal paths/data before committing." >&2
  exit 1
fi
