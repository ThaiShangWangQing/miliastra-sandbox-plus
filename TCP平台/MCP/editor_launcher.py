"""One-shot Windows launcher for the offline editor only."""
import ctypes
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from editor_host import Failure, digest, launch_owned

def main(directory):
    args=json.loads((directory/"request.json").read_text("utf8"))
    lock_name="Local\\BeyondOfflineMCP.Open."+digest(str(Path(args["levelPath"]).resolve()).casefold().encode("utf8"))
    kernel=ctypes.WinDLL("kernel32",use_last_error=True)
    kernel.CreateMutexW.argtypes=[ctypes.c_void_p,ctypes.c_int,ctypes.c_wchar_p]
    kernel.CreateMutexW.restype=ctypes.c_void_p
    kernel.WaitForSingleObject.argtypes=[ctypes.c_void_p,ctypes.c_uint32]
    kernel.ReleaseMutex.argtypes=kernel.CloseHandle.argtypes=[ctypes.c_void_p]
    mutex=kernel.CreateMutexW(None,False,lock_name)
    try:
        if not mutex or kernel.WaitForSingleObject(mutex,90000) not in (0,128): raise RuntimeError("等待关卡启动锁失败")
        try:result={"session":launch_owned(args)}
        finally:kernel.ReleaseMutex(mutex)
    except Failure as exc:result={"error":str(exc),"code":exc.code}
    except Exception as exc:result={"error":str(exc)}
    finally:
        if mutex:kernel.CloseHandle(mutex)
    temp=directory/"result.tmp"
    temp.write_text(json.dumps(result,ensure_ascii=False),"utf8")
    temp.replace(directory/"result.json")

if __name__=="__main__":main(Path(sys.argv[1]))
