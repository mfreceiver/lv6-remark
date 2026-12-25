"""离线核对同一构建的串行与三片 Coverlet JSON。不得代替正式门禁。"""
import argparse
from collections import Counter
from copy import deepcopy
import json
from pathlib import Path

BRANCH = ('Line', 'Offset', 'EndOffset', 'Path', 'Ordinal')


def unique(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError('覆盖率 JSON 有重复键')
    return obj


def read(path):
    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def methods(tree, prefix=()):
    if not isinstance(tree, dict) or not tree:
        raise ValueError(f'覆盖率结构无效 {prefix}')
    if len(prefix) == 4:
        if (set(tree) != {'Lines', 'Branches'} or not isinstance(tree['Lines'], dict)
                or not isinstance(tree['Branches'], list)):
            raise ValueError(f'方法记录无效 {prefix}')
        yield prefix, tree
        return
    for key, value in tree.items():
        yield from methods(value, (*prefix, key))


def points(data):
    """保留方法内的全部分支，包括没有对应可见行的分支。"""
    out = {}
    for name, method in methods(data):
        for line, hits in method['Lines'].items():
            if not line.isdecimal() or str(int(line)) != line:
                raise ValueError(f'行号无效 {line}')
            out[name + (int(line),)] = hits
        for branch in method['Branches']:
            if set(branch) != {*BRANCH, 'Hits'} or any(type(branch[k]) is not int for k in BRANCH):
                raise ValueError(f'分支记录无效 {name}')
            key = name + tuple(branch[k] for k in BRANCH)
            if key in out:
                raise ValueError(f'重复分支 {key}')
            out[key] = branch['Hits']
    if not out or any(type(v) is not int or v < 0 for v in out.values()):
        raise ValueError('无有效覆盖点或命中数无效')
    return out


def combine(parts):
    merged = deepcopy(parts[0])
    expected = points(merged)
    names = {key for key, _ in methods(merged)}
    for part in parts[1:]:
        other = points(part)
        if names != {key for key, _ in methods(part)} or expected.keys() != other.keys():
            raise ValueError('分片的方法、行或分支身份不一致')
        for key, hits in other.items():
            expected[key] = max(expected[key], hits)
    for name, method in methods(merged):
        for line in method['Lines']:
            method['Lines'][line] = int(expected[name + (int(line),)] > 0)
        for b in method['Branches']:
            b['Hits'] = int(expected[name + tuple(b[k] for k in BRANCH)] > 0)
    return merged


def compare(serial, merged):
    left, right = points(serial), points(merged)
    if left.keys() != right.keys() or {k for k, _ in methods(serial)} != {k for k, _ in methods(merged)}:
        raise ValueError('串行与合并结果的方法、行或分支身份不一致')
    return [(key, int(left[key] > 0), int(right[key] > 0))
            for key in sorted(left) if bool(left[key]) != bool(right[key])]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('serial', type=Path)
    parser.add_argument('parts', nargs=3, type=Path)
    parser.add_argument('--output', type=Path, help='另存实验并集 JSON，目标必须不存在')
    args = parser.parse_args()
    merged = combine([read(path) for path in args.parts])
    delta = compare(read(args.serial), merged)
    counts = Counter(len(key) for key in points(merged))
    print(f'方法内行位置 {counts[5]}，分支 {counts[9]}，命中状态不同 {len(delta)}')
    for key, before, after in delta:
        print(f'{before} → {after} {key}')
    if args.output:
        with args.output.open('x', encoding='utf-8') as f:
            json.dump(merged, f, ensure_ascii=False)
    return int(bool(delta))


if __name__ == '__main__':
    raise SystemExit(main())
