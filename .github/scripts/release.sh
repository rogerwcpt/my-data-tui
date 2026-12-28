#!/usr/bin/env bash
# Publish self-contained my-data-tui and mydb-cli binaries and create the next patch release.
#
# The highest vMAJOR.MINOR.PATCH tag wins, and this script adds one to the
# patch. With no such tag, the first release is v0.3.0. To open a new minor
# or major, create that tag (v0.4.0, v1.0.0). The next push continues from it.
#
# GitHub Actions supplies GITHUB_TOKEN. gh uses that. There is no personal
# access token in this script.
#
# The macOS runner's /bin/bash is 3.2. Keep this script compatible with it.

set -euo pipefail

RIDS=(osx-arm64 linux-x64 win-x64)
asset_total=$(( ${#RIDS[@]} + 1 ))

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work_root=${RUNNER_TEMP:-${TMPDIR:-/tmp}}
work_root=${work_root%/}
publish_root="$work_root/mydb-publish"
dist_root="$work_root/mydb-dist"
published_version=""

die() {
  printf '%s\n' "$*" >&2
  exit 1
}

tui_binary_name() {
  case "${1:-}" in
    win-*) printf '%s\n' "my-data-tui.exe" ;;
    *) printf '%s\n' "my-data-tui" ;;
  esac
}

cli_binary_name() {
  case "${1:-}" in
    win-*) printf '%s\n' "mydb-cli.exe" ;;
    *) printf '%s\n' "mydb-cli" ;;
  esac
}

archive_name() {
  local version=$1
  local rid=$2
  local ver=${version#v}
  case "$rid" in
    win-*) printf 'my-data-tui-%s-%s.zip\n' "$ver" "$rid" ;;
    *) printf 'my-data-tui-%s-%s.tar.gz\n' "$ver" "$rid" ;;
  esac
}

# Empty input starts the history at v0.3.0.
bump_version() {
  local latest=${1:-}
  local patch
  if [ -z "$latest" ]; then
    printf '%s\n' "v0.3.0"
    return 0
  fi
  if [[ ! "$latest" =~ ^v([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    printf 'Unusable version tag: %s\n' "$latest" >&2
    return 1
  fi
  # 10# keeps a hand-made tag such as v0.3.08 in decimal. Bash would
  # otherwise read a leading zero as octal.
  patch=$((10#${BASH_REMATCH[3]} + 1))
  printf 'v%s.%s.%s\n' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "$patch"
}

compute_next_version() {
  local tag latest=""
  while IFS= read -r tag; do
    if [[ "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
      latest=$tag
      break
    fi
  done < <(git tag --list 'v*' --sort=-v:refname)
  bump_version "$latest"
}

tag_pointing_at_head() {
  local tag
  while IFS= read -r tag; do
    if [[ "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
      printf '%s\n' "$tag"
      return 0
    fi
  done < <(git tag --points-at "$GITHUB_SHA" --list 'v*' --sort=-v:refname)
}

install_notes() {
  local version=$1
  local short=$2
  local ver=${version#v}
  cat <<EOF
Self-contained build of ${version}, from \`${short}\`. Each archive includes the runtime and both \`my-data-tui\` (TUI) and \`mydb-cli\` (headless CLI).

| Archive | Machine |
| --- | --- |
| \`my-data-tui-${ver}-osx-arm64.tar.gz\` | Apple silicon |
| \`my-data-tui-${ver}-linux-x64.tar.gz\` | Linux, 64-bit |
| \`my-data-tui-${ver}-win-x64.zip\` | Windows, 64-bit |

Each archive contains \`my-data-tui\`, \`mydb-cli\`, and the MIT license. Unpack the archive and put that folder on your PATH. On Windows, Windows Terminal is recommended.

Or install via NuGet (.NET 10 SDK required):

\`\`\`sh
dotnet tool install --global my-data-tui
dotnet tool install --global my-data-cli
\`\`\`

Check the download against SHA256SUMS: \`shasum -a 256 -c SHA256SUMS\`, \`sha256sum -c SHA256SUMS\`, or \`Get-FileHash\` in PowerShell.

A browser download on macOS is quarantined by Gatekeeper. The binaries are ad-hoc signed. Clear the quarantine with \`xattr -d com.apple.quarantine my-data-tui mydb-cli\`.
EOF
}

write_checksums() {
  local dist=$1
  python3 - "$dist" <<'PY'
import hashlib
import pathlib
import sys

dist = pathlib.Path(sys.argv[1])
lines = []
for path in sorted(p for p in dist.iterdir() if p.is_file() and p.name != "SHA256SUMS"):
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    lines.append(f"{digest}  {path.name}")
(dist / "SHA256SUMS").write_text("\n".join(lines) + "\n")
PY
}

package_release() {
  local version=$1
  local publish_dir=$2
  local dist=$3
  local rid stage name tui_bin cli_bin
  rm -rf "$dist"
  mkdir -p "$dist"
  for rid in "${RIDS[@]}"; do
    stage=$(mktemp -d)
    name=$(archive_name "$version" "$rid")
    tui_bin=$(tui_binary_name "$rid")
    cli_bin=$(cli_binary_name "$rid")
    cp "$publish_dir/$rid/tui/$tui_bin" "$stage/$tui_bin" || return 1
    cp "$publish_dir/$rid/cli/$cli_bin" "$stage/$cli_bin" || return 1
    cp "$repo_root/LICENSE" "$stage/LICENSE" || return 1
    case "$rid" in
      win-*)
        python3 - "$stage" "$dist/$name" "$tui_bin" "$cli_bin" <<'PY' || return 1
import pathlib
import sys
import zipfile

stage = pathlib.Path(sys.argv[1])
archive = pathlib.Path(sys.argv[2])
tui_bin = sys.argv[3]
cli_bin = sys.argv[4]
with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    zf.write(stage / tui_bin, arcname=tui_bin)
    zf.write(stage / cli_bin, arcname=cli_bin)
    zf.write(stage / "LICENSE", arcname="LICENSE")
PY
        ;;
      *)
        chmod +x "$stage/$tui_bin" "$stage/$cli_bin" || return 1
        # COPYFILE_DISABLE keeps AppleDouble files out of archives built on macOS.
        COPYFILE_DISABLE=1 tar -C "$stage" -czf "$dist/$name" "$tui_bin" "$cli_bin" LICENSE || return 1
        ;;
    esac
    rm -rf "$stage"
  done
  write_checksums "$dist" || return 1
}

publish_single_project() {
  local project=$1
  local rid=$2
  local ver=$3
  local out_dir=$4
  local binary=$5
  local extra
  dotnet publish "$project" \
    --configuration Release \
    --runtime "$rid" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -p:Version="$ver" \
    -p:InformationalVersion="$ver" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    --output "$out_dir" || return 1
  if [ ! -s "$out_dir/$binary" ]; then
    printf 'Publish for %s (%s) did not produce %s.\n' "$project" "$rid" "$binary" >&2
    return 1
  fi
  extra=$(find "$out_dir" -maxdepth 1 -type f ! -name "$binary" ! -name '*.pdb' -print)
  if [ -n "$extra" ]; then
    printf 'Publish for %s (%s) left files beside %s:\n%s\n' "$project" "$rid" "$binary" "$extra" >&2
    return 1
  fi
}

# Version is known only after the tag is chosen. A retry that has to take the
# next patch publishes again, so the binary's version matches the release.
publish_binaries() {
  local version=$1
  local ver rid tui_bin cli_bin
  if [ "$published_version" = "$version" ]; then
    return 0
  fi
  ver=${version#v}
  rm -rf "$publish_root"
  mkdir -p "$publish_root"
  for rid in "${RIDS[@]}"; do
    printf 'Publishing %s\n' "$rid"
    tui_bin=$(tui_binary_name "$rid")
    cli_bin=$(cli_binary_name "$rid")
    publish_single_project "$repo_root/src/MyDb.Tui/MyDb.Tui.csproj" "$rid" "$ver" "$publish_root/$rid/tui" "$tui_bin" || return 1
    publish_single_project "$repo_root/src/MyDb.Cli/MyDb.Cli.csproj" "$rid" "$ver" "$publish_root/$rid/cli" "$cli_bin" || return 1
  done
  published_version=$version
}

fetch_tags() {
  git fetch --tags --force --quiet origin
}

release_is_complete() {
  local version=$1
  local answer
  answer=$(gh release view "$version" --repo "$GITHUB_REPOSITORY" \
    --json isDraft,assets \
    --jq "if .isDraft == false and (.assets | length) >= ${asset_total} then \"yes\" else \"no\" end" \
    2>/dev/null || true)
  [ "$answer" = "yes" ]
}

remove_release() {
  local version=$1
  if gh release view "$version" --repo "$GITHUB_REPOSITORY" >/dev/null 2>&1; then
    gh release delete "$version" --repo "$GITHUB_REPOSITORY" --yes --cleanup-tag || return 1
  else
    gh api -X DELETE "repos/${GITHUB_REPOSITORY}/git/refs/tags/${version}" >/dev/null || return 1
  fi
  git tag -d "$version" >/dev/null 2>&1 || true
}

# Prints nothing and returns 10 when this commit is already published.
# Returns 0 when the commit is free to publish.
reconcile_existing() {
  local existing
  fetch_tags || return 1
  existing=$(tag_pointing_at_head)
  if [ -z "$existing" ]; then
    return 0
  fi
  if release_is_complete "$existing"; then
    printf 'This commit is already published as %s.\n' "$existing"
    return 10
  fi
  printf 'Removing unfinished release %s.\n' "$existing"
  remove_release "$existing" || return 1
  fetch_tags || return 1
  if git rev-parse -q --verify "refs/tags/${existing}" >/dev/null; then
    printf 'Tag %s is still present after removal.\n' "$existing" >&2
    return 1
  fi
  return 0
}

write_notes() {
  local version=$1
  local file=$2
  local short generated
  short=$(printf '%s' "$GITHUB_SHA" | cut -c1-7)
  generated=$(gh api --method POST "repos/${GITHUB_REPOSITORY}/releases/generate-notes" \
    -f tag_name="$version" \
    -f target_commitish="$GITHUB_SHA" \
    --jq .body) || return 1
  if [ "$generated" = "null" ]; then
    generated=""
  fi
  {
    install_notes "$version" "$short"
    printf '\n'
    printf '%s\n' "$generated"
  } > "$file"
}

create_release_once() {
  local status version notes
  reconcile_existing
  status=$?
  if [ "$status" -eq 10 ]; then
    return 0
  fi
  if [ "$status" -ne 0 ]; then
    return 1
  fi
  version=$(compute_next_version) || return 1
  printf 'Publishing %s\n' "$version"
  publish_binaries "$version" || return 1
  notes=$(mktemp)
  write_notes "$version" "$notes" || return 1
  package_release "$version" "$publish_root" "$dist_root" || return 1
  gh release create "$version" \
    --repo "$GITHUB_REPOSITORY" \
    --target "$GITHUB_SHA" \
    --title "$version" \
    --notes-file "$notes" \
    "$dist_root"/* || return 1
  rm -f "$notes"
}

publish_with_retry() {
  local attempt=1
  local status
  while [ "$attempt" -le 5 ]; do
    # set -e stays off for the attempt so a lost race can try the next patch.
    # macOS bash 3.2 would otherwise exit the script on the first failure.
    set +e
    create_release_once
    status=$?
    set -e
    if [ "$status" -eq 0 ]; then
      return 0
    fi
    printf 'Release attempt %s failed.\n' "$attempt"
    sleep $((attempt * 3))
    attempt=$((attempt + 1))
  done
  return 1
}

self_check() {
  local got tmp fake dist rid tui_bin cli_bin text
  command -v python3 >/dev/null 2>&1 || die "python3 is required."
  command -v tar >/dev/null 2>&1 || die "tar is required."
  command -v git >/dev/null 2>&1 || die "git is required."

  got=$(bump_version "")
  [ "$got" = "v0.3.0" ] || die "empty tag list should start at v0.3.0, got $got"
  got=$(bump_version "v0.3.0")
  [ "$got" = "v0.3.1" ] || die "v0.3.0 should bump to v0.3.1, got $got"
  got=$(bump_version "v0.3.9")
  [ "$got" = "v0.3.10" ] || die "v0.3.9 should bump to v0.3.10, got $got"
  got=$(bump_version "v1.2.9")
  [ "$got" = "v1.2.10" ] || die "v1.2.9 should bump to v1.2.10, got $got"
  if bump_version "v1.2" >/dev/null 2>&1; then
    die "v1.2 should be rejected."
  fi

  text=$(install_notes "v0.3.0" "abc1234")
  case "$text" in
    *'my-data-tui-0.3.0-osx-arm64.tar.gz'*) ;;
    *) die "Install notes are missing the macOS archive name." ;;
  esac
  case "$text" in
    *'my-data-tui-0.3.0-linux-x64.tar.gz'*) ;;
    *) die "Install notes are missing the Linux archive name." ;;
  esac
  case "$text" in
    *'my-data-tui-0.3.0-win-x64.zip'*) ;;
    *) die "Install notes are missing the Windows archive name." ;;
  esac
  case "$text" in
    *'my-data-tui'*) ;;
    *) die "Install notes are missing the NuGet tool package name." ;;
  esac

  tmp=$(mktemp -d)
  git init -q -b main "$tmp"
  git -C "$tmp" config user.email "mydb-release@example.com"
  git -C "$tmp" config user.name "mydb release self-check"
  git -C "$tmp" -c commit.gpgsign=false commit -q --allow-empty -m init
  (
    cd "$tmp"
    got=$(compute_next_version)
    [ "$got" = "v0.3.0" ] || die "a repo with no tags should start at v0.3.0, got $got"
    git tag v0.3.0
    git tag v0.3.2
    git tag v0.3.10
    git tag not-a-version
    got=$(compute_next_version)
    [ "$got" = "v0.3.11" ] || die "highest tag should win, got $got"
  )

  fake=$(mktemp -d)
  dist=$(mktemp -d)
  for rid in "${RIDS[@]}"; do
    mkdir -p "$fake/$rid/tui" "$fake/$rid/cli"
    tui_bin=$(tui_binary_name "$rid")
    cli_bin=$(cli_binary_name "$rid")
    printf 'tui-%s' "$rid" > "$fake/$rid/tui/$tui_bin"
    printf 'cli-%s' "$rid" > "$fake/$rid/cli/$cli_bin"
  done
  package_release "v9.9.9" "$fake" "$dist" || die "Packaging the self-check binaries failed."
  python3 - "$dist" <<'PY'
import hashlib
import pathlib
import sys
import tarfile
import zipfile

dist = pathlib.Path(sys.argv[1])
archives = sorted(p for p in dist.iterdir() if p.name != "SHA256SUMS")
if len(archives) != 3:
    raise SystemExit(f"expected 3 archives, found {archives}")
sums = {}
for line in (dist / "SHA256SUMS").read_text().splitlines():
    digest, name = line.split("  ", 1)
    sums[name] = digest
if set(sums) != {p.name for p in archives}:
    raise SystemExit(f"checksum names {sorted(sums)} != {[p.name for p in archives]}")
for path in archives:
    actual = hashlib.sha256(path.read_bytes()).hexdigest()
    if sums[path.name] != actual:
        raise SystemExit(f"bad checksum for {path.name}")
for rid in ("osx-arm64", "linux-x64"):
    with tarfile.open(dist / f"my-data-tui-9.9.9-{rid}.tar.gz") as tar:
        if set(tar.getnames()) != {"my-data-tui", "mydb-cli", "LICENSE"}:
            raise SystemExit(f"unexpected {rid} tar members {tar.getnames()}")
        for name, prefix in (("my-data-tui", "tui"), ("mydb-cli", "cli")):
            member = tar.getmember(name)
            if member.mode & 0o111 == 0:
                raise SystemExit(f"{name} ({rid}) is not executable: {oct(member.mode)}")
            payload = tar.extractfile(member).read()
            expected = f"{prefix}-{rid}".encode()
            if payload != expected:
                raise SystemExit(f"unexpected {name} payload {payload!r}")
with zipfile.ZipFile(dist / "my-data-tui-9.9.9-win-x64.zip") as zf:
    if set(zf.namelist()) != {"my-data-tui.exe", "mydb-cli.exe", "LICENSE"}:
        raise SystemExit(f"unexpected windows zip members {zf.namelist()}")
    if zf.read("my-data-tui.exe") != b"tui-win-x64":
        raise SystemExit("unexpected my-data-tui.exe payload")
    if zf.read("mydb-cli.exe") != b"cli-win-x64":
        raise SystemExit("unexpected mydb-cli.exe payload")
print("package self-check ok")
PY
  rm -rf "$tmp" "$fake" "$dist"
  printf 'Release self-check passed.\n'
}

require_release_context() {
  if [ "${GITHUB_ACTIONS:-}" != "true" ] && [ "${MYDB_RELEASE:-}" != "1" ]; then
    die "Refusing to publish. The release workflow runs this on a push to main."
  fi
  if [ -z "${GITHUB_REPOSITORY:-}" ] || [ -z "${GITHUB_SHA:-}" ]; then
    die "GITHUB_REPOSITORY and GITHUB_SHA are required."
  fi
  if [ -z "${GH_TOKEN:-}" ]; then
    if [ -n "${GITHUB_TOKEN:-}" ]; then
      GH_TOKEN=$GITHUB_TOKEN
      export GH_TOKEN
    else
      die "GH_TOKEN is not set. The workflow passes github.token."
    fi
  fi
  export GH_REPO="$GITHUB_REPOSITORY"
  export GH_PROMPT_DISABLED=1
  export GH_NO_UPDATE_NOTIFIER=1
  if [ "$(git rev-parse HEAD)" != "$GITHUB_SHA" ]; then
    die "HEAD is $(git rev-parse HEAD), expected ${GITHUB_SHA}."
  fi
}

main() {
  cd "$repo_root"
  if [ "${1:-}" = "--self-check" ]; then
    self_check
    exit 0
  fi
  require_release_context
  self_check
  command -v dotnet >/dev/null 2>&1 || die "dotnet is required."
  command -v gh >/dev/null 2>&1 || die "gh is required."
  publish_with_retry || die "Could not publish a release."
}

main "$@"
