"""Build the 7.3 offline 1022 catalog and the associated official-object and model indexes.

Use a matching ExcelBinOutput and TextMap snapshot. The second argument is the
unmodified Resource/Json/Beyond/Official/OfficialPrefab directory of the WPF editor.
No game directory or player archive is ever written. Optional --image-index uses
the PNG key list from the local WPF build to reject unmatched visible icons.
"""
from pathlib import Path
from collections import defaultdict
import argparse
import json
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from archive import fields, values

KIND = {"Gadget": 1402, "Monster": 1405, "Avatar": 1404, "Player": 1403, "Level": 1401}


def varint(value):
    if not 0 <= value < 1 << 64:
        raise ValueError("unsigned protobuf value out of range")
    out = bytearray()
    while value >= 128:
        out.append(128 | (value & 127))
        value >>= 7
    return bytes(out + bytes([value]))


def num(field, value):
    return varint(field * 8) + varint(value)


def blob(field, value):
    if isinstance(value, str):
        value = value.encode("utf8")
    return varint(field * 8 + 2) + varint(len(value)) + value


def scalar(body, field):
    return next((v for k, w, v in fields(body) if k == field and w == 0), 0)


def child(body, field):
    return next(iter(values(body, field)), b"")


def keyed(rows, key):
    output = {}
    for row in rows:
        identifier = row[key]
        if identifier in output:
            raise ValueError(f"duplicate {key}={identifier}")
        output[identifier] = row
    return output


def load_table(root, name):
    return json.loads((root / "ExcelBinOutput" / (name + "ExcelConfigData.json")).read_bytes())


def load_text(root):
    texts = json.loads((root / "TextMap" / "TextMapCHS.json").read_bytes())
    medium = root / "TextMap" / "TextMap_MediumCHS.json"
    if medium.exists():
        for k, text in json.loads(medium.read_bytes()).items():
            texts.setdefault(k, text)
    return texts


def build(base, texts=None, images=None):
    texts = load_text(base) if texts is None else texts

    def rows(table):
        return load_table(base, table)

    def label(row, field):
        return texts.get(str(row.get(field)), "")

    catalog = bytearray()
    # Native payload fields remain f2/f4/f6/f7/f9/f10. Only release table keys changed.
    for row in rows("BeyondEffect"):
        name = label(row, "LEMCMECBMGO")
        icon = row["HEHBNDJCHHN"]
        if not name or images is not None and icon + ".png" not in images:
            raise ValueError(f"unverified effect {row['id']}")
        entry = blob(1, name) + num(2, row["id"])
        if row.get("OEKANGFLEHI"):
            entry += num(3, 1)
        duration = row.get("duration", 0)
        if duration:
            ms = round(duration * 1000) if duration >= 0 else (1 << 64) - 1
            entry += num(4, ms)
        catalog += blob(2, entry + blob(5, icon))
    audio = bytearray()
    for field, table, key in [(1, "BeyondAudioSFX", "EDHEEJECKKO"), (2, "BeyondAudioSFXCategory", "KAAMGDEOIEK"),
                              (3, "BeyondAudioMusicLib", "bgmID"), (4, "BeyondAudioMusicCategory", "KAAMGDEOIEK")]:
        for row in rows(table):
            entry = num(1, row[key]) + blob(2, label(row, "nameTextMapHash"))
            if field in (1, 3):
                ms = row.get("DMCBDLHPNDP", 0)
                if ms:
                    entry += bytes([29]) + struct.pack("<f", ms / 1000)
                if row.get("EGBIOKCNHAE"):
                    entry += num(4, row["EGBIOKCNHAE"])
            audio += blob(field, entry)
    catalog += blob(4, audio)
    manuals = bytearray()
    for row in rows("BeyondInstructionManual"):
        entry = num(1, row["NGDDHPOKACM"]) + blob(2, row["DOIFIGNGHIE"]) + blob(3, row["BCABMJMFCGA"])
        manuals += blob(1, entry)
    catalog += blob(6, manuals)
    for row in rows("BeyondRetTextMap"):
        entry = num(1, row["id"])
        text = label(row, "descriptionTextMapHash")
        if text:
            entry += blob(2, text)
        if row.get("level"):
            entry += num(3, row["level"])
        catalog += blob(7, entry)
    # These two numeric keys are the existing wire bindings. The value arrays
    # are read by name from this build. Do not infer additional IDs by position.
    keys = {"BEYOND_MAX_NEXT_PIN_NODE_CNT": 2518, "BEYOND_SIGNAL_PARAM_COUNT_LIMIT": 7103}
    limits = bytearray()
    bound = set()
    for row in rows("ConstValue"):
        name = row["name"].removeprefix("CONST_VALUE_")
        if name in keys:
            entry = blob(1, name) + num(2, keys[name])
            limits += blob(1, entry + b"".join(blob(3, v) for v in row["value"]))
            bound.add(name)
    if bound != set(keys):
        raise ValueError("missing editor constant")
    catalog += blob(9, limits)
    for row in rows("BeyondIcon"):
        catalog += blob(10, num(1, row["HJFNNCNJOMD"]) + blob(2, row.get("OADANNPHEFJ", "") + row["MGFKHGIIJKE"]))
    return bytes(catalog)


def build_objects(base, texts, path, images=None):
    entities = keyed(load_table(base, "BeyondOfficialEntity"), "id")
    appearances = keyed(load_table(base, "BeyondNpcPrefabAppearance"), "DLGDNENOGCG")
    gadgets = {}
    for row in load_table(base, "BeyondGadgetList"):
        if row.get("MGLANOPDGAI") != "OFFICIAL" or "CNEBMBBHEHL" not in row:
            continue
        k = row["CNEBMBBHEHL"]
        if k in gadgets and (gadgets[k].get("icon") != row.get("icon") or
                             texts.get(str(gadgets[k].get("nameTextMapHash"))) != texts.get(str(row.get("nameTextMapHash")))):
            raise ValueError(f"conflicting gadget alias {k}")
        gadgets[k] = row
    groups = defaultdict(list)
    for k, row in appearances.items():
        groups[row["CFIHPGIEOBE"]].append(k)
    primary = {}
    for group, ids in groups.items():
        main, = [i for i in ids if i in gadgets]
        if appearances[main]["sortOrder"] != 1:
            raise ValueError(f"unrecognized NPC group {group}")
        primary[group] = main
    body_by_id = {}
    decode = bytes(i ^ 0xe5 for i in range(256))
    for file in path.glob("*.mihoyobin"):
        body = file.read_bytes().translate(decode)
        k = scalar(body, 1)
        if not k or k in body_by_id:
            raise ValueError(f"invalid or duplicated WPF object in {file.name}")
        body_by_id[k] = body
    if not entities or body_by_id.keys() != entities.keys() or not appearances.keys() <= entities.keys():
        raise ValueError("WPF and Excel object IDs do not agree")
    library, models, evidence = bytearray(), [], []
    for k, body in sorted(body_by_id.items()):
        entity = entities[k]
        data = child(body, 2)
        kind = scalar(data, 1)
        model = entity.get("OGNGONIHOIP", 0)
        if KIND[entity["entityType"]] != kind:
            raise ValueError(f"WPF and Excel types differ at {k}")
        if kind in (1402, 1405):
            actual = scalar(child(child(data, 22 if kind == 1402 else 25), 1), 1)
            if not model or actual != model:
                raise ValueError(f"WPF and Excel model IDs differ at {k}")
        entity_name = texts.get(str(entity.get("nameTextMapHash")), "")
        appearance = appearances.get(k, {})
        outfit = texts.get(str(appearance.get("PGGPCBGFBCG")), "")
        group = appearance.get("CFIHPGIEOBE")
        icon_id = primary[group] if group is not None else k
        gadget = gadgets.get(icon_id, {})
        name = texts.get(str(gadgets.get(k, {}).get("nameTextMapHash")), "")
        label_source = "BeyondGadgetList" if name else ("BeyondNpcPrefabAppearance" if outfit else "BeyondOfficialEntity")
        name = name or outfit or entity_name
        icon = gadget.get("icon", "")
        if icon.endswith("/"):
            icon = ""
        if not name or images is not None and icon and icon + ".png" not in images:
            raise ValueError(f"unverified name or icon at {k}")
        if group is not None and (not outfit or not icon):
            raise ValueError(f"unverified NPC appearance {k}")
        entry = blob(1, body) + blob(2, name)
        if icon:
            entry += blob(3, icon)
        library += blob(1, entry)
        models.append(f"{k}\t{kind}\t{model}\t{icon}\n")
        evidence.append(dict(id=k, kind=kind, model=model, name=name, labelSource=label_source,
                             entityName=entity_name, outfit=outfit, group=group, icon=icon,
                             iconId=icon_id if icon else None,
                             iconSource="group" if k != icon_id else ("direct" if icon else "absent")))
    return bytes(library), "".join(models).encode("utf-8"), evidence


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base", type=Path)
    parser.add_argument("official", nargs="?", type=Path)
    parser.add_argument("--output", type=Path, default=Path(__file__).resolve().parent)
    parser.add_argument("--image-index", type=Path)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    images = set(json.loads(args.image_index.read_bytes())) if args.image_index else None
    texts = load_text(args.base)
    outputs = {"BaseCatalog.pb": build(args.base, texts, images)}
    if args.official:
        library, models, evidence = build_objects(args.base, texts, args.official, images)
        outputs.update({"OfficialObjects.pb": library, "EntityCatalog.tsv": models})
        if args.report:
            args.report.write_bytes(json.dumps(evidence, ensure_ascii=False, indent=1).encode("utf-8"))
    args.output.mkdir(exist_ok=True, parents=True)
    for name, data in outputs.items():
        dest = args.output / name
        dest.write_bytes(data)
        print(name, len(data))


if __name__ == "__main__":
    main()
