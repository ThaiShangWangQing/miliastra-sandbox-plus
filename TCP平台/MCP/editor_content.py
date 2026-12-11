"""Local immutable payloads and the two user-provided knowledge projects."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from urllib.parse import quote, unquote

from editor_host import HERE, Failure, decoded, digest, encode

_bundle=HERE.parent.parent
DATA = _bundle/"数据" if (_bundle/"运行环境/Python/python.exe").is_file() else Path(os.environ["LOCALAPPDATA"])/"BeyondEditorMCP"/"data"
BLOBS = DATA/"blobs"
KNOWLEDGE=HERE.parent/"知识库"
KB = KNOWLEDGE/"Miliastra-toolbox-main"/"knowledge"/"Miliastra-knowledge"
UPDATER = KNOWLEDGE/"更新日志内容对比"
PAGES = UPDATER/"页面内容"
PUBLISHED = DATA/"knowledge"
WORK = tempfile.TemporaryDirectory(prefix="beyond-mcp-")
STAGE = Path(WORK.name)

def immutable(data):
    key = digest(data)
    path = BLOBS/key
    if not path.exists():
        BLOBS.mkdir(parents=True, exist_ok=True)
        temp = BLOBS/(key+"."+uuid.uuid4().hex+".tmp")
        try:
            temp.write_bytes(data)
            temp.replace(path)
        finally:
            temp.unlink(missing_ok=True)
    return {"uri":"editor://blobs/"+key,"sha256":key,"size":len(data)}

def blob_path(uri):
    match = re.fullmatch(r"editor://blobs/([a-f0-9]{64})",uri)
    if not match or not (BLOBS/match[1]).is_file():
        raise Failure("NOT_FOUND","未知二进制资源")
    return BLOBS/match[1]

def read_blob(a):
    p=blob_path(a["resource"])
    size=p.stat().st_size
    if a["offset"]>size: raise Failure("INVALID_RANGE","起始位置超过资源长度")
    with p.open("rb") as f:
        f.seek(a["offset"]);data=f.read(min(a["length"],size-a["offset"]))
    end=a["offset"]+len(data)
    return {"base64":encode(data),"sha256":p.name,"size":size,"nextOffset":end,"complete":end==size}

def write_blob(a):
    phase=a["phase"]
    if phase=="begin":
        name=uuid.uuid4().hex
        (STAGE/name).touch(exist_ok=False)
        return {"uploadId":name,"nextOffset":0}
    name=a.get("uploadId","")
    if not re.fullmatch(r"[0-9a-f]{32}",name) or not (STAGE/name).is_file():
        raise Failure("UNKNOWN_UPLOAD","上传标识无效")
    p=STAGE/name
    if phase=="abort":
        p.unlink();return {"aborted":True}
    if phase=="append":
        data=decoded(a["base64"]);offset=a["offset"]
        with p.open("r+b") as f:
            f.seek(0,2);size=f.tell()
            if offset==size: f.write(data)
            elif offset<size:
                f.seek(offset)
                if f.read(len(data))!=data: raise Failure("OFFSET_CONFLICT","该偏移已写入其他数据")
            else: raise Failure("INVALID_RANGE","分块之间有空洞")
        return {"uploadId":name,"nextOffset":p.stat().st_size}
    if phase!="finish":raise ValueError("未知上传阶段")
    if p.stat().st_size!=a["size"]:raise Failure("SIZE_MISMATCH","上传长度有误")
    with p.open("rb") as f: actual=hashlib.file_digest(f,"sha256").hexdigest()
    if a["sha256"].lower()!=actual:raise Failure("HASH_MISMATCH","上传哈希有误")
    BLOBS.mkdir(parents=True,exist_ok=True)
    # STAGE and LOCALAPPDATA may be on different volumes.
    with tempfile.NamedTemporaryFile(dir=BLOBS,delete=False) as tmp:
        target=Path(tmp.name)
    try:
        shutil.copyfile(p,target);target.replace(BLOBS/actual)
    finally: target.unlink(missing_ok=True)
    p.unlink()
    return {"uri":"editor://blobs/"+actual,"sha256":actual,"size":a["size"]}

def versions():
    return sorted({m[1] for p in PAGES.rglob('*_content_原始.html')
                   if (m:=re.match(r'「([^」]+)」',p.name))})

def documents():
    for path in sorted(KB.rglob("*.md")):
        if path.name!="AGENTS.md":
            yield "local",path.relative_to(KB).as_posix(),path
    active=PUBLISHED/"active.json"
    if active.is_file():
        entry=json.loads(active.read_text("utf8"));folder=PUBLISHED/entry["index"]
        for path in sorted(folder.glob("*.txt")):
            yield entry["version"],"reports/"+path.name,path
        # Read the published text snapshot instead of mutable upstream files.
        for path in sorted((folder/"pages").rglob("*.txt")):
            yield entry["version"],path.relative_to(folder).as_posix(),path

def doc_uri(version,document):
    return "editor://knowledge/"+quote(version,safe="")+"/"+quote(document,safe="")

def knowledge_read(a):
    match=re.fullmatch(r"editor://knowledge/([^/]+)/(.+)",a["resource"])
    if not match:raise ValueError("无效知识库 URI")
    version,name=map(unquote,match.groups())
    # Resolve only previously indexed sources; the URI cannot select an arbitrary file.
    for v,n,p in documents():
        if (v,n)==(version,name):
            raw=p.read_bytes();text=raw.decode("utf-8-sig")
            offset=a.get("offset",0);length=a.get("length",len(text))
            return {"resource":a["resource"],"version":v,"document":n,"sha256":digest(raw),"text":text[offset:offset+length],
                    "offset":offset,"totalCharacters":len(text),"nextOffset":min(offset+length,len(text))}
    raise Failure("NOT_FOUND","知识库中没有该文档")

def search(a):
    words=a["query"].casefold().split()
    if not words:raise ValueError("查询不能为空")
    hits=[]
    for v,n,p in documents():
        if a.get("version",v)!=v:continue
        if a.get("side")=="client" and not n.startswith("client/"):continue
        if a.get("side")=="server" and n.startswith("client/"):continue
        body=p.read_text("utf-8-sig",errors="replace")
        lower=body.casefold();title=n.casefold()
        if not all(w in title or w in lower for w in words):continue
        # Prefer body lines that contain every term, skipping boilerplate Markdown navigation.
        lines=body.splitlines()
        line=next((i for i,s in enumerate(lines) if all(w in s.casefold() for w in words) and "](http" not in s),
                  next((i for i,s in enumerate(lines) if any(w in s.casefold() for w in words)),0))
        hits.append((sum(w in title for w in words),{"resource":doc_uri(v,n),"version":v,"document":n,
                     "line":line+1,"snippet":lines[line][:350] if lines else ""}))
    return [h for _,h in sorted(hits,key=lambda x:(-x[0],x[1]["document"]))]

def update_knowledge(a):
    from html.parser import HTMLParser
    class Text(HTMLParser):
        def __init__(self):
            super().__init__();self.lines=[];self.hidden=0
        def handle_starttag(self,tag,attrs):
            if tag in ("script","style"):self.hidden+=1
        def handle_endtag(self,tag):
            if tag in ("script","style"):self.hidden=max(0,self.hidden-1)
        def handle_data(self,data):
            if not self.hidden and data.strip():self.lines.append(data.strip())
    old,new=a["sourceVersion"],a["targetVersion"]
    available=versions()
    if old==new or old not in available or new not in available:
        raise Failure("UNKNOWN_VERSION",f"请选择两个不同的已存档版本：{available}")
    def pages(v):
        return {p.relative_to(PAGES).parent.as_posix()+"/"+p.name[len(v)+2:]:p
                for p in PAGES.rglob('*_content_原始.html') if p.name.startswith("「"+v+"」")}
    left,right=pages(old),pages(new)
    changes={"added":sorted(right.keys()-left.keys()),"removed":sorted(left.keys()-right.keys()),
             "changed":sorted(k for k in left.keys()&right.keys() if left[k].read_bytes()!=right[k].read_bytes())}
    if a["mode"]=="preview":return changes
    PUBLISHED.mkdir(parents=True,exist_ok=True)
    key=uuid.uuid4().hex; folder=PUBLISHED/key;folder.mkdir()
    cfg={"旧版本":old,"新版本":new,"页面内容目录":str(PAGES.resolve()),"输出目录":str(folder),
         "HTML输出目录":str(folder/"html"),"日志目录":str(folder/"logs"),"指南目录":str((UPDATER/"综合指南").resolve())}
    cfg_path=folder/"config.json";cfg_path.write_text(json.dumps(cfg,ensure_ascii=False),"utf8")
    script=UPDATER/"综合指南/文档对比/html_compare_tool_v8.py"
    try:
        with (folder/"run.log").open("wb") as log:
            run=subprocess.run([sys.executable,"-X","utf8",str(script),"1","--config="+str(cfg_path)],cwd=script.parent,
                               stdin=subprocess.DEVNULL,stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
        if run.returncode or not list(folder.glob("*.txt")):raise Failure("UPDATE_FAILED","对比工程未产生 TXT 报告")
        for rel,path in right.items():
            parsed=Text();parsed.feed(path.read_text("utf-8-sig",errors="replace"));parsed.close()
            out=(folder/"pages"/rel).with_suffix(".txt");out.parent.mkdir(parents=True,exist_ok=True)
            out.write_text("\n".join(parsed.lines),"utf8")
        tmp=PUBLISHED/(key+".json");tmp.write_text(json.dumps({"index":key,"version":new},ensure_ascii=False),"utf8")
        tmp.replace(PUBLISHED/"active.json")
    except BaseException:
        shutil.rmtree(folder)
        raise
    return dict(**changes,publishedVersion=new,index=key,documents=len(right))
