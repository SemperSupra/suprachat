#!/usr/bin/env bash
# Owned disposable loopback MCP process, no tunnel, ChatGPT account or secrets in output.
set -Eeuo pipefail
cd "$(dirname "$0")"
umask 077
workspace="$(mktemp -d "${RUNNER_TEMP:-/tmp}/conversation-mcp-loopback.XXXXXXXX")"
server_pid=""
cleanup() {
  set +e
  if [[ -n "$server_pid" ]]; then kill "$server_pid" 2>/dev/null; wait "$server_pid" 2>/dev/null; fi
  rm -rf "$workspace"
}
trap cleanup EXIT INT TERM
export OEC_LAB_TOKEN OEC_LAB_HOST_TOKEN
OEC_LAB_TOKEN="$(python3 -c 'import secrets;print(secrets.token_hex(32))')"
OEC_LAB_HOST_TOKEN="$(python3 -c 'import secrets;print(secrets.token_hex(32))')"
go build -trimpath -o "$workspace/lab-mcp" ./cmd/lab-mcp
"$workspace/lab-mcp" > "$workspace/server.log" 2>&1 &
server_pid=$!
ready=0
for _ in $(seq 1 25); do
  if curl --noproxy '*' -fsS --max-time 2 -H "Authorization: Bearer $OEC_LAB_TOKEN" \
      "http://127.0.0.1:18761/healthz" >/dev/null 2>&1; then ready=1;break;fi
  sleep 1
done
if [[ "$ready" != 1 ]]; then echo "LOCAL_EPHEMERAL_MCP_START_FAILED" >&2;exit 1;fi
mkdir -p evidence
python3 ./verify_remote.py --local-only --receipt evidence/local-conversation-mcp-receipt.json
echo "EPHEMERAL_LOOPBACK_SERVER_TEARDOWN_SCHEDULED"
