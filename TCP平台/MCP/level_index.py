"""Index only the active GIL in each numeric level folder, excluding backups."""
import json
from pathlib import Path


def index_levels(root=None):
    from archive import fields
    root=Path(root) if root else Path.home()/"AppData/LocalLow/miHoYo/原神/BeyondLocal"
    accounts=[]
    if root.is_dir():
        for account in sorted(root.iterdir()):
            saves=account/"Beyond_Local_Save_Level"
            if not account.name.isascii() or not account.name.isdigit() or not saves.is_dir():continue
            levels=[]
            for folder in sorted(saves.iterdir()):
                file=folder/(folder.name+".gil")
                if not folder.name.isascii() or not folder.name.isdigit() or not file.is_file():continue
                entry={"levelId":folder.name,"levelPath":str(file),"name":folder.name}
                try:
                    with file.open("rb") as stream:
                        header=stream.read(20)
                        if len(header)!=20 or int.from_bytes(header[16:20],"big")!=file.stat().st_size-24:
                            raise ValueError("GIL 长度无效")
                        # Title precedes the resource tables in the original GIL layout.
                        for field,wire,value in fields(stream.read(65536)):
                            if field==2 and wire==2:
                                entry["name"]=value.decode("utf8") or folder.name
                                break
                            if field>2:break
                except (OSError,ValueError) as exc:entry["indexWarning"]=str(exc)
                levels.append(entry)
            accounts.append({"uid":account.name,"saveRoot":str(saves),"levels":levels})
    return {"root":str(root),"accounts":accounts}


if __name__=="__main__":
    import sys
    sys.path.insert(0,str(Path(__file__).resolve().parent.parent))
    print(json.dumps(index_levels(),ensure_ascii=True))
