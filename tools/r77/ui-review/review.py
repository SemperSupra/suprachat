"""Create a review pack from actual owned Avalonia render frames, not mockups."""
import base64, hashlib, html, json, re, shutil, struct, sys
from pathlib import Path

PIN="7bf5864e592b31d2ca60355070be1c5ac34e4d0c"
SIZES=[(900,480),(1024,768),(1280,720),(1440,900),(1920,1080)]
SCALES=[100,120,150,200]
GRID={f"workspace-{w}x{h}-text{s}.png":(w,h) for s in SCALES for w,h in SIZES}
EXTRA=["settings-text200-dark.png",*[f"area-{n}-900x480-text200.png" for n in range(1,5)],"session-drafts-900x480-text200.png","workspace-settings-validation-text200.png"]
def require(ok,code):
    if not ok: raise ValueError(code)
def dimensions(b):
    require(len(b)>32 and b[:8]==b"\x89PNG\r\n\x1a\n" and b[12:16]==b"IHDR","INVALID_PNG")
    w,h=struct.unpack(">II",b[16:24])
    require(0<w<=4096 and 0<h<=4096,"PNG_BOUNDS")
    return w,h
def main():
    source,out=map(Path,sys.argv[1:3])
    out.mkdir(parents=True,exist_ok=False)
    frames=out/"frames"
    frames.mkdir()
    raw=json.loads((source/"receipt.json").read_text(encoding="utf-8"))
    require(raw["schema"]=="suprachat-owned-ui-experience-checks/v1" and raw["source_sha"]==PIN,"EXACT_SOURCE")
    require(raw["status"]=="PASS" and not raw["failures"] and len(raw["checks"])>0,"RENDERER_RED")
    require(raw["native_assistive_technology_verified"] is False and raw["provider_requests"] is False,"SCOPE")
    names=list(GRID)+EXTRA
    require({p.name for p in source.glob("*.png")}==set(names),"IMAGE_SET_MISMATCH")
    entries=[]
    for name in names:
        content=(source/name).read_bytes()
        w,h=dimensions(content)
        if name in GRID:
            require((w,h)==GRID[name],"WORKSPACE_DIMENSION_MISMATCH:"+name)
        require(len(content)<8_000_000,"IMAGE_SIZE_BOUND")
        (frames/name).write_bytes(content)
        entries.append({"file":name,"width":w,"height":h,"sha256":hashlib.sha256(content).hexdigest()})
    try: dimensions(b"not a PNG")
    except ValueError as e: require(str(e)=="INVALID_PNG","WRONG_NEGATIVE")
    else: raise ValueError("INVALID_PNG_ACCEPTED")
    # Contact sheets group by text scale. PNGs are the exact actual renderer captures.
    for scale in SCALES:
        group=[e for e in entries if e["file"].endswith(f"-text{scale}.png") and e["file"].startswith("workspace-")]
        cells=[]
        for i,e in enumerate(group):
            x=20+(i%2)*520;y=75+(i//2)*337
            data=base64.b64encode((frames/e["file"]).read_bytes()).decode("ascii")
            cells.append(f'<text x="{x}" y="{y}" font-size="16">{e["width"]} × {e["height"]} · text {scale}%</text><rect x="{x}" y="{y+10}" width="500" height="310" fill="#e2e8f0"/><image x="{x}" y="{y+10}" width="500" height="310" preserveAspectRatio="xMidYMid meet" href="data:image/png;base64,{data}"/>')
        sheet=f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1060 1110"><title>Actual SupraChat render frames, text {scale}%</title><rect width="1060" height="1110" fill="#f8fafc"/><g font-family="sans-serif" fill="#172338"><text x="20" y="35" font-size="22" font-weight="bold">SupraChat #210 — actual owned layout captures</text><text x="20" y="55" font-size="13">Pinned source 7bf5864 · headless Avalonia · no provider or native AT</text>{"".join(cells)}</g></svg>'
        (out/f"contact-text{scale}.svg").write_text(sheet,encoding="utf-8")
    cards="".join(f'<figure><a href="frames/{e["file"]}"><img loading="lazy" src="frames/{e["file"]}" alt="{html.escape(e["file"].replace(".png",""))} actual captured interface"></a><figcaption>{html.escape(e["file"])} · {e["width"]} × {e["height"]}</figcaption></figure>' for e in entries)
    sheets=" · ".join(f'<a href="contact-text{s}.svg">{s}%</a>' for s in SCALES)
    (out/"index.html").write_text(f'''<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>SupraChat actual UI review</title><style>body{{font:16px system-ui;max-width:1300px;margin:32px auto;padding:0 20px;color:#172338}}main{{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(360px,100%),1fr));gap:20px}}figure{{margin:0;border:1px solid #ccd6e0;padding:8px}}img{{display:block;width:100%;height:auto}}figcaption{{font-size:13px;overflow-wrap:anywhere}}a:focus-visible{{outline:3px solid #176c80}}</style><h1>Actual SupraChat UI render review</h1><p>Source #210 at {PIN}. These are rendered application-owned controls, not mockups or a native screen-reader/IME test. The current public main is not this candidate. Open an image to inspect it at original resolution.</p><p>Contact sheets: {sheets}.</p><main>{cards}</main><p><a href="receipt.json">Image dimensions, hashes and scope</a> · <a href="renderer-receipt.json">Original renderer checks</a></p></html>''',encoding="utf-8")
    shutil.copyfile(source/"receipt.json",out/"renderer-receipt.json")
    receipt={"schema":"suprachat-r77-visual-review/v1","source_sha":PIN,"source_pr":210,"scope":"OWNED_AVALONIA_HEADLESS_ONLY","native_at":"NOT_RUN","provider_requests":False,"renderer_checks":len(raw["checks"]),"frame_count":len(entries),"frames":entries,"invalid_png_negative":"PASS","result":"PASS"}
    (out/"receipt.json").write_text(json.dumps(receipt,indent=2)+"\n",encoding="utf-8")
    print(f"R77_ACTUAL_UI_REVIEW_PASS frames={len(entries)} renderer_checks={len(raw['checks'])}")
if __name__=="__main__": main()
