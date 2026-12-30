import json


class HostError(Exception):
    def __init__(self, error):
        self.code = error["code"]
        self.message = error["message"]
        self.retryable = error.get("retryable", False)
        super().__init__(f"{self.code}: {self.message}")


def pack(meta, body=b""):
    header = json.dumps(meta, allow_nan=False, separators=(",", ":")).encode()
    if len(header) > 1048576:
        raise ValueError("Metadata exceeds 1 MiB. Send binary data in body.")
    return b"\1\0\0\0" + len(header).to_bytes(4, "little") + header + body


def unpack(frame):
    end = 8 + int.from_bytes(frame[4:8], "little")
    if frame[:4] != b"\1\0\0\0" or end > len(frame):
        raise ValueError('Select "wire": "json" in terrascale.app.json')
    return json.loads(frame[8:end]), frame[end:]


def call(service, meta, body, binary):
    from _bridge import invoke

    frame = pack({k: v for k, v in meta.items() if v is not None}, body)
    answer, data = unpack(invoke(service, frame))
    if not answer["ok"]:
        raise HostError(answer["error"])
    result = answer.get("result")
    return (result, data) if binary else result
