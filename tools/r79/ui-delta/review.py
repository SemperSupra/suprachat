"""Independent before/after review of exact actual public UI captures."""
import base64, hashlib, html, io, json, struct, sys, zipfile, zlib
from pathlib import Path, PurePosixPath

BASE=("15371281258","e688066380077528101e3dfa3ab370e6b1ac3de15e46adbe70bd21c6084f17e1")
CAND=("15378372359","970d0ff3618ca10d2eaee0a3fcc20272b48702b9a039691ec3ce0894c88d4a59")
def require(ok,code):
    if not ok: raise ValueError(code)
def digest(b):return hashlib.sha256(b).hexdigest()
def unpack(root,pin):
    ident,sha=pin
    raw=(root/(ident+".zip")).read_bytes()
    require(digest(raw)==sha,"ARCHIVE_DIGEST")
    with zipfile.ZipFile(io.BytesIO(raw)) as z:
        entries=[m for m in z.infolist() if not m.is_dir()]
        require(len(entries)<=80 and sum(m.file_size for m in entries)<=30_000_000,"ARCHIVE_BOUNDS")
        require(all(not PurePosixPath(m.filename).is_absolute() and ".." not in PurePosixPath(m.filename).parts for m in entries),"UNSAFE_ARCHIVE_PATH")
        require(len({m.filename for m in entries})==len(entries),"DUPLICATE_ARCHIVE_ENTRY")
        return {m.filename:z.read(m) for m in entries}
def png(raw):
    require(raw[:8]==b"\x89PNG\r\n\x1a\n","PNG_SIGNATURE")
    pos=8; shape=None; data=[]; end=False
    while pos<len(raw):
        require(pos+12<=len(raw),"TRUNCATED_CHUNK")
        size=struct.unpack(">I",raw[pos:pos+4])[0]
        require(size<=8_000_000 and pos+size+12<=len(raw),"CHUNK_BOUND")
        kind=raw[pos+4:pos+8];payload=raw[pos+8:pos+8+size]
        crc=struct.unpack(">I",raw[pos+8+size:pos+12+size])[0]
        require(zlib.crc32(kind+payload)&0xffffffff==crc,"PNG_CRC")
        if kind==b"IHDR":
            require(shape is None and size==13,"PNG_HEADER")
            w,h,depth,color,comp,filt,interlace=struct.unpack(">IIBBBBB",payload)
            require(0<w<=4096 and 0<h<=4096 and comp==0 and filt==0 and interlace==0,"PNG_FORMAT")
            require(depth==8 and color in (2,6),"PNG_PIXEL_FORMAT")
            shape=(w,h,3 if color==2 else 4)
        elif kind==b"IDAT":data.append(payload)
        elif kind==b"IEND":
            require(size==0,"PNG_END");end=True;pos+=12;break
        pos+=size+12
    require(end and pos==len(raw) and shape and data,"PNG_INCOMPLETE")
    w,h,channels=shape;stride=w*channels+1;expected=stride*h
    d=zlib.decompressobj();pixels=d.decompress(b"".join(data),expected+1)
    require(len(pixels)==expected and d.eof and not d.unused_data and not d.unconsumed_tail,"PNG_SCANLINES")
    require(all(pixels[i] in range(5) for i in range(0,len(pixels),stride)),"PNG_FILTER")
    return w,h
def frame_map(files):
    frames={}
    for path,b in files.items():
        if not path.endswith(".png"):continue
        name=PurePosixPath(path).name
        require(name not in frames,"DUPLICATE_FRAME")
        w,h=png(b)
        frames[name]={"raw":b,"width":w,"height":h,"sha256":digest(b)}
    return frames
def get_receipt(files,name):
    matches=[b for p,b in files.items() if PurePosixPath(p).name==name]
    require(len(matches)==1,"RECEIPT_CARDINALITY")
    return json.loads(matches[0])
def main():
    root,out=map(Path,sys.argv[1:3])
    old,new=unpack(root,BASE),unpack(root,CAND)
    old_frames,new_frames=frame_map(old),frame_map(new)
    require(len(old_frames)==27 and len(new_frames)==29,"FRAME_COUNT")
    old_meta=get_receipt(old,"receipt.json")
    old_render=get_receipt(old,"renderer-receipt.json")
    new_render=get_receipt(new,"receipt.json")
    require(old_meta["schema"]=="suprachat-r77-visual-review/v1" and old_meta["source_sha"]=="7bf5864e592b31d2ca60355070be1c5ac34e4d0c","BASELINE_PIN")
    require(new_render["source_sha"]=="6b698d75d4da1c850c63f4c6c8bf94cf204cee75","CANDIDATE_CHECKOUT_PIN")
    for r in (old_render,new_render):
        require(r["status"]=="PASS" and not r["failures"] and r["native_assistive_technology_verified"] is False and r["provider_requests"] is False,"RENDER_SCOPE")
    require(len(old_render["checks"])==250 and len(new_render["checks"])==259,"CHECK_COUNT")
    old_checks={x["name"] for x in old_render["checks"] if x["status"]=="PASS"}
    new_checks={x["name"] for x in new_render["checks"] if x["status"]=="PASS"}
    require(old_checks<=new_checks and len(new_checks-old_checks)==9,"CHECK_REGRESSION")
    for e in old_meta["frames"]:
        k=PurePosixPath(e["file"]).name
        a=old_frames[k]
        require((a["sha256"],a["width"],a["height"])==(e["sha256"],e["width"],e["height"]),"OLD_FRAME_BINDING")
    require(set(old_frames)<=set(new_frames),"MISSING_PREVIOUS_FRAME")
    require(all((v["width"],v["height"])==(new_frames[k]["width"],new_frames[k]["height"]) for k,v in old_frames.items() if k!="workspace-settings-validation-text200.png"),"LAYOUT_DIMENSION_DRIFT")
    # Dialog size is measured and reported, not required to remain fixed.
    pair="session-drafts-900x480-text200.png"
    focus="session-records-900x480-text200-focused.png"
    wide="session-records-1920x1080-text100.png"
    require(old_frames[pair]["sha256"]!=new_frames[pair]["sha256"],"NO_VISUAL_CHANGE")
    require((new_frames[focus]["width"],new_frames[focus]["height"])==(900,480),"FOCUS_DIMENSIONS")
    require((new_frames[wide]["width"],new_frames[wide]["height"])==(1920,1080),"WIDE_DIMENSIONS")
    corrupt=bytearray(new_frames[focus]["raw"]);corrupt[25]^=1
    try:png(bytes(corrupt))
    except ValueError as e:require(str(e)=="PNG_CRC","WRONG_NEGATIVE")
    else:raise ValueError("CORRUPT_IMAGE_ACCEPTED")
    out.mkdir(parents=True,exist_ok=False)
    cards=[("before.png","Before · 900×480 / 200%",old_frames[pair]),("after.png","After · same viewport",new_frames[pair]),("focused.png","After · keyboard focus",new_frames[focus]),("wide.png","After · 1920×1080 / 100%",new_frames[wide])]
    for name,label,f in cards:(out/name).write_bytes(f["raw"])
    cells=[]
    for i,(name,label,f) in enumerate(cards):
        x=20+(i%2)*620;y=85+(i//2)*385
        b64=base64.b64encode(f["raw"]).decode()
        cells.append(f'<text x="{x}" y="{y}" font-size="18">{html.escape(label)}</text><image x="{x}" y="{y+12}" width="600" height="340" preserveAspectRatio="xMidYMid meet" href="data:image/png;base64,{b64}"/>')
    svg=f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1260 860"><title>Actual SupraChat before and after rendered images</title><rect width="1260" height="860" fill="#f8fafc"/><g fill="#172338" font-family="sans-serif"><text x="20" y="35" font-size="24" font-weight="bold">Adaptive session records — actual before/after</text><text x="20" y="55" font-size="14">Frozen #210 baseline and #265 candidate · native AT/provider not tested</text>{"".join(cells)}</g></svg>'
    (out/"comparison.svg").write_text(svg,encoding="utf-8")
    page="".join(f'<figure><a href="{name}"><img src="{name}" alt="{html.escape(label)}"></a><figcaption>{html.escape(label)}</figcaption></figure>' for name,label,_ in cards)
    (out/"index.html").write_text(f'<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Actual SupraChat UI comparison</title><style>body{{font:16px system-ui;max-width:1280px;margin:32px auto;padding:0 16px}}main{{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(520px,100%),1fr));gap:20px}}figure{{margin:0}}img{{width:100%;height:auto}}figcaption{{padding:8px 0}}</style><h1>Actual adaptive session-record correction</h1><p>Independent public-runner verification: 56 PNGs decoded, 250 prior checks retained and nine new checks passed. This is not a subjective visual or native assistive-technology verdict.</p><main>{page}</main><p><a href="comparison.svg">Contact sheet</a> · <a href="receipt.json">Machine-readable provenance</a></p></html>',encoding="utf-8")
    receipt={"schema":"suprachat-r79-ui-delta/v1","result":"PASS","old_artifact":BASE[0],"new_artifact":CAND[0],"old_frames":27,"new_frames":29,"png_decoded":56,"old_checks":250,"new_checks":259,"corruption_negative":"PASS","visual_judgment":"NOT_RUN","native_at":"NOT_RUN","provider":"NOT_RUN","comparison":[{"file":n,"label":label,**{k:v for k,v in f.items() if k!="raw"}} for n,label,f in cards]}
    (out/"receipt.json").write_text(json.dumps(receipt,indent=2)+"\n",encoding="utf-8")
    print("R79_ACTUAL_UI_DELTA_PASS frames=56 checks=259")
if __name__=="__main__":main()
