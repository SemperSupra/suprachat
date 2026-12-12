"""Independent bounded review of actual R79 task/denial/crash receipts."""
import csv, copy, hashlib, html, io, json, sys, uuid, zipfile
from pathlib import Path, PurePosixPath

PINS={
    "Linux":("15380507011","eac3921a20b53ed4a7024bb9cd6e8502b60dc03bec88ac0788f2f85dc3280892"),
    "Windows":("15380906299","272b2ed119f0e6741950233ed8000017c33bf7390f5e7cf3fa3515b2654e3498"),
    "macOS":("15381385935","5f8c4137a8cbbcc62e69a9e027706f7ac30136169c1f59a1c57689894e60dc5b")
}
DENIALS={"missing","revoked","stale","self","digest","sequence"}
def require(ok,code):
    if not ok: raise ValueError(code)
def digest(b):return hashlib.sha256(b).hexdigest()
def guid(v):
    require(isinstance(v,str) and uuid.UUID(v).int!=0,"INVALID_ID")
    return str(uuid.UUID(v))
def open_exact(root, ident, sha):
    raw=(root/(ident+".zip")).read_bytes()
    require(digest(raw)==sha,"ARCHIVE_HASH")
    with zipfile.ZipFile(io.BytesIO(raw)) as z:
        entries=[m for m in z.infolist() if not m.is_dir()]
        require(len(entries)==5 and all(m.file_size<=65536 for m in entries),"MEMBER_BOUNDS")
        require(all(not PurePosixPath(m.filename).is_absolute() and ".." not in PurePosixPath(m.filename).parts for m in entries),"MEMBER_PATH")
        files={PurePosixPath(m.filename).name:z.read(m) for m in entries}
    require(set(files)=={"result.csv","validation.json","receipt.json","admission-receipt.json","crash-receipt.json"},"MEMBER_ALLOWLIST")
    return files
def audit(data):
    raw=data["result.csv"];proof=data["validation.json"]
    rows=list(csv.reader(io.StringIO(raw.decode("utf-8"))))
    require(rows==[["n","cube"]]+[[str(n),str(n**3)] for n in range(1,129)],"INDEPENDENT_CSV")
    h=digest(raw);v=digest(proof)
    validator=json.loads(proof);r=json.loads(data["receipt.json"]);a=json.loads(data["admission-receipt.json"]);c=json.loads(data["crash-receipt.json"])
    require(validator["schema"]=="suprachat-r75-task-validator/v1" and validator["accepted"] is True and validator["rows"]==128 and validator["result_sha256"]==h,"VALIDATOR_PROOF")
    require(r["schema"]=="suprachat-r75-actual-task/v1" and r["outcome"]=="ACCEPTED" and r["rows"]==128 and r["host_restarted"] is True and r["production_authority"] is False and r["automatic_replay"] is False,"TASK_RECEIPT")
    require(r["result_sha256"]==h and r["validator_sha256"]==v,"TASK_DIGEST_BINDING")
    require(a["schema"]=="suprachat-r79-explicit-validation-admission/v1" and a["result"]=="PASS" and a["fixture_host_decision"] is True and a["production_authority"] is False and a["automatic_replay"] is False,"ADMISSION_SCOPE")
    require(a["result_sha256"]==h and a["validator_sha256"]==v and guid(a["attempt_id"])==guid(r["attempt_id"]),"ADMISSION_BINDING")
    require(type(a["revision_before"]) is int and type(a["revision_final"]) is int and a["revision_final"]==a["revision_before"]+1==r["store_revision"],"ONE_COMMIT")
    cases=a["negatives"]
    require(len(cases)==6 and {x["test"] for x in cases}==DENIALS,"DENIAL_SET")
    require(all(x["exit_code"]==78 and x["unchanged"] is True and x["acceptance"]=="NotEvaluated" for x in cases),"DENIAL_OUTCOME")
    require(c["schema"]=="suprachat-r78-w9-crash-acceptance/v1" and c["result"]=="PASS" and c["production_authority"] is False and c["automatic_replay"] is False and c["host_reboot"]=="NOT_RUN","CRASH_SCOPE")
    require(len(c["arms"])==2 and {x["arm"] for x in c["arms"]}=={"before","after"},"CRASH_ARMS")
    attempts=[guid(r["attempt_id"])];tasks=[guid(r["task_id"])];operations=[guid(r["operation_id"])]
    arms=[]
    for arm in c["arms"]:
        before=arm["arm"]=="before";start=arm["revision_before"]
        require(type(start) is int and arm["revision_final"]==start+1,"CRASH_SINGLE_COMMIT")
        require(arm["revision_after_fault"]==start+(0 if before else 1),"CRASH_REVISION_BOUNDARY")
        require(arm["fault"]==("RECOVERY_BEFORE_COMMIT" if before else "RECOVERY_AFTER_COMMIT") and arm["exit_code"]==(88 if before else 89),"CRASH_EXIT")
        require(arm["durable_outcome_after_fault"]==("NotEvaluated" if before else "Accepted") and arm["producer_replayed"] is False and arm["explicit_validation_retry"] is before and arm["accepted"] is True,"CRASH_REPLAY_BOUNDARY")
        require(arm["result_sha256"]==h and arm["validator_sha256"]==v,"CRASH_DIGEST_MATCH")
        attempts.append(guid(arm["attempt_id"]));tasks.append(guid(arm["task_id"]));operations.append(guid(arm["operation_id"]))
        arms.append({k:arm[k] for k in ("arm","exit_code","revision_before","revision_after_fault","revision_final","durable_outcome_after_fault","explicit_validation_retry")})
    require(len(set(attempts))==len(set(tasks))==len(set(operations))==3,"DUPLICATE_TASK_IDENTITY")
    return {"rows":128,"result_sha256":h,"validator_sha256":v,"revision_before":a["revision_before"],"revision_final":a["revision_final"],"denials":sorted(DENIALS),"attempts":attempts,"tasks":tasks,"operations":operations,"crash_arms":arms}
def negative(data,name,edit,expected):
    altered=dict(data);edit(altered)
    try:audit(altered)
    except ValueError as e:require(str(e)==expected,"WRONG_NEGATIVE_"+name)
    else:raise ValueError("NEGATIVE_ACCEPTED_"+name)
def rewrite(data,key,change):
    obj=json.loads(data[key]);change(obj);data[key]=json.dumps(obj).encode()
def main():
    root,out=map(Path,sys.argv[1:3])
    reports=[];first=None
    for os,(ident,sha) in PINS.items():
        data=open_exact(root,ident,sha)
        if first is None:first=data
        reports.append({"os":os,"artifact":ident,"archive_sha256":sha,**audit(data)})
    require(len({x["result_sha256"] for x in reports})==len({x["validator_sha256"] for x in reports})==1,"OS_PRODUCT_DIVERGENCE")
    for key in ("attempts","tasks","operations"):
        require(len({v for r in reports for v in r[key]})==9,"CROSS_OS_IDENTITY_REUSE")
    negative(first,"forged_denial",lambda d:rewrite(d,"admission-receipt.json",lambda a:a["negatives"][0].update(unchanged=False)),"DENIAL_OUTCOME")
    negative(first,"duplicate_commit",lambda d:rewrite(d,"admission-receipt.json",lambda a:a.update(revision_final=a["revision_final"]+1)),"ONE_COMMIT")
    negative(first,"unsafe_replay",lambda d:rewrite(d,"crash-receipt.json",lambda a:next(x for x in a["arms"] if x["arm"]=="after").update(explicit_validation_retry=True)),"CRASH_REPLAY_BOUNDARY")
    out.mkdir(parents=True,exist_ok=False)
    receipt={"schema":"suprachat-r80-admission-audit/v1","source_run":46424541395,"source_head":"b8a74572f93b70bfd1d17d83da074dd1d4d7aa71","result":"PASS","reports":reports,"negative_controls":["forged_denial","duplicate_commit","unsafe_replay"],"production_authority":False,"scope":"Archive and receipt consistency, independent CSV arithmetic; crash-arm raw CSVs not in these archives, digest claims compared, no DB or real authenticated admission."}
    (out/"receipt.json").write_text(json.dumps(receipt,indent=2)+"\n",encoding="utf-8")
    headings="".join(f"<th>{html.escape(r['os'])}</th>" for r in reports)
    matrix="".join(f"<tr><th>{html.escape(case)}</th>"+''.join("<td>Refused · unchanged</td>" for _ in reports)+"</tr>" for case in sorted(DENIALS))
    rows="".join(f"<tr><th>{r['os']}</th><td>{r['revision_before']} → {r['revision_final']}</td><td>88 · rollback</td><td>89 · accepted</td></tr>" for r in reports)
    (out/"index.html").write_text(f'''<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>SupraChat actual validation audit</title><style>body{{font:16px system-ui;max-width:980px;margin:32px auto;padding:0 16px;color:#172338}}table{{border-collapse:collapse;width:100%;margin-bottom:20px}}th,td{{text-align:left;padding:8px;border-bottom:1px solid #cbd5e1}}td{{color:#166534}}</style><h1>Actual three-platform validation audit</h1><p>384 independently recomputed CSV rows; 18 refusal receipts; six crash-arm receipts; three tampered-record negatives rejected. Exact archive hashes verified. Crash-arm raw products are not included in these particular archives; their reported digests match the verified actual CSV. No production authorization.</p><h2>Denial matrix</h2><table><thead><tr><th>Vector</th>{headings}</tr></thead><tbody>{matrix}</tbody></table><h2>Commit boundary</h2><table><thead><tr><th>Platform</th><th>Admission revision</th><th>Before commit</th><th>After commit</th></tr></thead><tbody>{rows}</tbody></table><p><a href="receipt.json">Machine-readable provenance</a></p></html>''',encoding="utf-8")
    print("R80_ADMISSION_AUDIT_PASS os=3 rows=384 denials=18 crash_arms=6 tamper_negatives=3")
if __name__=="__main__":main()
