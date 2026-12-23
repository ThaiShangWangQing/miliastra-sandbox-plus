"""Extract the numeric built-in node dispatch table from the matching WPF payload archive.

Run with the path to 配置载荷.zip as the argument. Only numeric dispatch IDs and
generic option ordinals are emitted. The pin descriptors live in node_defs.json.
"""
from pathlib import Path
import argparse
import hashlib
import json
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'TCP平台'))
from archive import fields, only, values


def num(buf, key):
    return next(iter(values(buf, key)), 0)


def extract(data, index):
    generic = {}
    for field in (102, 103):
        for pin in values(data, field):
            desc = only(pin, 4)
            if num(desc, 1) == 10000:
                generic[only(pin, 3)] = values(only(desc, 103), 1)
    for rule in values(data, 4):
        key = only(rule, 1)
        family, node = num(key, 2), num(key, 5)
        if key.hex() not in index[str(node)]["nativeKeys"]:
            raise ValueError(f"Node table mismatch {family}/{node}")

        def target(header):
            if (num(header, 1), num(header, 2), num(header, 3), num(header, 4)) != (10001, family, 22000, 0):
                raise ValueError(f"Unexpected base key {family}/{node}")
            return num(header, 5)

        base = target(only(rule, 2)) if values(rule, 2) else None
        choices = []
        for variant in values(rule, 3):
            # A nested dictionary key/value discriminant, a format-specific
            # instruction or a missing base key cannot be selected by a scalar.
            ports = values(variant, 2)
            if not values(variant, 1) or any(values(port, 3) for port in ports):
                continue
            selected = {only(port, 1): num(port, 2) for port in ports}
            if not generic or set(selected) != set(generic):
                continue
            if not all(0 <= selected[port] < len(options) for port, options in generic.items()):
                continue
            choices.append([target(only(variant, 1)), *(selected[port] for port in generic)])
        if len({tuple(row[1:]) for row in choices}) != len(choices):
            raise ValueError(f"Ambiguous choice {family}/{node}")
        yield f"{family}/{node}", {"base": base, "dynamic": not values(rule, 2) and not values(rule, 3),
                                  "choices": choices}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('--output', type=Path, default=ROOT / 'TCP平台/原生路径还原-CSharp/NodeBindings73.json')
    args = parser.parse_args()
    file = ROOT / '数据/编辑器补充/node_defs.json'
    index = json.loads(file.read_bytes())
    bindings = {}
    with zipfile.ZipFile(args.archive) as z:
        for name in sorted(z.namelist()):
            if '/Node/' not in name or name.endswith('/'):
                continue
            data = z.read(name)
            for key, record in extract(data, index):
                node = index[key.split('/')[1]]
                stored = [[k, w, v if w == 0 else v.hex()] for k, w, v in fields(data) if k != 4]
                if key in bindings or stored != node['fields'][4:]:
                    raise ValueError(f"Duplicate or stale node {key}")
                bindings[key] = record
    if len(bindings) != sum(len(node['nativeKeys']) for node in index.values()):
        raise ValueError("Incomplete bindings")
    encoded = [json.dumps({k: bindings[k]}, separators=(',', ':'))[1:-1] for k in sorted(bindings)]
    data = ('{\n' + ',\n'.join(encoded) + '\n}\n').encode()
    args.output.write_bytes(data)
    print(len(bindings), sum(len(r['choices']) for r in bindings.values()), hashlib.sha256(data).hexdigest())


if __name__ == '__main__':
    main()
