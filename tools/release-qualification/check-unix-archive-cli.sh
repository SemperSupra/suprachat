#!/usr/bin/env bash
set -euo pipefail

cli=${1:?extracted CLI path required}

check_cli() {
  local phase="$1" assertion="$2" payload status category
  shift 2
  printf 'ARCHIVE_CLI phase=%s status=ENTER\n' "$phase"
  # Only emit fixed phase and result categories. CLI output and stderr may
  # contain runtime paths or page data and stay out of qualification logs.
  if payload=$("$cli" "$@" 2>/dev/null); then
    if jq -e -s "length == 1 and (.[0] | ($assertion))" <<<"$payload" >/dev/null 2>&1; then
      printf 'ARCHIVE_CLI phase=%s status=PASS\n' "$phase"
    else
      printf 'ARCHIVE_CLI phase=%s status=FAIL category=OUTPUT_CONTRACT\n' "$phase" >&2
      return 1
    fi
  else
    status=$?
    category=$(jq -er -s '
      select(length == 1) | .[0].error.code |
      select(. == "BROWSER_RUNTIME_UNAVAILABLE" or . == "FAILED" or . == "INVALID_PARAMS")
    ' <<<"$payload" 2>/dev/null) || category=UNCLASSIFIED
    printf 'ARCHIVE_CLI phase=%s status=FAIL exit=%s category=%s\n' "$phase" "$status" "$category" >&2
    return "$status"
  fi
}

check_cli capabilities '.ok == true' capabilities
check_cli browser_snapshot '.ok == true and (.value.aria_snapshot | type == "string" and length > 0)' \
  browser-snapshot --url https://example.com/
