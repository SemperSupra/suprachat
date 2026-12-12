"""Independent actual-product validation. No provider, credentials, or database."""
import csv, hashlib, html, io, json, sys, zipfile
from pathlib import Path, PurePosixPath

SOURCES = {
    "Linux": ("15365213641", "cf61e961db199843b8e49bf64a48a92d729ca922a88d22f4239d1a86294024e6"),
    "Windows": ("15363864313", "65f8e388eaaeb71feab7fba63ba86785eb34e0f48c3ecfb447363e9c10e3df72"),
    "macOS": ("15366255199", "724dd2a02f3c7c0a9b97d69d8dd7482f5652bc4c044f4e537447c4fe97de6cc8"),
}
def require(ok, code):
    if not ok:
        raise ValueError(code)
def digest(b):
    return hashlib.sha256(b).hexdigest()
def validate_csv(raw):
    rows = list(csv.reader(io.StringIO(raw.decode("utf-8"))))
    require(rows[0] == ["n", "cube"] and len(rows) == 129, "CSV_SHAPE")
    expected = [[str(n), str(n**3)] for n in range(1,129)]
    require(rows[1:] == expected, "INDEPENDENT_ARITHMETIC")
    return [(int(a),int(b)) for a,b in rows[1:]]
def load(path, expected):
    raw = path.read_bytes()
    require(digest(raw) == expected, "ARCHIVE_DIGEST")
    with zipfile.ZipFile(io.BytesIO(raw)) as z:
        members = [m for m in z.infolist() if not m.is_dir()]
        require(len(members)==3 and all(m.file_size < 65536 for m in members),"ARCHIVE_BOUNDS")
        require(all(not PurePosixPath(m.filename).is_absolute() and ".." not in PurePosixPath(m.filename).parts for m in members),"ARCHIVE_PATH")
        files = {PurePosixPath(m.filename).name:z.read(m) for m in members}
    require(set(files)=={"result.csv","validation.json","receipt.json"},"ARTIFACT_ALLOWLIST")
    result, proof, receipt = (files[k] for k in ("result.csv","validation.json","receipt.json"))
    rows = validate_csv(result)
    p,r = json.loads(proof),json.loads(receipt)
    require(p["schema"]=="suprachat-r75-task-validator/v1" and p["accepted"] is True and p["rows"]==128 and p["result_sha256"]==digest(result),"VALIDATOR_BINDING")
    require(r["schema"]=="suprachat-r75-actual-task/v1" and r["outcome"]=="ACCEPTED" and r["rows"]==128 and r["store_revision"]==6,"DURABLE_OUTCOME")
    require(r["result_sha256"]==digest(result) and r["validator_sha256"]==digest(proof),"RECEIPT_DIGEST_BINDING")
    require(r["host_restarted"] is True and r["production_authority"] is False and r["automatic_replay"] is False,"AUTHORITY_BOUNDARY")
    return rows, digest(result), digest(proof), r
def main():
    inp,out = map(Path,sys.argv[1:3])
    out.mkdir(parents=True,exist_ok=False)
    receipts=[]
    for os,(ident,sha) in SOURCES.items():
        rows, result, proof, r = load(inp/(ident+".zip"),sha)
        receipts.append({"os":os,"artifact_id":ident,"archive_sha256":sha,"result_sha256":result,"validator_sha256":proof,"rows":len(rows),"store_revision":r["store_revision"],"task_id":r["task_id"]})
    require(len({r["result_sha256"] for r in receipts})==1 and len({r["validator_sha256"] for r in receipts})==1,"CROSS_OS_DIVERGENCE")
    require(len({r["task_id"] for r in receipts})==3,"DISTINCT_TASK_ATTEMPTS")
    # Tamper one arithmetic result while retaining a well-formed CSV.
    tampered = ("n,cube\n" + "".join(f"{n},{n**3+(1 if n==64 else 0)}\n" for n in range(1,129))).encode()
    try:
        validate_csv(tampered)
    except ValueError as e:
        require(str(e)=="INDEPENDENT_ARITHMETIC","WRONG_NEGATIVE")
    else:
        raise ValueError("TAMPER_NOT_REJECTED")
    points=" ".join(f"{72+600*(n-1)/127:.2f},{300-230*v/(128**3):.2f}" for n,v in rows)
    svg=f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 744 380" role="img" aria-labelledby="t d">
<title id="t">Validated W9 task result: n cubed</title><desc id="d">All 128 rows independently recomputed from three public operating-system artifacts. The cube grows from 1 to 2097152.</desc>
<rect width="744" height="380" fill="#fff"/><g font-family="sans-serif" fill="#172338">
<text x="30" y="30" font-size="21" font-weight="bold">Actual W9 task output</text><text x="30" y="52" font-size="13">128 rows · 3 independent hosted task instances</text>
<g stroke="#d6dde5" stroke-width="1"><path d="M72 70H672 M72 127.5H672 M72 185H672 M72 242.5H672 M72 300H672"/></g>
<path d="M72 70V300H672" fill="none" stroke="#45556b"/><g font-size="11"><text x="64" y="74" text-anchor="end">2,097,152</text><text x="64" y="304" text-anchor="end">0</text><text x="72" y="317">1</text><text x="672" y="317" text-anchor="end">128</text><text x="372" y="344" text-anchor="middle">n</text></g>
<polyline points="{points}" fill="none" stroke="#176c80" stroke-width="3"/><text x="30" y="367" font-size="12">Source: run 46394307105 · synthetic fixture, not production authority</text></g></svg>'''
    (out/"task-result.svg").write_text(svg,encoding="utf-8")
    doc={"schema":"suprachat-r77-product-review/v1","source_run":46394307105,"source_head":"d1b512a11886ce54157030b001b38f4d9b6cb40d","artifacts":receipts,"negative":"TAMPER_REJECTED","result":"PASS","production_authority":False}
    (out/"receipt.json").write_text(json.dumps(doc,indent=2)+"\n",encoding="utf-8")
    table="".join(f"<tr><th>{html.escape(r['os'])}</th><td>{r['artifact_id']}</td><td>{r['rows']}</td><td>{r['store_revision']}</td><td>PASS</td></tr>" for r in receipts)
    (out/"index.html").write_text(f'''<!doctype html><html lang="en"><meta charset="utf-8"><title>SupraChat W9 actual product review</title><style>body{{font:16px system-ui;max-width:940px;margin:40px auto;padding:0 20px;color:#172338}} table{{border-collapse:collapse;width:100%}}td,th{{padding:9px;border-bottom:1px solid #ccc;text-align:left}}img{{width:100%;max-width:744px}}</style><h1>W9 actual task production</h1><p>Three hosted instances produced matching CSV and validator evidence. An independent consumer recomputed every row and rejected a deliberate arithmetic mutation. Durable acceptance was observed in the original fixture, not a live authorized workspace.</p><img src="task-result.svg" alt="Chart of all 128 validated cubic values"><table><thead><tr><th>OS</th><th>Artifact</th><th>Rows</th><th>Store revision</th><th>Independent result</th></tr></thead><tbody>{table}</tbody></table><p><a href="receipt.json">Machine-readable provenance and receipt</a></p></html>''',encoding="utf-8")
    print("R77_ACTUAL_PRODUCT_REVIEW_PASS")
if __name__=="__main__":
    main()
