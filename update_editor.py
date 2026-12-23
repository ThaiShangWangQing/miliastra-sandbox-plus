"""Stage a local WPF editor update and keep the last installation for rollback."""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import uuid

ROOT=Path(__file__).resolve().parent
EDITOR=ROOT/"编辑器"
PLATFORM=ROOT/"TCP平台"
sys.path.insert(0,str(PLATFORM))
from editor_payload import copy_listed_editor
CANVAS=PLATFORM/"WpfCanvas/bin/r1.14.0"
PROFILE=CANVAS/"editor-profile.json"

def dotnet():
    portable=ROOT/"运行环境/dotnet/dotnet.exe"
    if portable.exists():return portable
    found=shutil.which("dotnet")
    if not found:raise RuntimeError("未找到 dotnet：请安装 .NET 10 SDK，或先运行 部署.ps1 准备运行环境")
    return Path(found)

def check(source,profile):
    for name in ("BeyondEditor.exe","BeyondEditor.dll","Resource"):
        if not (source/name).exists():raise ValueError("缺少编辑器文件 "+name)
    runtime=ROOT/"运行环境/dotnet"
    env=dict(os.environ)
    if (runtime/"dotnet.exe").exists():env["DOTNET_ROOT_X64"]=str(runtime)
    subprocess.run([dotnet(),CANVAS/"OfflineCanvas.dll","--check-editor",source/"BeyondEditor.dll",profile],
                   check=True,env=env)
    # 目录更新也可以来自没有 beyond_pkg_version 的编辑器副本。
    binding=json.loads(profile.read_text("utf-8-sig"))
    for name,key in (("assets.bin","assetsMd5"),("beyondeditorassets.bin","editorAssetsMd5")):
        expected=binding.get(key)
        if not expected:raise ValueError("请更新 editor-profile.json，缺少预加载资源校验值 "+name)
        path=source/"Resource/BeyondAssets"/name
        digest=hashlib.md5()
        with path.open("rb") as file:
            for chunk in iter(lambda:file.read(1024*1024),b""):digest.update(chunk)
        if digest.hexdigest()!=expected.lower():
            raise ValueError(f"WPF 预加载资源校验失败 {path}，预期 {expected}，实测 {digest.hexdigest()}")

def update(source,profile,apply):
    source=source.resolve(strict=True);profile=profile.resolve(strict=True)
    check(source,profile)
    if not apply:return
    if EDITOR.exists() and (source==EDITOR or source.is_relative_to(EDITOR) or EDITOR.is_relative_to(source)):
        raise ValueError("更新来源必须与目标编辑器分开")
    powershell=Path(os.environ["SystemRoot"])/"System32/WindowsPowerShell/v1.0/powershell.exe"
    busy=subprocess.run([powershell,"-NoProfile","-NonInteractive","-Command",
        "if (@(Get-Process BeyondEditor,NativeSession -ErrorAction SilentlyContinue | Where-Object {$_.Path -and $_.Path.StartsWith($env:BEYOND_UPDATE_ROOT,[StringComparison]::OrdinalIgnoreCase)}).Count){exit 5};exit 0"],
        env=dict(os.environ,PSModulePath=str(powershell.parent/"Modules"),BEYOND_UPDATE_ROOT=str(ROOT)+os.sep)).returncode
    if busy:raise RuntimeError("请先关闭此离线沙箱的编辑器和 TCP 会话")
    # Staging and backup share a volume with the live directory, so directory renames are atomic.
    stage=ROOT/("编辑器-待更新-"+uuid.uuid4().hex[:8]);stage.mkdir()
    for p in (() if copy_listed_editor(source, stage) else source.iterdir()):
        if p.is_dir() and not p.name.startswith((".","_")) and p.name.lower() not in {"log","logs","backup","backups"}:
            shutil.copytree(p.resolve(),stage/p.name)
        elif p.is_file() and p.suffix.lower() in {".exe",".dll",".config",".json"}:
            shutil.copy2(p,stage/p.name)
    defs=ROOT/"数据/编辑器补充/node_defs.json"
    destination=stage/"Resource/Json/Beyond/node_defs.json"
    if defs.exists() and not destination.exists():
        destination.parent.mkdir(parents=True,exist_ok=True)
        shutil.copy2(defs,destination)
    (stage/"Log").mkdir(exist_ok=True)
    check(stage,profile)
    backup=PLATFORM/"版本备份"/("编辑器更新前-"+datetime.now().strftime("%Y%m%d-%H%M%S-%f"))
    backup.mkdir(parents=True)
    manifest=ROOT/"文件清单.json"
    if not manifest.exists():
        # 首次部署（尚未运行 部署.ps1）时补一份空清单，随后由本次更新写入实际哈希。
        manifest.write_text(json.dumps({"version":"deployed","sha256":{}},ensure_ascii=False,indent=1),"utf8")
    shutil.copy2(PROFILE,backup/"editor-profile.json")
    source_profile=PLATFORM/"WpfCanvas/editor-profile.json"
    if source_profile.exists():shutil.copy2(source_profile,backup/"source-editor-profile.json")
    shutil.copy2(manifest,backup/manifest.name)
    # Never write candidate changes into the installed game directory.
    had_editor=EDITOR.exists()
    if had_editor:EDITOR.rename(backup/"编辑器")
    try:
        stage.rename(EDITOR)
        if profile!=PROFILE:shutil.copy2(profile,PROFILE)
        shutil.copy2(PROFILE,source_profile)
        data=json.loads(manifest.read_text("utf8"))
        sums={k:v for k,v in data.get("sha256",{}).items() if not k.startswith("编辑器/")}
        for p in [source_profile,PROFILE,*EDITOR.rglob("*")]:
            if p.is_file():
                with p.open("rb") as f:sums[p.relative_to(ROOT).as_posix()]=hashlib.file_digest(f,"sha256").hexdigest()
        data["sha256"]=sums
        temp=manifest.with_suffix(".new.json")
        temp.write_text(json.dumps(data,ensure_ascii=False,indent=1),"utf8");temp.replace(manifest)
    except BaseException:
        if EDITOR.exists():EDITOR.rename(stage)
        if had_editor and (backup/"编辑器").exists():(backup/"编辑器").rename(EDITOR)
        shutil.copy2(backup/"editor-profile.json",PROFILE)
        shutil.copy2(backup/"source-editor-profile.json",source_profile)
        shutil.copy2(backup/manifest.name,manifest)
        raise
    print("更新完成，原版本和绑定配置已备份至",backup)

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source",type=Path)
    parser.add_argument("--profile",type=Path,default=PROFILE)
    parser.add_argument("--apply",action="store_true")
    args=parser.parse_args()
    update(args.source,args.profile,args.apply)
