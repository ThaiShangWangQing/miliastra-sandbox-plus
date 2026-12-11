"""Rebuild the bundled text-only Lua 5.3.5 compiler using x64 MinGW GCC."""
import hashlib
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile

here = Path(__file__).resolve().parent
archive = here / "lua-5.3.5.tar.gz"
if hashlib.sha256(archive.read_bytes()).hexdigest() != "0c2eed3f960446e1a3e4b9a1ca2f3ff893b6ce41942cf54d5dd59ab4b3b058ac":
    raise ValueError("Unexpected upstream source archive")
with tempfile.TemporaryDirectory() as folder:
    with tarfile.open(archive) as tar:
        tar.extractall(folder, filter="data")
    src = Path("lua-5.3.5/src")
    shutil.copyfile(here / "check.c", Path(folder) / "check.c")
    core = "lapi lcode lctype ldebug ldo ldump lfunc lgc llex lmem lobject lopcodes lparser lstate lstring ltable ltm lundump lvm lzio lauxlib"
    subprocess.run(["gcc", "-m64", "-O2", "-shared", "-static-libgcc", "-Wl,--no-insert-timestamp",
                    "-s", "-I", src, "check.c", *(src / (name + ".c") for name in core.split()),
                    "-o", "BeyondLuaSyntax.dll"], cwd=folder, check=True)
    shutil.copyfile(Path(folder) / "BeyondLuaSyntax.dll", here / "BeyondLuaSyntax.dll")
