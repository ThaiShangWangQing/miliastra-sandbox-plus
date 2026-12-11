"""Build the offline catalog from game ExcelBinOutput and Chinese TextMap exports."""
from pathlib import Path
import json
import struct
import sys

def varint(n):
    out = bytearray()
    while n >= 128:
        out.append((n & 127) | 128)
        n >>= 7
    out.append(n)
    return bytes(out)

def num(field, value):
    return varint(field * 8) + varint(value)

def blob(field, value):
    if isinstance(value, str):
        value = value.encode("utf-8")
    return varint(field * 8 + 2) + varint(len(value)) + value

def build(base):
    texts = json.loads((base / "TextMap/TextMapCHS.json").read_bytes())
    def rows(name):
        return json.loads((base / "ExcelBinOutput" / (name + "ExcelConfigData.json")).read_bytes())
    def label(row, field):
        return texts.get(str(row.get(field)), "")
    catalog = bytearray()
    for row in rows("BeyondEffect"):
        entry = blob(1, label(row,"CIPGOHKCFJI")) + num(2,row["id"])
        if row.get("LGFKGAGCICB"):
            entry += num(3,1)
        duration = row.get("duration",0)
        if duration:
            ms = round(duration * 1000) if duration >= 0 else (1 << 64) - 1
            entry += num(4,ms)
        catalog += blob(2,entry + blob(5,row.get("AJCIFHALKBE","")))
    audio = bytearray()
    for field, table, key in [(1,"BeyondAudioSFX","COPDHKPMDJA"),(2,"BeyondAudioSFXCategory","DIABCOBDBDG"),
                              (3,"BeyondAudioMusicLib","bgmID"),(4,"BeyondAudioMusicCategory","DIABCOBDBDG")]:
        for row in rows(table):
            entry = num(1,row[key]) + blob(2,label(row,"nameTextMapHash"))
            if field in (1,3):
                ms = row.get("HPGKOJFBLFL",0)
                if ms:
                    entry += bytes([29]) + struct.pack("<f",ms / 1000)
                if row.get("ICOCOGJFMJB"):
                    entry += num(4,row["ICOCOGJFMJB"])
            audio += blob(field,entry)
    catalog += blob(4,audio)
    manuals = bytearray()
    for row in rows("BeyondInstructionManual"):
        entry = num(1,row["KJPJCLCKOJM"]) + blob(2,row["JDIMMIGJKKI"]) + blob(3,row["HLFLBOOPGCP"])
        manuals += blob(1,entry)
    catalog += blob(6,manuals)
    for row in rows("BeyondRetTextMap"):
        entry=num(1,row["id"])
        text=label(row,"descriptionTextMapHash")
        if text:
            entry+=blob(2,text)
        if row.get("level"):
            entry+=num(3,row["level"])
        catalog+=blob(7,entry)
    enums = {"BEYOND_MAX_NEXT_PIN_NODE_CNT":2518,"BEYOND_SIGNAL_PARAM_COUNT_LIMIT":7103}
    limits = bytearray()
    for row in rows("ConstValue"):
        name = row["name"].removeprefix("CONST_VALUE_")
        if name in enums:
            entry = blob(1,name) + num(2,enums[name])
            limits += blob(1,entry + b"".join(blob(3,v) for v in row["CBOMLBFIPJM"]))
    catalog += blob(9,limits)
    for row in rows("BeyondIcon"):
        catalog += blob(10,num(1,row["LDOLPOHEEKA"]) + blob(2,row.get("IHFCFIDKOIM","") + row["JIBHPGDNBLJ"]))
    return catalog

if __name__ == "__main__":
    base = Path(sys.argv[1])
    Path(__file__).with_name("BaseCatalog.pb").write_bytes(build(base))
    if len(sys.argv)>2:
        texts=json.loads((base/"TextMap/TextMapCHS.json").read_bytes())
        gadgets=json.loads((base/"ExcelBinOutput/BeyondGadgetListExcelConfigData.json").read_bytes())
        names={r["PCBOCFODKAN"]:r for r in gadgets if r.get("EEKFPMOGBPN")=="OFFICIAL" and "PCBOCFODKAN" in r}
        library=bytearray()
        for file in sorted(Path(sys.argv[2]).glob("*.mihoyobin")):
            runtime=file.read_bytes().translate(bytes(i^0xe5 for i in range(256)))
            if runtime[0]!=8:
                raise ValueError(f"Missing official prefab ID in {file.name}")
            resource_id=0
            for i,octet in enumerate(runtime[1:11]):
                resource_id|=(octet&127)<<(7*i)
                if octet<128:
                    break
            entry=blob(1,runtime)
            row=names.get(resource_id,{})
            name=texts.get(str(row.get("nameTextMapHash")),"")
            if name:
                entry+=blob(2,name)
            if row.get("icon"):
                entry+=blob(3,row["icon"])
            library+=blob(1,entry)
        if not library:
            raise ValueError("OfficialPrefab directory is empty")
        Path(__file__).with_name("OfficialObjects.pb").write_bytes(library)
