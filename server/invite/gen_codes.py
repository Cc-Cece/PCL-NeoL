#!/usr/bin/env python3
"""Generate invite codes: writes a hashes-only codes.json for the server and
a plaintext list for the admin. The plaintext file is the ONLY place codes
exist in cleartext -- keep it private (chmod 600), never commit it.

Usage:
  python3 gen_codes.py --out-codes /tmp/codes.json \
      --out-plain ~/workspace/mc-server/launcher-invites.txt \
      --admin Ceceport --friends friend1 friend2 friend3 friend4 friend5

To rename a reserved code before handing it out (e.g. friend1 -> a real game
name), just edit the "name" field of that entry in the server's codes.json
and restart the service; the hash does not change. To revoke a code, set
"enabled": false (or delete the entry) and restart.
"""

import argparse
import hashlib
import json
import os
import secrets
import string
import sys

# 31 symbols: A-Z minus I/L/O, digits 2-9 (no 0/1). 31^6 ~= 887M combos.
ALPHABET = "".join(c for c in string.ascii_uppercase if c not in "ILO") + "23456789"


def gen_code():
    return "".join(secrets.choice(ALPHABET) for _ in range(6))


def make_entry(name, admin):
    code = gen_code()
    salt = secrets.token_hex(16)
    digest = hashlib.sha256((salt + ":" + code).encode("utf-8")).hexdigest()
    return code, {"name": name, "admin": admin, "enabled": True,
                  "salt": salt, "hash": digest}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-codes", required=True, help="hashes JSON for server")
    ap.add_argument("--out-plain", required=True, help="plaintext list (private)")
    ap.add_argument("--admin", default="Ceceport")
    ap.add_argument("--friends", nargs="*",
                    default=["friend1", "friend2", "friend3", "friend4", "friend5"])
    args = ap.parse_args()

    people = [(args.admin, True)] + [(n, False) for n in args.friends]
    entries, plain = [], []
    seen = set()
    for name, admin in people:
        code, entry = make_entry(name, admin)
        while code in seen:
            code, entry = make_entry(name, admin)
        seen.add(code)
        entries.append(entry)
        plain.append((name, admin, code))

    with open(args.out_codes, "w", encoding="utf-8") as f:
        json.dump({"codes": entries}, f, ensure_ascii=False, indent=2)
    os.chmod(args.out_codes, 0o600)

    lines = [
        "# PCL 森域长物修改版 — 邀请码明文（私密，勿入仓/勿外传）",
        "# 验证服务: POST https://relay.insar.top/invite/verify {\"code\": \"XXXXXX\"}",
        "# friend1..friend5 为预留码：发放前先把服务器 codes.json 里对应条目的",
        "# name 改成对方游戏名并重启服务（哈希不变），再把码给对方。",
        "# 作废某码：服务器 codes.json 该条目 enabled 改 false 后重启服务。",
        "",
    ]
    for name, admin, code in plain:
        lines.append(f"{name}\t{'admin' if admin else 'normal'}\t{code}")
    with open(args.out_plain, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    os.chmod(args.out_plain, 0o600)

    # Never print codes.
    print(f"generated {len(entries)} codes "
          f"(1 admin: {args.admin}, {len(args.friends)} normal: "
          f"{', '.join(args.friends)})")
    print(f"hashes -> {args.out_codes} (600)")
    print(f"plain  -> {args.out_plain} (600)")


if __name__ == "__main__":
    sys.exit(main())
