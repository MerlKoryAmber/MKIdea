#!/bin/bash
python3 - <<'PY'
import sqlite3
db='/var/lib/linuxops-web/linuxops-web.db'
c=sqlite3.connect(db)
rid='b637869eb7ae4ea48441774f7dd3d997'
j=open('/tmp/lo-role-host188.bak').read()
c.execute('update roles set json=? where id=?',(j,rid)); c.commit(); print('restored')
PY
