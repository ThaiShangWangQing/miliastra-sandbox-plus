"""Copy an installed editor from the publisher's per-file list, including verified local originals."""
import hashlib
import json
from pathlib import Path
import shutil


def copy_listed_editor(source, target):
    source = Path(source).resolve()
    manifest = source.parent.parent / "beyond_pkg_version"
    prefix = "BeyondAssets/BeyondAssistEditor/"
    if not manifest.is_file() or source.name != "BeyondAssistEditor" or source.parent.name != "BeyondAssets":
        return False
    backups = [p for p in source.glob("_旧宿主备份_*") if p.is_dir() and p.resolve().parent == source]
    count = 0
    with manifest.open(encoding="utf-8-sig") as stream:
        for line in stream:
            if not line.strip():
                continue
            row = json.loads(line)
            if not row["remoteName"].startswith(prefix):
                continue
            rel = Path(row["remoteName"][len(prefix):])
            if not rel.parts or rel.anchor or ".." in rel.parts or ":" in str(rel):
                raise ValueError("编辑器清单路径无效")
            original = source / rel
            candidates = [original, original.with_name(original.stem + "_real" + original.suffix)]
            candidates.extend(original.with_name(original.name + suffix)
                              for suffix in (".before-hook", ".orig", ".orig.current"))
            candidates.extend(p / rel for p in backups)
            destination = target / rel
            for path in candidates:
                if not path.is_file() or not path.resolve().is_relative_to(source):
                    continue
                if path.stat().st_size != int(row["fileSize"]):
                    continue
                data = path.read_bytes()
                if hashlib.md5(data).hexdigest() != row["md5"].lower():
                    continue
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(data)
                count += 1
                break
            else:
                raise ValueError("安装目录缺少与官方清单匹配的文件 " + str(rel))
    if not count:
        raise ValueError("清单内没有编辑器文件")
    return True
