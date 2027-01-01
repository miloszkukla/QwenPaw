"""Optional independent check of the C# test fixtures against the upstream Python source."""

import argparse
import gzip
import hashlib
import importlib.util
import json
from pathlib import Path
import sys


CASES = Path(__file__).resolve().parent
UPSTREAM = CASES.parents[4] / "src/qwenpaw"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def verify(path, expected):
    digest = hashlib.sha256(path.read_bytes().replace(b"\r\n", b"\n")).hexdigest()
    require(digest == expected, f"Unexpected upstream file: {path}")


def lines(name):
    with gzip.open(CASES / (name + ".gz"), "rt", encoding="utf-8") as source:
        for record in source:
            yield json.loads(record)


def check_tokens():
    from tokenizers import Tokenizer

    path = UPSTREAM / "tokenizer/tokenizer.json"
    verify(path, "c0382117ea329cdf097041132f6d735924b697924d6f6fc3945713e96ce87539")
    tokenizer = Tokenizer.from_file(str(path))
    with gzip.open(CASES / "tokens.json.gz", "rt", encoding="utf-8") as source:
        data = json.load(source)
    require(len(data) == 4746, "Unexpected tokenizer corpus size")
    for n, (text, expected) in enumerate(data.items(), 1):
        require(len(tokenizer.encode(text).ids) == expected, f"Tokenizer mismatch at {n}")
    print("Validated 4,746 examples with the original tokenizer.")


def check_tiers(model):
    index = model.EvictionIndex("sample", "personal")
    snapshots = lines("tiers.jsonl")
    count = rows = batches = 0
    for batches, (take, batch) in enumerate(lines("batches.jsonl"), 1):
        rows += len(batch)
        leaves = [model.Leaf(seq, text) for seq, text in batch if text]
        index.add_eviction(leaves, seq_lo=batch[0][0], seq_hi=batch[-1][0])
        if take:
            count += 1
            state = json.loads(json.dumps(index.to_dict()["tiers"]))
            require(state == next(snapshots, None), f"Eviction mismatch at {batches}")
            index = model.EvictionIndex.from_dict(index.to_dict())
    require((batches, count, rows, len(index._tiers)) == (12001, 460, 47652, 5), "Unexpected tier corpus size")
    require(next(snapshots, None) is None, "Extra tier snapshots")
    print("Validated 460 eviction checkpoints with the original index.")


def check_views(model):
    def label(line):
        return line.split("⟦ ", 1)[1][:-2].replace(" - ", " – ")

    count = 0
    for count, (head, tail, detailed, folded) in enumerate(lines("views.jsonl"), 1):
        index = model.EvictionIndex("sample", "personal")
        index._tiers = [[model.Block(1, 11, [model.Line(1, 11, head, tail)])]]
        require(label(index._expanded_tier_lines(headline_limit=400)[-1]) == detailed,
                f"Expanded label mismatch at {count}")
        require(label(index._endpoint_tier_lines()[-1]) == folded, f"Folded label mismatch at {count}")
    require(count == 1440, "Unexpected display corpus size")
    print("Validated 1,440 headline pairs with the original directory renderer.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tokens", action="store_true", help="Also audit the tokenizer using tokenizers 0.22.2")
    args = parser.parse_args()
    origin = UPSTREAM / "agents/context/scroll/eviction_index.py"
    verify(origin, "716e26d24e5bd6ac6209bb9abf44b3d666f883f5090f5cec8c01337fd6b6d997")
    spec = importlib.util.spec_from_file_location("reference", origin)
    model = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = model
    spec.loader.exec_module(model)
    check_tiers(model)
    check_views(model)
    if args.tokens:
        check_tokens()


if __name__ == "__main__":
    main()
