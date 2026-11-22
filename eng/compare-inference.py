#!/usr/bin/env python3
"""Compare two inference snapshots written by the test suite (MAGNITUDO_INFERENCE_SNAPSHOT).
Usage: compare-inference.py baseline new. Exits 1 when a known quantity was lost."""
import sys

UNKNOWN = ("unannotated scalar", "numeric literal")


def load(path):
    rows, key = {}, None
    with open(path, encoding="utf-8") as f:
        for line in f.read().split("\n"):
            if line.startswith("### "):
                key = line[4:]
            elif line and key is not None:
                pos, kind, text, root, elem = line.split("\t")
                rows[(key, pos, kind)] = (text, root, elem)
    return rows


def known(value):
    return not value.partition("=")[2].startswith(UNKNOWN)


def main():
    base, new = load(sys.argv[1]), load(sys.argv[2])
    lost, changed = [], []
    for k, old in base.items():
        cur = new.get(k)
        if cur is None or cur[1:] != old[1:]:
            had_known = known(old[1]) or known(old[2])
            (lost if had_known else changed).append((k, old, cur))
    changed += [(k, None, v) for k, v in new.items() if k not in base]
    for title, items in (("LOST", lost), ("CHANGED/NEW", changed)):
        for (key, pos, kind), old, cur in items:
            print(f"{title}\t{key}\t{pos}\t{kind}\n  old: {old and old[1:]}\n  new: {cur and cur[1:]}")
    print(f"lost={len(lost)} changed_or_new={len(changed)}")
    return 1 if lost else 0


sys.exit(main())
