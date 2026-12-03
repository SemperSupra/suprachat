#!/usr/bin/env bash
set -euo pipefail

baseline=4c108b8e8ae7e6b4b1a40e7aafab10f74ae787f1
storage=1de085fad1686a881702f4095f47344eb0e9e9fd
archive=e09f13edbf042f0a7b4504c7d3e863193821f891
lane=${1:?expected storage or archive}
work=$(mktemp -d)
trap 'git worktree remove --force "$work/baseline"; rm -f -- "$work/receipt"; rmdir -- "$work"' EXIT
git worktree add --quiet --detach "$work/baseline" "$baseline"
repo=$PWD
cd "$work/baseline"
case "$lane" in
  storage)
    project=SupraChat.W9RecoveryRoundtripTests/SupraChat.W9RecoveryRoundtripTests.csproj
    run_storage() { "${DOTNET_EXE:-dotnet}" run --project "$project" -c Release; }
    run_storage >"$work/receipt" 2>&1
    grep -qx R72_W9_RECOVERY_ROUNDTRIP_PASS "$work/receipt"
    printf 'DOE lane=storage arm=baseline-clean result=PASS\n'
    fixture=SupraChat.W9RecoveryRoundtripTests/Program.cs
    store=SupraChat.Automation/W9DurableSessionStore.cs
    git show "$storage:$fixture" >"$fixture"
    if run_storage >"$work/receipt" 2>&1; then
      printf 'DOE lane=storage arm=baseline-challenge result=UNEXPECTED_PASS\n' >&2
      exit 1
    fi
    grep -q '^Unhandled exception.*EXPECTED_REFUSAL_CHECKPOINT_JSON_INVALID' "$work/receipt"
    printf 'DOE lane=storage arm=baseline-challenge result=MISSED_REFUSAL\n'
    git show "$storage:$store" >"$store"
    run_storage >"$work/receipt" 2>&1
    grep -qx R115_STRICT_CHECKPOINT_DECODING_PASS "$work/receipt"
    grep -qx R72_W9_RECOVERY_ROUNDTRIP_PASS "$work/receipt"
    printf 'DOE lane=storage arm=candidate-challenge result=PASS\n'
    ;;
  archive)
    path=tools/release-qualification
    mkdir -p "$path"
    git show "$archive:$path/test-check-unix-archive-cli.sh" >"$path/test-check-unix-archive-cli.sh"
    # Run the identical synthetic fixture against the exact former workflow body.
    {
      printf '#!/usr/bin/env bash\nset -euo pipefail\ncli=$1\n'
      sed -n '/^          check_archive_cli() {$/,/^            browser-snapshot --url https:\/\/example.com\/$/s/^          //p' \
        .github/workflows/qualify-suprachat.yml
    } >"$path/check-unix-archive-cli.sh"
    grep -q '^check_archive_cli browser_snapshot' "$path/check-unix-archive-cli.sh"
    if bash "$path/test-check-unix-archive-cli.sh" >"$work/receipt" 2>&1; then
      printf 'DOE lane=archive arm=baseline-challenge result=UNEXPECTED_PASS\n' >&2
      exit 1
    fi
    grep -qx 'Archive CLI contract failed for browser-refused' "$work/receipt"
    printf 'DOE lane=archive arm=baseline-challenge result=STDERR_EXPOSED\n'
    git show "$archive:$path/check-unix-archive-cli.sh" >"$path/check-unix-archive-cli.sh"
    bash "$path/test-check-unix-archive-cli.sh"
    printf 'DOE lane=archive arm=candidate-challenge result=PASS\n'
    ;;
  *) exit 2 ;;
esac
cd "$repo"
