"""M4 多端 P2 的独立只读参考检查器。

示例：
python docs/验收记录/多端P2-参考对拍.py \
  --result docs/验收记录/多端P2-副本库对拍.json \
  --office-db work/M4/office3.db --home-db work/M4/home3.db
"""

from __future__ import annotations

import argparse
import json
import sqlite3
from pathlib import Path


def scalar(database: Path, sql: str, args: tuple[object, ...] = ()) -> object:
    with sqlite3.connect(database) as connection:
        return connection.execute(sql, args).fetchone()[0]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--result", type=Path, required=True)
    parser.add_argument("--office-db", type=Path, required=True)
    parser.add_argument("--home-db", type=Path, required=True)
    args = parser.parse_args()

    evidence = json.loads(args.result.read_text(encoding="utf-8"))
    observed = evidence["observed"]
    shared_item_id = "task-1782208662741-lvde8"

    checks = {
        "lww_office": observed["office_lww_priority"] == "督办",
        "lww_home": observed["home_lww_priority"] == "督办",
        "timeline_union_office": observed["timeline_union_office"] == 2,
        "timeline_union_home": observed["timeline_union_home"] == 2,
        "office_task_union": observed["office_task_on_home"],
        "home_task_union": observed["home_task_on_office"],
        "enriched_c2c": observed["enriched_next_action_on_office"] == "复查钢筋",
        "phone_to_secondary": observed["phone_item_on_home"],
        "tombstone_office": observed["progress_tombstone_applied_office"],
        "tombstone_home": observed["progress_tombstone_applied_home"],
        "cursor_office": observed["cursor_office_home"] > 0,
        "cursor_home": observed["cursor_home_office"] > 0,
        "audit_source": observed["win_c2c_audit_count"] > 0,
        "audit_conflict": observed["conflict_audit_count"] > 0,
        "idempotent": observed["idempotent_peer_skipped"],
        "relay_whitelist": set(observed["relay_payload_keys"])
        == {"text", "item_type", "due_at", "remind_at"},
        "db_crosscheck": scalar(
            args.office_db,
            "SELECT priority FROM items WHERE id=?",
            (shared_item_id,),
        )
        == scalar(
            args.home_db,
            "SELECT priority FROM items WHERE id=?",
            (shared_item_id,),
        ),
    }
    failed = [name for name, passed in checks.items() if not passed]
    print(json.dumps({"checks": checks, "passed": not failed, "failed": failed},
                     ensure_ascii=False, indent=2))
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
