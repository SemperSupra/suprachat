param([string]$DotNet = 'dotnet')
$ErrorActionPreference = 'Stop'
$traceRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$traceCli = Join-Path $traceRoot 'SupraChat.Automation/bin/Release/net10.0/SupraChat.Automation.dll'
$traceOperations = @('status', 'start', 'read', 'stop', 'export')
$traceCommands = @($traceOperations | ForEach-Object { @{ operation = $_ } | ConvertTo-Json -Compress })
$traceCommands += '{"operation":"read","params":{"session_id":"00000000-0000-0000-0000-000000000000"}}'
$traceLines = @($traceCommands | & $DotNet $traceCli trace-session)
if ($LASTEXITCODE -ne 0 -or $traceLines.Count -ne 6) { throw 'Trace automation framing failed.' }
$traceResults = @($traceLines | ForEach-Object { $_ | ConvertFrom-Json })
if ($traceResults[0].value.mode -ne 'OFF' -or $traceResults[1].value.mode -ne 'METADATA' -or
    $traceResults[2].value.scope -ne 'SINGLE_OPERATOR_PROCESS_LOCAL_OWNED_TRANSPORTS' -or
    $traceResults[3].value.mode -ne 'OFF' -or $traceResults[4].value.operation -ne 'export' -or
    !$traceResults[4].value.capture_gap -or $traceResults[5].ok) {
    throw 'Trace automation state/scope/foreign-session refusal failed.'
}
$traceRpc = @()
for ($traceIndex = 0; $traceIndex -lt $traceOperations.Count; $traceIndex++) {
    $traceRpc += @{ jsonrpc = '2.0'; id = $traceIndex; method = 'trace/' + $traceOperations[$traceIndex] } | ConvertTo-Json -Compress
}
$traceRpc += '{"jsonrpc":"2.0","id":5,"method":"trace/read","params":{"actor_principal":"forged"}}'
$traceAgentLines = @($traceRpc | & $DotNet $traceCli stdio)
if ($LASTEXITCODE -ne 0 -or $traceAgentLines.Count -ne 6) { throw 'Trace agent framing failed.' }
$traceAgentResults = @($traceAgentLines | ForEach-Object { $_ | ConvertFrom-Json })
if ($traceAgentResults[0].result.mode -ne 'OFF' -or $traceAgentResults[1].result.mode -ne 'METADATA' -or
    $traceAgentResults[2].result.scope -ne $traceResults[2].value.scope -or
    $traceAgentResults[3].result.mode -ne 'OFF' -or $traceAgentResults[4].result.operation -ne 'export' -or
    !$traceAgentResults[5].error) {
    throw 'Trace agent state/scope/authority refusal failed.'
}
'Owned trace CLI/agent semantic controls PASS (synthetic; no credentials).'
$controlCommands = @(
    '{"operation":"streams"}',
    '{"operation":"control/preview","params":{"action":"modify_first_party","stream_id":"00000000-0000-0000-0000-000000000000","action_key":"11111111-1111-1111-1111-111111111111","expected_revision":0}}',
    '{"operation":"control/apply","params":{"plan_id":"00000000-0000-0000-0000-000000000000","action_key":"11111111-1111-1111-1111-111111111111","expected_revision":0,"confirmed":true}}'
)
$controlResults = @($controlCommands | & $DotNet $traceCli trace-session | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -ne 0 -or $controlResults.Count -ne 3 -or $controlResults[0].value.streams.Count -ne 0 -or
    $controlResults[1].value.outcome -ne 'REFUSED' -or $controlResults[1].value.reason -ne 'OPERATION_UNAVAILABLE' -or
    $controlResults[2].value.outcome -ne 'REFUSED' -or $controlResults[2].value.provider_stop_verified) {
    throw 'Owned control automation denial contract failed.'
}
$controlRpcCommands = @(
    '{"jsonrpc":"2.0","id":1,"method":"trace/streams"}',
    '{"jsonrpc":"2.0","id":2,"method":"control/preview","params":{"action":"capture_payload"}}',
    '{"jsonrpc":"2.0","id":3,"method":"control/preview","params":{"actor_principal":"forged"}}'
)
$controlRpcResults = @($controlRpcCommands | & $DotNet $traceCli stdio | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -ne 0 -or $controlRpcResults.Count -ne 3 -or $controlRpcResults[0].result.streams.Count -ne 0 -or
    $controlRpcResults[1].result.outcome -ne 'REFUSED' -or !$controlRpcResults[2].error) {
    throw 'Owned control agent denial contract failed.'
}
'Owned control CLI/agent denial contracts PASS (no provider actions).'
$framingCommands = @(
    '{"operation":"responses-raw","arguments":["--model","synthetic","--body"," "]}',
    '{"operation":"streams"}',
    '{"operation":"status"}'
)
$framingResults = @($framingCommands | & $DotNet $traceCli trace-session | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -ne 0 -or $framingResults.Count -ne 4 -or
    @($framingResults | Where-Object { $_.accepted }).Count -ne 1 -or
    @($framingResults | Where-Object { $_.error.code -eq 'TRACE_COMMAND_REFUSED' }).Count -ne 1 -or
    @($framingResults | Where-Object { $_.value.authority -eq 'SINGLE_OPERATOR_PROCESS_LOCAL' }).Count -ne 1 -or
    @($framingResults | Where-Object { $_.value.operation -eq 'status' }).Count -ne 1) {
    throw 'Rejected raw body consumed or blocked persistent control input.'
}
'Persistent control input survives whitespace raw-body rejection PASS.'

$rpcErrorCases = @(
    @{ Frame = '{"invalid"'; Code = -32700; Type = 'PARSE_ERROR'; Id = $null },
    @{ Frame = '[]'; Code = -32600; Type = 'INVALID_REQUEST'; Id = $null },
    @{ Frame = '{"jsonrpc":"2.0","id":"number-method","method":1}'; Code = -32600; Type = 'INVALID_REQUEST'; Id = 'number-method' },
    @{ Frame = '{"jsonrpc":"2.0","id":"missing-method"}'; Code = -32600; Type = 'INVALID_REQUEST'; Id = 'missing-method' },
    @{ Frame = '{"jsonrpc":"1.0","id":"bad-version","method":"capabilities/read"}'; Code = -32600; Type = 'INVALID_REQUEST'; Id = 'bad-version' },
    @{ Frame = '{"jsonrpc":"2.0","id":{"invalid":true},"method":"capabilities/read"}'; Code = -32600; Type = 'INVALID_REQUEST'; Id = $null },
    @{ Frame = '{"jsonrpc":"2.0","id":"unknown","method":"test/no-such-method"}'; Code = -32601; Type = 'METHOD_NOT_FOUND'; Id = 'unknown' },
    @{ Frame = '{"jsonrpc":"2.0","id":"bad-params","method":"session/ledger/list","params":[]}'; Code = -32602; Type = 'INVALID_PARAMS'; Id = 'bad-params' }
)
$rpcFrames = @($rpcErrorCases | ForEach-Object { $_.Frame })
$rpcFrames += '{"jsonrpc":"2.0","id":9,"method":"capabilities/read"}'
$rpcFrames += '{"id":"legacy","method":"session/ledger/read"}'
$rpcReplies = @($rpcFrames | & $DotNet $traceCli stdio | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -ne 0 -or $rpcReplies.Count -ne $rpcFrames.Count) {
    throw 'Agent stdio error response framing failed.'
}
for ($index = 0; $index -lt $rpcErrorCases.Count; $index++) {
    $expected = $rpcErrorCases[$index]
    $reply = $rpcReplies[$index]
    if ($reply.jsonrpc -ne '2.0' -or $reply.id -cne $expected.Id -or
        $reply.error.code -ne $expected.Code -or $reply.error.data.type -cne $expected.Type -or
        $reply.PSObject.Properties.Name -contains 'result') {
        throw "Agent stdio error classification failed for frame $index."
    }
}
if ($rpcReplies[-2].id -ne 9 -or $rpcReplies[-2].result.schema -ne 'suprachat-machine/v1' -or
    $rpcReplies[-1].id -cne 'legacy' -or $rpcReplies[-1].result.schema -ne 'suprachat-shared-session-ledger/v1') {
    throw 'Valid read-only agent requests failed after malformed input.'
}
'Agent stdio error codes, request IDs, and read-only recovery PASS.'
