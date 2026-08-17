"""Read-only production snapshot for probe-guard. Never opens the live file: caller passes a copy."""
import json
import sqlite3
import sys

path = sys.argv[1].replace('\\', '/')
con = sqlite3.connect(f'file:{path}?mode=ro', uri=True)
con.execute('PRAGMA query_only=ON')
q = lambda s: con.execute(s).fetchall()

out = {
    'items': q('select count(*) from items')[0][0],
    'closedIds': sorted(r[0] for r in q("select id from items where closed_at is not null and closed_at != ''")),
    'maxEditLogId': q('select coalesce(max(id),0) from edit_log')[0][0],
    'editLogSources': {r[0]: r[1] for r in q('select source, count(*) from edit_log group by source')},
}
print(json.dumps(out, ensure_ascii=False))
