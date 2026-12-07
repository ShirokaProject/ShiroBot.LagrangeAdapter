#!/usr/bin/env python3
"""Generate the QQ raw-message field index from NtProto/im/msg/OlPushService.proto."""
import hashlib
import json
from pathlib import Path
import re
import sys

root = Path(__file__).resolve().parents[1]
source = Path(sys.argv[1])
proto = (source / "im/msg/OlPushService.proto").read_bytes()
schema = {}
for name, body in re.findall(r"^message (\w+)\s*\{([^}]*)\}", proto.decode(), re.M):
    schema[name] = {number: [field, kind] for kind, field, number in re.findall(
        r"\b(?:optional|repeated|required)\s+(\w+)\s+(\w+)\s*=\s*(\d+)", body)}
if not schema.get("Msg") or not schema.get("Elem"):
    raise SystemExit("Not an NT OlPushService schema")
target = root / "src/Protocol/RawMessages"
target.mkdir(parents=True, exist_ok=True)
(target / "nt-message-schema.json").write_text(json.dumps(schema, ensure_ascii=False, separators=(",", ":")) + "\n")
(target / "NtProto.LICENSE").write_bytes((source / "LICENSE").read_bytes())
(target / "NtProto.NOTICE.md").write_text(
    "# NT message schema\n\n"
    "`nt-message-schema.json` is generated from the supplied NtProto collection, "
    "`im/msg/OlPushService.proto` (package `trpc.msg.olpush`).\n\n"
    f"Source SHA-256: `{hashlib.sha256(proto).hexdigest()}`.\n\n"
    "The source collection supplies the GNU GPL v2 license, preserved in `NtProto.LICENSE`. "
    "The generated index preserves message names, field names, numbers and types.\n\n"
    "Regenerate: `python3 scripts/generate-qq-proto-schema.py /path/to/NtProto`.\n")
print(f"Generated {len(schema)} message definitions, {sum(map(len, schema.values()))} fields.")
