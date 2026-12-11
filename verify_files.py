"""Check the shipped files after copying the offline editor to another computer."""
import hashlib
import json
from pathlib import Path

root=Path(__file__).resolve().parent
manifest=json.loads((root/"文件清单.json").read_text("utf8"))
errors=0
for name,expected in manifest["sha256"].items():
    path=root/name
    try:
        with path.open("rb") as f:
            actual=hashlib.file_digest(f,"sha256").hexdigest()
    except OSError:
        actual=None
    if actual!=expected:
        print("缺失或内容已变化",name)
        errors+=1
print(f"已核对 {len(manifest['sha256'])} 个文件，差异 {errors} 个。")
raise SystemExit(int(bool(errors)))
