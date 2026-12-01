#!/bin/bash
python3 - <<'PY'
import json,sqlite3
db='/var/lib/linuxops-web/linuxops-web.db'
c=sqlite3.connect(db)
rid='b637869eb7ae4ea48441774f7dd3d997'
j=c.execute('select json from roles where id=?',(rid,)).fetchone()[0]
role=json.loads(j)
open('/tmp/lo-role-host188.bak','w').write(j)
role['Perms']=[p for p in role['Perms'] if p!='actions.view']
c.execute('update roles set json=? where id=?',(json.dumps(role,ensure_ascii=False),rid))
c.commit(); print(role['Perms'])
PY
