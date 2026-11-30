"""One bounded paired Windows UIA diagnostic, derived from the exact positive control.
No raw app/observer logs exported. No retry, product test weakening or cause claim.
Run ONLY on a disposable hosted Windows runner with the pinned public artifact.
"""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

SOURCE = "7f07e26dfb89fde3c95583ac58780feaabec3d06"
WORKFLOW_BLOB = "b72b7236fecffaf2e58e40d95633e8784cf9361a"
ARTIFACT_SHA = "b9fde75c994acb1642155f1587bd0f6fe1b20ab2661811d653aa4c688e0824d1"
MARKER = "R74_OBS "

def require(condition, code):
    if not condition:
        raise RuntimeError(code)

def replace_once(s, old, new):
    require(s.count(old)==1, "HARNESS_ANCHOR_MISMATCH")
    return s.replace(old,new,1)

HEADER = r"""
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Threading.Tasks;
public static class R74Lifetime {
    // Separate managed waiter, not an automation call. Time denotes when
    // exit was observed, never the exact moment the provider failed.
    public static Task<long[]> Watch(int pid, long startTicks) {
        return Task.Run(() => {
            long deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            try {
                using var p = Process.GetProcessById(pid);
                if (p.StartTime.ToUniversalTime().Ticks != startTicks)
                    return new long[] {-1,Stopwatch.GetTimestamp(),0};
                int ms=(int)Math.Clamp((deadline-Stopwatch.GetTimestamp())*1000/Stopwatch.Frequency,0,10000);
                bool ended=p.WaitForExit(ms);
                return new long[] {ended?1:0,Stopwatch.GetTimestamp(),ended?p.ExitCode:0};
            } catch { return new long[] {-1,Stopwatch.GetTimestamp(),0}; }
        });
    }
}
'@
$script:r74Watch = $null
$script:r74Count = 0
function R74-Record([string]$kind,[string]$operation,[long]$ordinal,[long]$status=0,[long]$exitCode=0,[long]$tick=0) {
    if ($tick -eq 0) { $tick=[Diagnostics.Stopwatch]::GetTimestamp() }
    Write-Host ('R74_OBS ' + ([ordered]@{kind=$kind;arm=$env:R74_ARM;operation=$operation;ordinal=$ordinal;status=$status;exit_code=$exitCode;tick=$tick;frequency=[Diagnostics.Stopwatch]::Frequency} | ConvertTo-Json -Compress))
}
Write-Host ('R74_ENV ' + ([ordered]@{os_build=[Environment]::OSVersion.Version.ToString();uia_core=(Get-Item (Join-Path $env:WINDIR 'System32/UIAutomationCore.dll')).VersionInfo.FileVersion;apartment=[Threading.Thread]::CurrentThread.GetApartmentState().ToString()}|ConvertTo-Json -Compress))
"""
BOUNDARY = r"""
    R74-Record 'BOUNDARY' 'ROOT_TABS_RETURNED' $script:uiaProbeOrdinal
    $script:r74Watch=[R74Lifetime]::Watch($p.Id,$p.StartTime.ToUniversalTime().Ticks)
    if ($env:R74_ARM -eq 'idle') {
        $observed=$script:r74Watch.GetAwaiter().GetResult()
        if ($observed[0] -ne 0) { throw 'R74_IDLE_LIFETIME_NOT_ALIVE' }
        R74-Record 'IDLE_OBSERVED' 'NO_FURTHER_UIA' $script:uiaProbeOrdinal
        return
    }
"""
WATCH_FINISH = r"""
    if ($null -ne $script:r74Watch) {
        try {
            $observation=$script:r74Watch.GetAwaiter().GetResult()
            R74-Record 'LIFETIME' 'INDEPENDENT_WAIT' $script:uiaProbeOrdinal $observation[0] $observation[2] $observation[1]
        } catch { R74-Record 'LIFETIME' 'INDEPENDENT_WAIT' $script:uiaProbeOrdinal -1 }
    }
"""
def derive(source, dest):
    workflow=source/".github/workflows/qualify-suprachat.yml"
    blob=subprocess.check_output(["git","hash-object",str(workflow)],cwd=source,text=True).strip()
    require(blob==WORKFLOW_BLOB,"WORKFLOW_BLOB_MISMATCH")
    head=subprocess.check_output(["git","rev-parse","HEAD"],cwd=source,text=True).strip()
    require(head==SOURCE,"SOURCE_HEAD_MISMATCH")
    lines=workflow.read_text(encoding="utf-8").splitlines()
    start=lines.index("      - name: Windows live UI Automation accessibility smoke")
    end=next(i for i in range(start+1,len(lines)) if lines[i].startswith("      - name: "))
    run=lines.index("        run: |",start,end)
    text="\n".join(x[10:] if x.startswith("          ") else "" for x in lines[run+1:end])+"\n"
    text=replace_once(text,"$ErrorActionPreference = 'Stop'","$ErrorActionPreference = 'Stop'\n"+HEADER)
    text=replace_once(text,"      $script:uiaProbeOrdinal++","      $script:uiaProbeOrdinal++\n      R74-Record 'PROBE_START' 'REQUIRE_SEMANTIC_CONTROL' $script:uiaProbeOrdinal")
    text=replace_once(text,"      $script:uiaCompletedProbes++","      $script:uiaCompletedProbes++\n      R74-Record 'PROBE_RETURN' 'REQUIRE_SEMANTIC_CONTROL' $script:uiaProbeOrdinal")
    text=replace_once(text,"    Write-Host 'UIA_PHASE=RemainingSemanticPeers'","    Write-Host 'UIA_PHASE=RemainingSemanticPeers'\n"+BOUNDARY)
    # Observe the same 10-second window even if all traversal assertions
    # finish sooner. Record before existing owned-process cleanup.
    text=replace_once(text,"finally {\n  try {\n    if ($null -ne $p", "finally {\n"+WATCH_FINISH+"  try {\n    if ($null -ne $p")
    dest.write_text(text,encoding="utf-8")
    return hashlib.sha256(dest.read_bytes()).hexdigest()

def run_arm(source, harness, tmp, arm):
    env={k:v for k,v in os.environ.items() if k.upper() not in {
        "GH_TOKEN","GITHUB_TOKEN","ACTIONS_RUNTIME_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY"}}
    env["R74_ARM"]=arm
    log=tmp/(arm+".log")
    timed_out=False
    with log.open("wb") as f:
        child=subprocess.Popen(["pwsh","-NoProfile","-NonInteractive","-File",str(harness)],
                               cwd=source,env=env,stdout=f,stderr=subprocess.STDOUT)
        try:
            child.wait(timeout=60)
        except subprocess.TimeoutExpired:
            timed_out=True
            # Only this runner-owned harness and its child process tree.
            if child.poll() is None:
                subprocess.run(["taskkill","/PID",str(child.pid),"/T","/F"],stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL,timeout=10)
            child.wait(timeout=10)
    require(log.stat().st_size<=4_000_000,"OBSERVER_LOG_BOUND")
    records=[]; env_record=None; boundary=False; full_pass=False; symptom=None
    for line in log.read_text(encoding="utf-8",errors="replace").splitlines():
        if line.startswith(MARKER):
            obj=json.loads(line[len(MARKER):])
            require(set(obj)=={"kind","arm","operation","ordinal","status","exit_code","tick","frequency"}
                    and obj["arm"]==arm and obj["kind"] in {"BOUNDARY","PROBE_START","PROBE_RETURN","IDLE_OBSERVED","LIFETIME"}
                    and obj["operation"] in {"ROOT_TABS_RETURNED","REQUIRE_SEMANTIC_CONTROL","NO_FURTHER_UIA","INDEPENDENT_WAIT"}
                    and all(type(obj[x]) is int for x in ("ordinal","status","exit_code","tick","frequency")),
                    "FIXED_RECEIPT_SCHEMA")
            require(len(records)<512,"OBSERVATION_BUDGET")
            records.append(obj)
            print(json.dumps(obj,sort_keys=True))
            boundary=boundary or obj["kind"]=="BOUNDARY"
        elif line.startswith("R74_ENV "):
            obj=json.loads(line[8:])
            require(set(obj)=={"os_build","uia_core","apartment"} and
                    all(isinstance(v,str) and re.fullmatch(r"[A-Za-z0-9 .()_-]{1,128}",v) for v in obj.values()),"ENV_RECEIPT")
            env_record=obj
        elif line.strip()=="Windows live UI Automation accessibility smoke PASS.":
            full_pass=True
        elif line.startswith('{"schema":"suprachat-redacted-uia-startup-observation/v3"'):
            o=json.loads(line)
            category=o.get("exception_category_observed")
            if category in ("COM","NONE","UNKNOWN","OTHER"):
                symptom=category
    lifetime=[x for x in records if x["kind"]=="LIFETIME"]
    result={"arm":arm,"exit":child.returncode,"timeout":timed_out,"boundary":boundary,
            "full_traversal_pass":full_pass,"idle_observed":any(x["kind"]=="IDLE_OBSERVED" for x in records),
            "lifetime":lifetime[0] if len(lifetime)==1 else None,"environment":env_record,"exception_category":symptom}
    print(json.dumps({"schema":"suprachat-r74-uia-paired-arm/v1",**result},sort_keys=True))
    return result

def main():
    require(os.name=="nt" and os.environ.get("GITHUB_ACTIONS")=="true","DISPOSABLE_WINDOWS_RUNNER_REQUIRED")
    source=Path(sys.argv[1]).resolve()
    archive=Path(sys.argv[2]).resolve()
    with archive.open("rb") as f:
        require(hashlib.file_digest(f,"sha256").hexdigest()==ARTIFACT_SHA,"ARTIFACT_DIGEST_MISMATCH")
    require((source/"out/win-x64/SupraChat.exe").is_file(),"PUBLISHED_APPHOST_MISSING")
    with tempfile.TemporaryDirectory(prefix="r74-uia-pair-") as name:
        tmp=Path(name); harness=tmp/"pair.ps1"
        print(json.dumps({"schema":"suprachat-r74-uia-paired-provenance/v1","source":SOURCE,
                          "artifact_id":15350585044,"archive_sha256":ARTIFACT_SHA,
                          "derived_harness_sha256":derive(source,harness),
                          "qualification_waived":False,"root_cause":"UNKNOWN"}))
        # Idle first: no navigation/draft mutations before traversal.
        idle=run_arm(source,harness,tmp,"idle")
        walk=run_arm(source,harness,tmp,"traversal")
        matched=idle["environment"] is not None and idle["environment"]==walk["environment"]
        complete=matched and all(x["boundary"] and x["lifetime"] is not None and not x["timeout"] for x in (idle,walk))
        verdict="INCONCLUSIVE"
        if complete and idle["lifetime"]["status"]==1:
            verdict="EXIT_WITHOUT_REMAINING_UIA_OBSERVED"
        elif complete and idle["lifetime"]["status"]==0 and walk["lifetime"]["status"]==1:
            verdict="TRAVERSAL_ARM_EXIT_ONLY_FOLLOWUP_REQUIRED"
        elif complete and all(x["lifetime"]["status"]==0 for x in (idle,walk)):
            verdict="NO_MATCHED_WINDOW_EXIT_OBSERVED_INCONCLUSIVE"
        print(json.dumps({"schema":"suprachat-r74-uia-paired-result/v1","verdict":verdict,
                          "environment_matched":matched,"both_boundaries":complete,
                          "root_cause":"UNKNOWN","qualification_waived":False}))
        # Preserve traversal failure as RED. No failure reproduced is only
        # a diagnostic observation, not acceptance of #152.
        return 0 if complete and idle["exit"]==0 and idle["idle_observed"] and walk["exit"]==0 and walk["full_traversal_pass"] else 1

if __name__=="__main__":
    try:
        sys.exit(main())
    except Exception as e:
        print("R74_DIAGNOSTIC_FAIL:"+type(e).__name__,file=sys.stderr)
        sys.exit(1)
