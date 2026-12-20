"""Refresh check-scripts.cmd after reviewing a change to the Windows entry points."""
import argparse
import hashlib
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = (
    "部署.ps1", "start.ps1", "启动在线编辑器.ps1", "生成MCP配置.ps1",
    "TCP平台/环境.ps1", "TCP平台/在线会话.ps1", "TCP平台/原生路径还原-CSharp/启动离线编辑器.ps1",
    "TCP平台/MCP/启动MCP.ps1", "TCP平台/MCP/安装MCP.ps1",
)
LEGACY = "工具/在线升级/升级在线版.ps1"


def item(name):
    data = (ROOT / name).read_bytes()
    data.decode("utf-8", "strict")
    if not data.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"Windows PowerShell 5.1 需要 UTF-8 BOM: {name}")
    return name + "=" + hashlib.sha256(data.replace(b"\r\n", b"\n")).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="check without modifying files")
    args = parser.parse_args()
    cmd = ROOT / "check-scripts.cmd"
    text = cmd.read_text(encoding="utf-8")
    for name, scripts in (("MSP_SCRIPTS", SCRIPTS), ("MSP_LEGACY", [LEGACY])):
        text, count = re.subn(rf'^set "{name}=.*"$', f'set "{name}={";".join(map(item, scripts))}"', text, flags=re.M)
        if count != 1:
            raise ValueError(name)
    raw = text.replace("\n", "\r\n").encode("utf-8")
    if args.check:
        if cmd.read_bytes() != raw:
            raise SystemExit("脚本内容已变化，请复核并重新生成 check-scripts.cmd")
    else:
        cmd.write_bytes(raw)


if __name__ == "__main__":
    main()
