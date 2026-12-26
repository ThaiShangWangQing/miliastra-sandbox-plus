"""Assemble an x64 offline release from locally installed components. No network operations."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys

SOURCE=Path(__file__).resolve().parent
sys.path.insert(0,str(SOURCE))
from editor_payload import copy_listed_editor
SKIP=shutil.ignore_patterns(".git",".venv","node_modules","__pycache__","*.pyc",".env",".env.local",".env.production",
                            ".pytest_cache",".mypy_cache","*.log","*.pdb")

def tree(src,dest,ignore=SKIP):
    shutil.copytree(src,dest,dirs_exist_ok=True,ignore=ignore)

def copy(src,dest):
    dest.parent.mkdir(parents=True,exist_ok=True)
    shutil.copy2(src,dest)

def main(args):
    out=args.output.resolve()
    host=out/"TCP平台"
    for folder in ("MCP","WpfCanvas","原生路径还原-CSharp"):
        src=SOURCE/folder
        for f in src.iterdir():
            if f.is_file() and f.suffix in {".csproj",".cs",".tsv",".pb",".py",".json",".ps1",".cmd",".txt",".md"}:
                copy(f,host/folder/f.name)
    tree(SOURCE/"原生路径还原-CSharp/bin/r3.25",host/"原生路径还原-CSharp/bin/r3.25")
    copy(SOURCE/"WpfCanvas/bin/r1.16.0/OfflineCanvas.dll",host/"WpfCanvas/bin/r1.16.0/OfflineCanvas.dll")
    copy(SOURCE/"WpfCanvas/bin/r1.16.0/editor-profile.json",host/"WpfCanvas/bin/r1.16.0/editor-profile.json")
    for name in ("OfflineCanvas.runtimeconfig.json","OfflineCanvas.deps.json","MiliastraGameRouter73.dll","MiliastraGameRouter73.deps.json","MiliastraGameCanvas73.dll","MiliastraGameCanvas73.deps.json","MiliastraGameCanvas73.runtimeconfig.json"):
        copy(SOURCE/"WpfCanvas/bin/r1.16.0"/name,host/"WpfCanvas/bin/r1.16.0"/name)
    tree(SOURCE/"原生路径还原-CSharp/LuaCompiler",host/"原生路径还原-CSharp/LuaCompiler")
    tree(SOURCE/"WpfCanvas/Icons",host/"WpfCanvas/Icons")
    copy(SOURCE/"archive.py",host/"archive.py")
    copy(SOURCE/"editor_payload.py",host/"editor_payload.py")
    copy(SOURCE/"环境.ps1",host/"环境.ps1")
    copy(SOURCE/"在线会话.ps1",host/"在线会话.ps1")
    tree(SOURCE/"WpfCanvas/HookRouter",host/"WpfCanvas/HookRouter",shutil.ignore_patterns("obj","bin"))
    copy(Path(__file__),host/"打包离线版.py")
    for folder in ("MCP开发",):
        if (SOURCE/folder).is_dir():
            tree(SOURCE/folder,host/folder)
    if (SOURCE/"读写验证-r3/内容校验").is_dir():
        tree(SOURCE/"读写验证-r3/内容校验",host/"读写验证-r3/内容校验")
    for pattern in ("*MCP*.json","*画布*.json","*注释*.json","*整理*.json","r3.17-节点图整理测试用.png","画布1.9-整理*.png","画布1.9.1-整理*.png"):
        for f in (SOURCE/"读写验证-r3").glob(pattern):copy(f,host/"读写验证-r3"/f.name)
    for folder in ("Miliastra-toolbox-main","更新日志内容对比"):
        tree((SOURCE/"知识库"/folder).resolve(),host/"知识库"/folder)
    editor=out/"编辑器"
    for f in (() if copy_listed_editor(args.editor, editor) else args.editor.iterdir()):
        if f.is_dir() and f.name!="Log" and not f.name.startswith("_"): tree(f.resolve(),editor/f.name)
        if f.is_file() and f.suffix.lower() in {".dll",".exe",".config",".json"}:
            copy(f,editor/f.name)
    (editor/"Log").mkdir(exist_ok=True)
    # 节点定义索引不在游戏清单内，随包补入一份，避免离线编辑器没有节点表。
    bundled_defs=SOURCE.parent/"数据/编辑器补充/node_defs.json"
    if bundled_defs.is_file():
        copy(bundled_defs,out/"数据/编辑器补充/node_defs.json")
    if bundled_defs.exists() and not (editor/"Resource/Json/Beyond/node_defs.json").exists():
        copy(bundled_defs,editor/"Resource/Json/Beyond/node_defs.json")
    runtime=out/"运行环境/dotnet"
    for name in ("dotnet.exe","LICENSE.txt","ThirdPartyNotices.txt"):copy(args.dotnet/name,runtime/name)
    fxr=max((args.dotnet/"host/fxr").iterdir(),key=lambda p:tuple(int(n) for n in p.name.split(".")))
    tree(fxr,runtime/"host/fxr"/fxr.name)
    for name in ("shared/Microsoft.NETCore.App","shared/Microsoft.WindowsDesktop.App"):
        tree(args.dotnet/name/args.dotnet_version,runtime/name/args.dotnet_version)
    python=out/"运行环境/Python"
    for f in args.python.iterdir():
        if f.is_file() and (f.suffix.lower() in {".exe",".dll"} or f.name=="LICENSE.txt"):copy(f,python/f.name)
    tree(args.python/"DLLs",python/"DLLs")
    tree(args.python/"Lib",python/"Lib",shutil.ignore_patterns("site-packages","__pycache__","*.pyc","test","idlelib"))
    tree(args.site_packages,python/"Lib/site-packages")
    dll=next(f for f in python.glob("python3*.dll") if f.stem!="python3")
    dll.with_suffix("._pth").write_text(".\nDLLs\nLib\nLib/site-packages\n../../TCP平台/MCP\n../../TCP平台\nimport site\n","utf8")
    # The offline comparer uses stdlib HTMLParser. Publish only the text and report consumed by MCP.
    kb=SOURCE.parent/"数据/knowledge"
    if not (kb/"active.json").exists():
        kb=Path(os.environ["LOCALAPPDATA"])/"BeyondEditorMCP/data/knowledge"
    if (kb/"active.json").exists():
        index=json.loads((kb/"active.json").read_text("utf8"))["index"]
        target=out/"数据/knowledge"
        tree(kb/index/"pages",target/index/"pages")
        for f in (kb/index).glob("*.txt"):copy(f,target/index/f.name)
        copy(kb/"active.json",target/"active.json")
    if (SOURCE.parent/"docs").is_dir():tree(SOURCE.parent/"docs",out/"docs")
    for name in ("check-scripts.cmd","部署.cmd","生成MCP配置.cmd","启动在线编辑器.cmd","启动在线编辑器.ps1","在线使用说明.md","首次部署.cmd","发行说明.md","7.3适配说明.md","start.ps1","启动编辑器.cmd","生成MCP配置.ps1","部署.ps1","update_editor.py","verify_files.py",
                 "使用说明.md","README.md","MCP在线与离线对比.md","多人协作.md","发行说明.md","LICENSE","THIRD_PARTY_NOTICES.md"):
        if (SOURCE.parent/name).is_file():
            copy(SOURCE.parent/name,out/name)
    (out/"release.json").write_text(json.dumps({"version":"1.16.0-beta.2","scope":"local","roomProtocol":2,"platform":"windows-x64",
        "wpfVersion":"7.3.0.49816948","start":"启动编辑器.cmd","onlineStart":"启动在线编辑器.cmd"},ensure_ascii=False,indent=1),"utf8")
    manifest={}
    for f in sorted(out.rglob("*")):
        rel=f.relative_to(out)
        if f.is_file() and f!=out/"文件清单.json" and rel.parts[0]!="运行日志" and rel.parts[:2]!=("编辑器","Log"):
            with f.open("rb") as stream:manifest[f.relative_to(out).as_posix()]=hashlib.file_digest(stream,"sha256").hexdigest()
    (out/"文件清单.json").write_text(json.dumps({"version":"1.16.0-beta.2","sha256":manifest},ensure_ascii=False,indent=1),"utf8")
    print(out)

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    for opt in ("output","editor","dotnet","python","site-packages"):
        parser.add_argument("--"+opt,type=Path,required=True)
    parser.add_argument("--level", type=Path, help=argparse.SUPPRESS)  # Legacy callers may still supply it.
    parser.add_argument("--dotnet-version",required=True)
    main(parser.parse_args())
