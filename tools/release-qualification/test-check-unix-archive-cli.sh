#!/usr/bin/env bash
set -euo pipefail

dir=$(mktemp -d)
fixture="$dir/mock-cli"
trap 'rm -f -- "$fixture"; rmdir -- "$dir"' EXIT
cat > "$fixture" <<'MOCK'
#!/usr/bin/env bash
if [[ "$1" == capabilities ]]; then
  case "$CASE" in
    capabilities-refused) printf '{"error":{"code":"FAILED","message":"DO_NOT_EXPORT"}}'; exit 4 ;;
    double-json) printf '{"ok":false}\n{"ok":true}'; exit 0 ;;
  esac
  printf '{"ok":true}'
else
  case "$CASE" in
    browser-refused)
      printf 'DO_NOT_EXPORT' >&2
      printf '{"error":{"code":"BROWSER_RUNTIME_UNAVAILABLE","message":"DO_NOT_EXPORT"}}'
      exit 4 ;;
    unknown) printf '{"error":{"code":"DO_NOT_EXPORT"}}'; exit 7 ;;
    empty) printf '{"ok":true,"value":{"aria_snapshot":""}}' ;;
    wrong-type) printf '{"ok":true,"value":{"aria_snapshot":["DO_NOT_EXPORT"]}}' ;;
    *) printf '{"ok":true,"value":{"aria_snapshot":"fixture"}}' ;;
  esac
fi
MOCK
chmod +x "$fixture"

verify() {
  local scenario="$1" expected_status="$2" expected_marker="$3" actual_status=0 output
  output=$(CASE="$scenario" bash "$(dirname "$0")/check-unix-archive-cli.sh" "$fixture" 2>&1) || actual_status=$?
  [[ "$actual_status" == "$expected_status" && "$output" == *"$expected_marker"* &&
     "$output" != *DO_NOT_EXPORT* ]] || { printf 'Archive CLI contract failed for %s\n' "$scenario" >&2; return 1; }
  if [[ "$scenario" == capabilities-refused || "$scenario" == double-json ]]; then
    [[ "$output" != *browser_snapshot* ]]
  fi
}
verify accepted 0 'phase=browser_snapshot status=PASS'
verify capabilities-refused 4 'phase=capabilities status=FAIL exit=4 category=FAILED'
verify browser-refused 4 'phase=browser_snapshot status=FAIL exit=4 category=BROWSER_RUNTIME_UNAVAILABLE'
verify unknown 7 'phase=browser_snapshot status=FAIL exit=7 category=UNCLASSIFIED'
verify double-json 1 'phase=capabilities status=FAIL category=OUTPUT_CONTRACT'
verify empty 1 'phase=browser_snapshot status=FAIL category=OUTPUT_CONTRACT'
verify wrong-type 1 'phase=browser_snapshot status=FAIL category=OUTPUT_CONTRACT'
printf 'ARCHIVE_CLI_DIAGNOSTIC_BOUNDARY_PASS cases=7\n'
