"""Build the project-only Windows overlay. No game or account files are read."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[2]
KIT = Path(__file__).resolve().parent
CANVAS = "TCP平台/WpfCanvas"
HOST = "TCP平台/原生路径还原-CSharp"
BASE = "Miliastra-Plus-Online-1.12.0-CN-7.3.0.49816948-r2"
TOP = "Plus-Online-Upgrade"
SOURCE = [
    "README.md", "7.3适配说明.md", "在线使用说明.md", "工具/在线升级/README.md", "使用说明.md",
    "启动在线编辑器.ps1", "启动在线编辑器.cmd", "部署.ps1", "生成MCP配置.ps1",
    "发行说明.md", "TCP平台/环境.ps1", "update_editor.py",
    "TCP平台/在线会话.ps1", "TCP平台/打包离线版.py", "TCP平台/MCP/README.md",
    "TCP平台/MCP/online_mcp.py", "TCP平台/MCP/editor_host.py",
] + [HOST+"/"+name for name in (
    "EditorCompatibility.cs", "启动离线编辑器.ps1", "EditorLifetime.cs", "EditorWire.cs",
    "EditorWire73.json", "NativeSession.csproj", "Snapshot.cs", "Program.cs", "LevelEdits.cs",
    "McpControl.cs", "ResourceEdits.cs", "AssetLibrary.cs"
)] + [CANVAS+"/"+name for name in (
    "CanvasComments.cs", "CommentEditor.cs", "NoteDialog.cs", "NoteImage.cs",
    "ContentValidation.cs", "EditorCommands.cs", "EditorEvents.cs", "GraphExport.cs",
    "GraphLayout.cs", "HookRouter/HookRouter.csproj", "HookRouter/StartupHook.cs",
    "NativeGraphContentValidation.cs", "NoteStyles.cs", "StartupHook.cs", "WpfCanvas.csproj",
    "editor-profile.json", "OnlineSession.cs")]
def digest(data):
    return hashlib.sha256(data).hexdigest()

def file_bytes(path):
    data=path.read_bytes()
    if path.suffix in {".ps1",".cmd"}:
        data=data.replace(b"\r\n",b"\n").replace(b"\n",b"\r\n")
    elif path.suffix in {".md",".py",".cs",".csproj",".json"}:
        data=data.replace(b"\r\n",b"\n")
    for s in (str(ROOT),str(Path.home()),"-----BEGIN PRIVATE KEY-----"):
        if s.encode() in data or s.encode("utf-16-le") in data:
            raise ValueError("local data in "+str(path))
    if re.search(rb"(?:ghp_|github_pat_)[a-zA-Z0-9_]{25,}",data):
        raise ValueError("check content of "+str(path))
    return data

def build(temp):
    binaries={}
    for name,csproj,folder,dll,extra,bins in [
        ("canvas","WpfCanvas.csproj",CANVAS,"OfflineCanvas",[],[".runtimeconfig.json"]),
        ("game","WpfCanvas.csproj",CANVAS,"MiliastraGameCanvas73",["-p:GameEditor=true"],[".runtimeconfig.json"]),
        ("router","HookRouter/HookRouter.csproj",CANVAS,"MiliastraGameRouter73",[],[]),
        ("host","NativeSession.csproj",HOST,"NativeSession",[],[".exe",".runtimeconfig.json"])]:
        out=temp/name
        subprocess.run(["dotnet","build",str(ROOT/folder/csproj),"-c","Release","--nologo","-v:q",
            "-p:DebugType=None","-p:DebugSymbols=false","-p:NuGetAudit=false",
            "-p:BaseIntermediateOutputPath="+str(temp/("obj-"+name))+"/","-p:DefaultItemExcludes=bin/**%3Bobj/**",
            "-o",str(out),*extra],check=True,cwd=ROOT)
        dest=folder+("/bin/r1.12.0/" if folder==CANVAS else "/bin/r3.22/")
        for ext in [".dll",".deps.json",*bins]:
            binaries[dest+dll+ext]=file_bytes(out/(dll+ext))
    binaries[CANVAS+"/bin/r1.12.0/editor-profile.json"]=file_bytes(ROOT/CANVAS/"editor-profile.json")
    return binaries

def put(z,key,body):
    zi=zipfile.ZipInfo(TOP+"/"+key,date_time=(2026,12,19,0,0,0))
    zi.compress_type=zipfile.ZIP_DEFLATED
    zi.create_system=0
    z.writestr(zi,body,compresslevel=7)

def main(output):
    if (ROOT / "check-scripts.cmd").exists():
        raise SystemExit("此工具仅适用于历史 v1.12.0 r2。请从提交 2f1d99d 构建旧增量，当前版本使用完整发行包。")
    output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="plus-build-") as temp:
        payload=build(Path(temp))
        payload.update({k:file_bytes(ROOT/k)for k in SOURCE})
        assert len(payload)==len({s.casefold()for s in payload})
        assert json.loads(payload[CANVAS+"/editor-profile.json"])["testedVersion"]=="CN 7.3.0.49816948"
        manifest=dict(base="v1.12.0",revision=2,sha256={k:digest(v)for k,v in sorted(payload.items())})
        target=output/(BASE+".zip")
        stage=target.with_suffix(".building")
        with zipfile.ZipFile(stage,"w")as z:
            for file in ["升级在线版.ps1","升级在线版.cmd"]:
                put(z,file,file_bytes(KIT/file))
            put(z,"使用步骤.txt",("请准备官方仓库 v1.12.0 Windows x64 原包，双击升级在线版.cmd。\r\n"
                "可指定原包 ZIP 或解压目录。使用说明和排错见 增量\\工具\\在线升级\\README.md。\r\n").encode("utf-8-sig"))
            put(z,"增量清单.json",json.dumps(manifest,ensure_ascii=False,indent=1).encode())
            for path,data in sorted(payload.items()):
                put(z,"增量/"+path,data)
        with zipfile.ZipFile(stage)as z:
            assert z.testzip()is None and len(z.namelist())==len(payload)+4
            for path,h in manifest["sha256"].items():assert digest(z.read(TOP+"/增量/"+path))==h
        stage.replace(target)
        sha=digest(target.read_bytes())
        target.with_suffix(".sha256").write_bytes((sha+"  "+target.name+"\n").encode("ascii"))
        print(len(payload),target.stat().st_size,sha)
if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--output",type=Path,default=ROOT/"升级包")
    main(parser.parse_args().output.resolve())
