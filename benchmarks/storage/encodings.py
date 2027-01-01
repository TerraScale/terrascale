import json
import sqlite3
import sys
from compression import zstd
from pathlib import Path

import msgpack


def measure(path):
    with sqlite3.connect(path.resolve().as_uri() + "?mode=ro") as db:
        rows = [row[0] for row in db.execute(
            "SELECT CAST(payload AS BLOB) FROM _ts_oplog WHERE kind='doc_insert' ORDER BY seq LIMIT 12000"
        )]
    if len(rows) != 12000 or any(not row.startswith(b"{") for row in rows):
        raise ValueError("Expected the uncompressed benchmark database")
    dictionary = zstd.train_dict(rows[:1000], 16384)
    samples = rows[1000:]
    options = {zstd.CompressionParameter.compression_level: 1, zstd.CompressionParameter.checksum_flag: 1}

    def encode(data, shared=None):
        frame = zstd.compress(data, options=options, zstd_dict=shared)
        if zstd.decompress(frame, zstd_dict=shared) != data:
            raise ValueError("Frame mismatch")
        return len(frame) + 8

    binary = 0
    for data in samples:
        obj = json.loads(data)
        packed = msgpack.packb(obj, use_bin_type=True)
        if msgpack.unpackb(packed, raw=False) != obj:
            raise ValueError("Binary round trip changed the document")
        binary += len(packed)
    return dict(count=len(samples), json=sum(map(len, samples)), messagePack=binary,
                individual=sum(map(encode, samples)),
                dictionary=len(dictionary.dict_content) + sum(encode(row, dictionary) for row in samples),
                groupsOf100=sum(encode(b"\n".join(samples[i:i + 100])) for i in range(0, len(samples), 100)))


print(json.dumps({Path(name).stem: measure(Path(name)) for name in sys.argv[1:]}, indent=2))
