"""List edit_log rows newer than a baseline id, with their source. Read-only, on a copy."""
import json
import sqlite3
import sys

path = sys.argv[1].replace('\\', '/')
since = int(sys.argv[2])
con = sqlite3.connect(f'file:{path}?mode=ro', uri=True)
con.execute('PRAGMA query_only=ON')
rows = con.execute(
    'select id, at, source, tbl, item_id, field, op, result from edit_log where id > ? order by id',
    (since,)).fetchall()
print(json.dumps([
    {'id': r[0], 'at': r[1], 'source': r[2], 'tbl': r[3], 'itemId': r[4],
     'field': r[5], 'op': r[6], 'result': r[7]}
    for r in rows], ensure_ascii=False))
