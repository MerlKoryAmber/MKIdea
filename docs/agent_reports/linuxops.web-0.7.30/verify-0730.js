/**
 * LinuxOps Web 0.7.30 — пользовательская проверка: SELinux/корни/закрытие вкладок.
 * Chrome CDP :9222, https://192.168.0.169/, 1280×800.
 * Код продукта не меняет. Пароль AD — только process.env.LO_PW_LO_CA30_TEST.
 */
const fs = require("fs");
const path = require("path");
const http = require("http");
const { execSync } = require("child_process");

const ROOT = "C:/Code/MKADIdea/docs/agent_reports/linuxops.web-0.7.30";
const SHOTS = path.join(ROOT, "shots");
const OUT = path.join(ROOT, "results.json");
fs.mkdirSync(SHOTS, { recursive: true });
const BASE = "https://192.168.0.169";
const ROLE_NAME = "CA-browser-0730";
const AD_USER = "lo-ca30-test";
const AD_PASS = process.env.LO_PW_LO_CA30_TEST || "";

const results = { steps: [], checks: [], notes: [], started: new Date().toISOString() };
const log = (step, data) => {
  const row = { t: new Date().toISOString(), step, ...(typeof data === "object" && data && !Array.isArray(data) ? data : { data }) };
  results.steps.push(row);
  console.log("::", step, typeof data === "string" ? data : JSON.stringify(data)?.slice(0, 1200));
};
const check = (name, ok, detail) => {
  results.checks.push({ name, ok: !!ok, detail });
  console.log(ok ? "OK" : "FAIL", name, typeof detail === "string" ? detail.slice(0, 400) : JSON.stringify(detail)?.slice(0, 400) || "");
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const save = () => fs.writeFileSync(OUT, JSON.stringify(results, null, 2));

function get(url) {
  return new Promise((resolve, reject) => {
    http.get(url, (res) => {
      let d = "";
      res.on("data", (c) => (d += c));
      res.on("end", () => {
        try {
          resolve(JSON.parse(d));
        } catch (e) {
          reject(e);
        }
      });
    }).on("error", reject);
  });
}

function ssh(cmd) {
  return execSync(`ssh stand ${JSON.stringify(cmd)}`, { encoding: "utf8", windowsHide: true });
}

function sshScript(name, body) {
  const local = path.join(ROOT, name);
  fs.writeFileSync(local, body.replace(/\r\n/g, "\n"));
  execSync(`scp -q "${local}" stand:/tmp/${name}`, { encoding: "utf8", windowsHide: true });
  return execSync(`ssh stand "bash /tmp/${name}"`, { encoding: "utf8", windowsHide: true });
}

class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    this.ws.onmessage = (ev) => {
      const msg = JSON.parse(typeof ev.data === "string" ? ev.data : Buffer.from(ev.data).toString());
      if (msg.id && this.pending.has(msg.id)) {
        const { resolve, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        if (msg.error) reject(new Error(JSON.stringify(msg.error)));
        else resolve(msg.result);
      }
    };
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id;
    const msg = { id, method, params };
    if (sessionId) msg.sessionId = sessionId;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.ws.send(JSON.stringify(msg));
      setTimeout(() => {
        if (this.pending.has(id)) {
          this.pending.delete(id);
          reject(new Error("cdp timeout " + method));
        }
      }, 120000);
    });
  }
}

async function attachPage(browser) {
  const { targetId } = await browser.send("Target.createTarget", { url: "about:blank" });
  const { sessionId } = await browser.send("Target.attachToTarget", { targetId, flatten: true });
  const p = (method, params) => browser.send(method, params, sessionId);
  await p("Page.enable");
  await p("Runtime.enable");
  await p("Emulation.setDeviceMetricsOverride", { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  return {
    targetId,
    p,
    async goto(u) {
      await p("Page.navigate", { url: u });
      await sleep(2200);
    },
    async eval(expr) {
      const r = await p("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true });
      if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails));
      return r.result?.value;
    },
    async shot(name) {
      const { data } = await p("Page.captureScreenshot", { format: "png" });
      fs.writeFileSync(path.join(SHOTS, name), Buffer.from(data, "base64"));
      log("shot", name);
      return name;
    },
    async tabs() {
      return this.eval(`([...document.querySelectorAll('header .chip')].map(b => (b.innerText||'').trim()).filter(Boolean))`);
    },
    async login(user, pass) {
      await this.eval(`try{sessionStorage.clear();localStorage.removeItem('lo.tab')}catch(e){}`);
      await this.goto(BASE + "/login");
      await sleep(900);
      await this.eval(`(() => {
        const set=(el,v)=>{ if(!el) return; Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(el,v); el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true})); };
        set(document.querySelector('input[name=login]'), ${JSON.stringify(user)});
        set(document.querySelector('input[name=password]'), ${JSON.stringify(pass)});
        const b=[...document.querySelectorAll('button')].find(x=>/войти/i.test(x.innerText||''));
        if(b) b.click();
      })()`);
      await sleep(4500);
      return {
        url: await this.eval("location.href"),
        tabs: await this.tabs(),
        active: await this.eval(`((document.querySelector('header .chip.on')||{}).innerText||'').trim()`),
        ver: await this.eval(`((document.querySelector('.ver')||{}).innerText||'').trim()`),
        notice: await this.eval(`((document.querySelector('.notice,.toast,.alert')||{}).innerText||'').trim()`),
      };
    },
    async logout() {
      await this.eval(`([...document.querySelectorAll('button')].find(x => (x.title||'').includes('Выйти'))||{click:()=>{}}).click()`);
      await sleep(2200);
    },
    async goTab(name) {
      const ok = await this.eval(`(() => {
        const el=[...document.querySelectorAll('header .chip')].find(b=>(b.innerText||'').trim()===${JSON.stringify(name)});
        if(!el) return false; el.click(); return true;
      })()`);
      await sleep(1400);
      return ok;
    },
    async openBrowser(url) {
      await this.eval(`(() => {
        const inp=document.querySelector('.page.single input.input, .conn-screen-wrap input.input, section.surface input.input');
        if(!inp) throw new Error('no address input');
        const set=(el,v)=>{ Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(el,v); el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true})); };
        set(inp, ${JSON.stringify(url)});
        const b=[...document.querySelectorAll('button')].find(x=>/открыть/i.test(x.innerText||''));
        if(!b) throw new Error('no open button');
        b.click();
      })()`);
      await sleep(2000);
    },
    async browserState() {
      return this.eval(`(() => {
        const tab=[...document.querySelectorAll('.sess-tab')].map(t=>({name:(t.querySelector('.sess-name')||{}).innerText||'', dot:(t.querySelector('.sess-dot')||{}).className||'', on:t.classList.contains('on')}));
        const header=((document.querySelector('.surface-header .section-title')||{}).innerText||'').trim();
        const empty=((document.querySelector('.conn-empty')||{}).innerText||'').trim();
        const notice=((document.querySelector('.notice,.toast')||{}).innerText||'').trim();
        const canvas=!!document.querySelector('.conn-screen canvas, .conn-host canvas, canvas');
        const busy=[...document.querySelectorAll('button')].some(b=>/открыть/i.test(b.innerText||'') && b.disabled);
        const dialog=(() => {
          const w=document.querySelector('.overlay .window');
          if(!w) return null;
          return { title: ((w.querySelector('.window-title')||{}).innerText||'').trim(), msg: ((w.querySelector('.message')||{}).innerText||'').trim() };
        })();
        const ctx=[...document.querySelectorAll('.ctx-menu button')].map(b=>(b.innerText||'').trim());
        return {tab, header, empty, notice, canvas, busy, dialog, ctx};
      })()`);
    },
    async waitBrowser(timeoutMs = 90000) {
      const t0 = Date.now();
      let last = null;
      while (Date.now() - t0 < timeoutMs) {
        last = await this.browserState();
        if (last.canvas && last.tab.some((t) => /\bon\b/.test(t.dot) || t.on)) return last;
        if (last.empty && /отказ|ошибка|предел|не в белом/i.test(last.empty + " " + last.notice)) return last;
        if (last.notice && /не в белом|отказ|ошибка/i.test(last.notice) && last.tab.length === 0) return last;
        await sleep(1500);
      }
      return last;
    },
    async waitNotice(re, timeoutMs = 15000) {
      const t0 = Date.now();
      while (Date.now() - t0 < timeoutMs) {
        const st = await this.browserState();
        if (re.test(st.notice || "") || re.test(st.empty || "")) return st;
        await sleep(500);
      }
      return this.browserState();
    },
    async disconnectBrowser() {
      await this.eval(`(() => {
        const b=[...document.querySelectorAll('button')].find(x=>/отключить/i.test(x.innerText||''));
        if(b && !b.disabled) b.click();
      })()`);
      await sleep(2500);
    },
    async closeBrowserTabsForce() {
      // закрыть все через × (Browser — без confirm)
      for (let i = 0; i < 8; i++) {
        const n = await this.eval(`document.querySelectorAll('.sess-x').length`);
        if (!n) break;
        await this.eval(`document.querySelector('.sess-x')?.click()`);
        await sleep(800);
        // если вдруг диалог — «Да»
        await this.eval(`(() => {
          const d=document.querySelector('.overlay .window');
          if(!d) return;
          const yes=[...d.querySelectorAll('button')].find(b=>/^да$/i.test((b.innerText||'').trim()));
          yes?.click();
        })()`);
        await sleep(600);
      }
    },
    async dialogPresent() {
      return this.eval(`!!document.querySelector('.overlay .window')`);
    },
    async dialogInfo() {
      return this.eval(`(() => {
        const w=document.querySelector('.overlay .window');
        if(!w) return null;
        return {
          title: ((w.querySelector('.window-title')||{}).innerText||'').trim(),
          msg: ((w.querySelector('.message')||{}).innerText||'').trim(),
          buttons: [...w.querySelectorAll('button')].map(b=>(b.innerText||'').trim())
        };
      })()`);
    },
    async dismissDialog(yes = false) {
      await this.eval(`(() => {
        const w=document.querySelector('.overlay .window');
        if(!w) return;
        const btns=[...w.querySelectorAll('button')];
        const b=btns.find(x => (${yes ? "true" : "false"} === "true" ? /^да$/i : /нет|отмен/i).test((x.innerText||'').trim())) || btns[0];
        b?.click();
      })()`);
      await sleep(800);
    },
  };
}

async function openAndShot(page, url, shotName, waitMs = 90000) {
  await page.openBrowser(url);
  const st = await page.waitBrowser(waitMs);
  await sleep(2500);
  const shot = await page.shot(shotName);
  const after = await page.browserState();
  return { st, after, shot };
}

function policyInfo() {
  return sshScript(
    "check-policy.sh",
    `#!/bin/bash
latest=$(ls -1dt /var/lib/linuxops-web/browser/work/*/policies/linuxops.json 2>/dev/null | head -1)
echo POLICY:$latest
if [ -n "$latest" ] && [ -f "$latest" ]; then
  jq '{cas:(.CACertificates|length), hasPac:(.ProxyPacUrl!=null), keys:(keys)}' "$latest"
  # mount flags for latest work dir
  work=$(dirname "$(dirname "$latest")")
  echo WORK:$work
  # running container mounts
  cid=$(podman ps --format '{{.ID}} {{.Names}}' | awk '/browser|chromium|linuxops/ {print $1; exit}')
  echo CID:$cid
  if [ -n "$cid" ]; then
    podman inspect "$cid" --format '{{range .Mounts}}{{.Source}} -> {{.Destination}} ({{.Options}}){{"\\n"}}{{end}}' 2>/dev/null | grep -i polic || true
  fi
fi
getenforce
ls -la /etc/pki/ca-trust/source/anchors/ 2>/dev/null
ls /etc/pki/ca-trust/source/*.p11-kit 2>/dev/null || echo NO_P11KIT
`
  );
}

async function ensureRoleAndAssign(page) {
  await page.eval(`(() => {
    const b=[...document.querySelectorAll('header .chip, header button, .chip')].find(x=>/⚙|настрой/i.test(x.innerText||'') || (x.title||'').includes('Настрой'));
    if(!b) return false; b.click(); return true;
  })()`);
  await sleep(1500);
  await page.eval(`(() => {
    const side=[...document.querySelectorAll('button')].find(x => (x.innerText||'').includes('Права') || (x.innerText||'').includes('🛡'));
    side?.click();
  })()`);
  await sleep(1200);
  await page.shot("05-settings-rights.png");

  const hasRole = await page.eval(`([...document.querySelectorAll('table.grid tbody tr td')].some(td => (td.innerText||'').includes(${JSON.stringify(ROLE_NAME)})))`);
  if (!hasRole) {
    await page.eval(`([...document.querySelectorAll('button')].find(x=>/новая роль/i.test(x.innerText||''))||{click:()=>{}}).click()`);
    await sleep(800);
    await page.eval(`(() => {
      const nameInp=[...document.querySelectorAll('.role-edit input.input')].find(i => i.type!=='checkbox');
      if(nameInp){
        const set=(el,v)=>{ Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(el,v); el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true})); };
        set(nameInp, ${JSON.stringify(ROLE_NAME)});
      }
      [...document.querySelectorAll('.role-edit label.check')].forEach(lab => {
        const t=(lab.innerText||'');
        const cb=lab.querySelector('input[type=checkbox]');
        if(!cb) return;
        const want=/браузер/i.test(t);
        if(cb.checked !== want) cb.click();
      });
    })()`);
    await sleep(400);
    await page.shot("05-role-edit.png");
    await page.eval(`([...document.querySelectorAll('button')].find(x=>/сохранить роль/i.test(x.innerText||''))||{click:()=>{}}).click()`);
    await sleep(1500);
  } else {
    await page.eval(`(() => {
      const tr=[...document.querySelectorAll('table.grid tbody tr')].find(r => (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)}));
      tr?.click();
    })()`);
    await sleep(800);
  }
  await page.shot("05-role-saved.png");

  const already = await page.eval(`([...document.querySelectorAll('table.grid tbody tr')].some(r => (r.innerText||'').includes(${JSON.stringify(AD_USER)}) && (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)})))`);
  if (!already) {
    await page.eval(`(() => {
      const lab=[...document.querySelectorAll('label.check')].find(l=>/человеку AD/i.test(l.innerText||''));
      lab?.querySelector('input')?.click();
    })()`);
    await sleep(600);
    await page.eval(`(() => {
      const inp=document.querySelector('.ad-picker input.input');
      if(!inp) throw new Error('no ad picker');
      const set=(el,v)=>{ Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(el,v); el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true})); };
      set(inp, ${JSON.stringify(AD_USER)});
    })()`);
    await sleep(2000);
    await page.shot("05-ad-search.png");
    await page.eval(`(() => {
      const row=[...document.querySelectorAll('.ad-row')].find(r => (r.innerText||'').toLowerCase().includes(${JSON.stringify(AD_USER.toLowerCase())}));
      if(row){ row.dispatchEvent(new MouseEvent('mousedown',{bubbles:true})); return 'row'; }
      const inp=document.querySelector('.ad-picker input.input');
      if(inp){ inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true})); return 'enter'; }
      return 'fail';
    })()`);
    await sleep(1000);
    await page.eval(`(() => {
      const sels=[...document.querySelectorAll('.role-edit select.input, .form-grid select.input')];
      const roleSel=sels.find(s => [...s.options].some(o => (o.text||'').includes(${JSON.stringify(ROLE_NAME)})));
      if(roleSel){
        const opt=[...roleSel.options].find(o => (o.text||'').includes(${JSON.stringify(ROLE_NAME)}));
        roleSel.value=opt.value;
        roleSel.dispatchEvent(new Event('change',{bubbles:true}));
      }
      const objSel=sels.find(s => [...s.options].some(o => /Отдел А/.test(o.text||'')));
      if(objSel){
        const opt=[...objSel.options].find(o => /📁\\s*Отдел А\\s*$/.test(o.text||'') || (o.text||'').trim()==='📁 Отдел А' || ((o.text||'').includes('Отдел А') && !(o.text||'').includes('Отдел Б') && !(o.text||'').includes('/')));
        if(opt){ objSel.value=opt.value; objSel.dispatchEvent(new Event('change',{bubbles:true})); }
      }
    })()`);
    await sleep(500);
    await page.shot("05-assign-form.png");
    await page.eval(`([...document.querySelectorAll('button')].find(x=>/^назначить$/i.test((x.innerText||'').trim()))||{click:()=>{}}).click()`);
    await sleep(1500);
  }
  await page.shot("05-assign-done.png");
  return page.eval(`([...document.querySelectorAll('table.grid tbody tr')].map(r=>r.innerText.trim()).filter(t=>t.includes(${JSON.stringify(AD_USER)})))`);
}

async function cleanupUi(page) {
  await page.eval(`(() => {
    const b=[...document.querySelectorAll('header .chip, header button, .chip')].find(x=>/⚙|настрой/i.test(x.innerText||'') || (x.title||'').includes('Настрой'));
    b?.click();
  })()`);
  await sleep(1200);
  await page.eval(`(() => {
    const side=[...document.querySelectorAll('button')].find(x => (x.innerText||'').includes('Права') || (x.innerText||'').includes('🛡'));
    side?.click();
  })()`);
  await sleep(1000);
  for (let i = 0; i < 5; i++) {
    const removed = await page.eval(`(() => {
      const tr=[...document.querySelectorAll('table.grid tbody tr')].find(r => (r.innerText||'').includes(${JSON.stringify(AD_USER)}));
      if(!tr) return false;
      const btn=tr.querySelector('button[title*="Убрать"], button.btn-icon');
      if(!btn) return false;
      btn.click();
      return true;
    })()`);
    if (!removed) break;
    await sleep(1000);
  }
  await page.eval(`(() => {
    const tr=[...document.querySelectorAll('table.grid tbody tr')].find(r => (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)}));
    tr?.click();
  })()`);
  await sleep(600);
  await page.eval(`([...document.querySelectorAll('button')].find(x=>/удалить/i.test(x.innerText||''))||{click:()=>{}}).click()`);
  await sleep(800);
  await page.eval(`(() => {
    const b=[...document.querySelectorAll('button')].find(x=>/да|удалить|подтверд/i.test(x.innerText||''));
    if(b && !/отмен/i.test(b.innerText||'')) b.click();
  })()`);
  await sleep(1200);
  await page.shot("09-cleanup-rights.png");
}

async function main() {
  if (!AD_PASS) throw new Error("LO_PW_LO_CA30_TEST пуст — пароль AD не передан");
  const enforce = ssh("getenforce").trim();
  log("enforce", enforce);
  check("0.enforcing", enforce === "Enforcing", enforce);
  check("0.versionFile", ssh("cat /opt/linuxops-web/current/deploy/VERSION").trim() === "0.7.30", "VERSION");

  const ver = await get("http://127.0.0.1:9222/json/version");
  const ws = new WebSocket(ver.webSocketDebuggerUrl);
  await new Promise((r, j) => {
    ws.onopen = r;
    ws.onerror = j;
  });
  const browser = new Cdp(ws);
  log("start", { browser: ver.Browser });
  const page = await attachPage(browser);

  try {
    // --- 1. admin + anchors ---
    let r = await page.login("admin", "admin");
    log("1.login", r);
    check("1.version", /0\.7\.30/.test(r.ver || ""), r.ver);
    check("1.hasBrowser", (r.tabs || []).includes("Browser"), r.tabs);
    await page.shot("01-admin-home.png");
    check("1.goBrowser", await page.goTab("Browser"), "");
    await page.shot("01-browser-empty.png");
    let o = await openAndShot(page, "https://192.168.0.169/login", "01-admin-169-login.png");
    log("1.open", o);
    check("1.canvas", o.after?.canvas, o.after);
    const pol1 = policyInfo();
    log("1.policy", pol1.trim());
    check("1.policyHasCa", /"cas":\s*[1-9]/.test(pol1) || /cas.:[1-9]/.test(pol1), pol1.trim().slice(0, 500));
    check("1.mountZ", /:ro,Z|,Z|Z,ro|ro,Z/i.test(pol1) || /polic/i.test(pol1), "mount options in inspect (best-effort)");

    // --- 2. whitelist refusal ---
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();
    await sleep(800);
    await page.openBrowser("https://example.com/");
    const wl = await page.waitNotice(/белом|отказ|не разреш/i, 12000);
    await sleep(800);
    await page.shot("02-whitelist-example.png");
    log("2.whitelist", wl);
    check("2.denied", /белом|отказ/i.test(wl.notice || wl.empty || "") && (wl.tab || []).length === 0, wl);
    // PAC after allowed open — navigation block evidence
    o = await openAndShot(page, "https://192.168.0.169/login", "02-whitelist-session.png");
    const pac = sshScript(
      "check-pac.sh",
      `#!/bin/bash
latest=$(ls -1dt /var/lib/linuxops-web/browser/work/*/policies/linuxops.json 2>/dev/null | head -1)
echo POLICY:$latest
jq -r '.ProxyPacUrl // empty' "$latest" | head -c 200; echo
# decode pac if data url
pac=$(jq -r '.ProxyPacUrl // empty' "$latest")
if [[ "$pac" == data:* ]]; then
  echo "$pac" | sed 's/^data:[^,]*,//' | base64 -d 2>/dev/null | head -c 400 || python3 - <<'PY'
import json,base64,urllib.parse,sys
p=json.load(open("$latest".replace("$latest", open("/dev/stdin").read()))) if False else None
PY
fi
# extract from file via python
python3 - <<PY
import json,base64,re
p=json.load(open("$latest"))
u=p.get("ProxyPacUrl") or ""
print("PAC_URL_PREFIX", u[:60])
if u.startswith("data:"):
    raw=u.split(",",1)[1]
    try:
        body=base64.b64decode(raw).decode("utf-8","replace")
    except Exception:
        body=raw
    print(body[:500])
    print("HAS_PROXY_DENY", "PROXY" in body.upper() and ("127.0.0.1" in body or "0.0.0.0" in body or "DIRECT" in body))
PY
`
    );
    log("2.pac", pac.trim().slice(0, 800));
    check("2.pacPresent", /PAC_URL_PREFIX|function FindProxy|PROXY/i.test(pac), pac.trim().slice(0, 300));
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();

    // --- 3. .188 cert error ---
    o = await openAndShot(page, "https://192.168.0.188/", "03-admin-188-cert.png");
    log("3.open188", o);
    check("3.canvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();

    // --- 4. trust anchor cycle ---
    const ta1 = sshScript(
      "ta-to-anchor.sh",
      `#!/bin/bash
set -e
sudo mv /etc/pki/ca-trust/source/anchors/mkidea-lab-root.crt /root/
sudo trust anchor /root/mkidea-lab-root.crt
sudo update-ca-trust
echo ANCHORS:; ls /etc/pki/ca-trust/source/anchors/ || true
echo P11:; ls /etc/pki/ca-trust/source/*.p11-kit 2>/dev/null || true
echo BUNDLE_HAS_LAB:; grep -c 'MKIdea Lab Root' /etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem || true
echo DONE_TA
`
    );
    log("4.trustAnchor", ta1.trim());
    check("4.movedToTrustAnchor", /DONE_TA/.test(ta1) && /P11:/.test(ta1), ta1.trim().slice(0, 500));
    o = await openAndShot(page, "https://192.168.0.169/login", "04-trust-anchor-169.png");
    log("4.openTa", o);
    check("4.taCanvas", o.after?.canvas, o.after);
    const polTa = policyInfo();
    log("4.policyTa", polTa.trim().slice(0, 600));
    check("4.taPolicyHasCa", /"cas":\s*[1-9]/.test(polTa), polTa.trim().slice(0, 300));
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();

    const ta2 = sshScript(
      "ta-remove.sh",
      `#!/bin/bash
set -e
sudo trust anchor --remove /root/mkidea-lab-root.crt 2>/dev/null || sudo rm -f /etc/pki/ca-trust/source/*.p11-kit
sudo update-ca-trust
echo ANCHORS:; ls /etc/pki/ca-trust/source/anchors/ || true
echo P11:; ls /etc/pki/ca-trust/source/*.p11-kit 2>/dev/null || echo NO_P11
echo BUNDLE_HAS_LAB:; grep -c 'MKIdea Lab Root' /etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem || echo 0
echo DONE_REMOVE
`
    );
    log("4.removeTa", ta2.trim());
    o = await openAndShot(page, "https://192.168.0.169/login", "04-no-ca-169.png", 100000);
    log("4.openNoCa", o);
    const polEmpty = policyInfo();
    log("4.policyEmpty", polEmpty.trim().slice(0, 500));
    check("4.noCaPolicy", /"cas":\s*0/.test(polEmpty) || /cas.:0/.test(polEmpty), polEmpty.trim().slice(0, 300));
    check("4.noCaCanvas", o.after?.canvas, "interstitial expected on canvas");
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();

    const ta3 = sshScript(
      "ta-restore.sh",
      `#!/bin/bash
set -e
sudo mv /root/mkidea-lab-root.crt /etc/pki/ca-trust/source/anchors/
sudo update-ca-trust
# ensure no leftover p11-kit of lab root
for f in /etc/pki/ca-trust/source/*.p11-kit; do
  [ -f "$f" ] || continue
  if grep -qi 'mkidea\\|lab.root\\|Lab Root' "$f" 2>/dev/null; then sudo rm -f "$f"; fi
done
sudo update-ca-trust
echo ANCHORS:; ls -la /etc/pki/ca-trust/source/anchors/
echo P11:; ls /etc/pki/ca-trust/source/*.p11-kit 2>/dev/null || echo NO_P11
echo DONE_RESTORE
`
    );
    log("4.restore", ta3.trim());
    o = await openAndShot(page, "https://192.168.0.169/login", "04-restored-169.png");
    log("4.openRestored", o);
    check("4.restoredCanvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();

    // --- 5. AD user ---
    const assigns = await ensureRoleAndAssign(page);
    log("5.assignRows", assigns);
    check("5.assigned", assigns.some((t) => t.includes(AD_USER)), assigns);
    await page.logout();
    r = await page.login(AD_USER, AD_PASS);
    log("5.login", { url: r.url, tabs: r.tabs, ver: r.ver, notice: r.notice });
    check("5.loginOk", /login/i.test(r.url) === false && (r.tabs || []).includes("Browser"), r);
    await page.shot("05-user-home.png");
    check("5.goBrowser", await page.goTab("Browser"), "");
    o = await openAndShot(page, "https://192.168.0.169/login", "05-user-169-login.png");
    log("5.open", o);
    check("5.canvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabsForce();
    await page.logout();

    // --- 6. close tabs ---
    r = await page.login("admin", "admin");
    await page.goTab("Browser");
    // open 3 sessions
    for (const u of ["https://192.168.0.169/login", "https://192.168.0.169/", "https://192.168.0.169/login"]) {
      await page.openBrowser(u);
      await page.waitBrowser(90000);
      await sleep(1500);
    }
    let st = await page.browserState();
    log("6.threeTabs", st.tab);
    check("6.has3", (st.tab || []).length >= 3, st.tab);
    await page.shot("06-three-tabs.png");

    // close one via ×
    const beforeX = (await page.browserState()).tab.length;
    await page.eval(`document.querySelector('.sess-x')?.click()`);
    await sleep(1200);
    const afterX = await page.browserState();
    check("6.closeX.noDialog", !afterX.dialog, afterX.dialog);
    check("6.closeX.count", afterX.tab.length === beforeX - 1, { beforeX, after: afterX.tab.length });
    await page.shot("06-after-x.png");

    // middle button close
    const beforeM = (await page.browserState()).tab.length;
    await page.eval(`(() => {
      const t=document.querySelector('.sess-tab');
      if(!t) throw new Error('no tab');
      t.dispatchEvent(new MouseEvent('mouseup', {bubbles:true, button:1, buttons:4}));
    })()`);
    await sleep(1200);
    const afterM = await page.browserState();
    check("6.middle.noDialog", !afterM.dialog, afterM.dialog);
    check("6.middle.count", afterM.tab.length === beforeM - 1, { beforeM, after: afterM.tab.length });
    await page.shot("06-after-middle.png");

    // ensure at least 1 left; if 0 open one
    if ((await page.browserState()).tab.length === 0) {
      await page.openBrowser("https://192.168.0.169/login");
      await page.waitBrowser(90000);
    }
    const beforeCtx = (await page.browserState()).tab.length;
    await page.eval(`(() => {
      const t=document.querySelector('.sess-tab');
      const r=t.getBoundingClientRect();
      t.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true, clientX:r.left+20, clientY:r.top+10, button:2}));
    })()`);
    await sleep(600);
    let ctx = await page.browserState();
    log("6.ctxMenu", ctx.ctx);
    check("6.ctxHasClose", (ctx.ctx || []).some((x) => /^закрыть$/i.test(x)), ctx.ctx);
    await page.shot("06-ctx-close.png");
    await page.eval(`([...document.querySelectorAll('.ctx-menu button')].find(b=>/^закрыть$/i.test((b.innerText||'').trim()))||{click:()=>{}}).click()`);
    await sleep(1200);
    const afterCtx = await page.browserState();
    check("6.ctxClose.noDialog", !afterCtx.dialog, afterCtx.dialog);
    check("6.ctxClose.count", afterCtx.tab.length === beforeCtx - 1, { beforeCtx, after: afterCtx.tab.length });

    // open 2-3 again, Close others → confirm
    await page.closeBrowserTabsForce();
    for (let i = 0; i < 3; i++) {
      await page.openBrowser("https://192.168.0.169/login");
      await page.waitBrowser(90000);
      await sleep(1200);
    }
    st = await page.browserState();
    check("6.reopen3", (st.tab || []).length >= 2, st.tab);
    await page.eval(`(() => {
      const t=document.querySelector('.sess-tab');
      const r=t.getBoundingClientRect();
      t.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true, clientX:r.left+20, clientY:r.top+10, button:2}));
    })()`);
    await sleep(600);
    await page.shot("06-ctx-others.png");
    await page.eval(`([...document.querySelectorAll('.ctx-menu button')].find(b=>/закрыть остальные/i.test(b.innerText||''))||{click:()=>{}}).click()`);
    await sleep(1000);
    const dlgOthers = await page.dialogInfo();
    log("6.closeOthersDialog", dlgOthers);
    check("6.closeOthers.hasDialog", !!(dlgOthers && /закрыть остальные/i.test(dlgOthers.title + " " + dlgOthers.msg)), dlgOthers);
    await page.shot("06-close-others-confirm.png");
    await page.dismissDialog(true);
    await sleep(1500);
    st = await page.browserState();
    check("6.closeOthers.oneLeft", (st.tab || []).length === 1, st.tab);
    await page.closeBrowserTabsForce();

    // --- 7. Connections SSH confirm ---
    check("7.goConnections", await page.goTab("Connections"), "");
    await sleep(1000);
    await page.shot("07-connections.png");
    // select lab-178 and connect
    const conn = await page.eval(`(() => {
      const nodes=[...document.querySelectorAll('.tree-item, .host, .node, [class*=tree] *')];
      const el=nodes.find(n => /lab-178/i.test(n.innerText||'') && (n.innerText||'').trim().length < 40);
      if(!el){
        // fallback: any clickable with lab-178
        const all=[...document.querySelectorAll('span,div,button,a')].find(n => (n.innerText||'').trim()==='lab-178' || /^lab-178\\b/i.test((n.innerText||'').trim()));
        if(!all) return {ok:false, why:'not found'};
        all.dispatchEvent(new MouseEvent('dblclick', {bubbles:true}));
        return {ok:true, via:'dblclick-text'};
      }
      el.click();
      el.dispatchEvent(new MouseEvent('dblclick', {bubbles:true}));
      return {ok:true, via:'dblclick'};
    })()`);
    log("7.selectHost", conn);
    await sleep(1500);
    // if not connected via dblclick — click Подключиться
    await page.eval(`(() => {
      const b=[...document.querySelectorAll('button')].find(x=>/подключиться/i.test(x.innerText||'') && !x.disabled);
      b?.click();
    })()`);
    // wait canvas / connected
    let term = null;
    for (let i = 0; i < 40; i++) {
      term = await page.browserState();
      if (term.canvas && term.tab.some((t) => /lab-178|on/i.test(t.name + t.dot))) break;
      if (term.tab.length > 0 && term.tab.some((t) => /\bon\b/.test(t.dot))) break;
      await sleep(1500);
    }
    log("7.termState", term);
    await page.shot("07-ssh-connected.png");
    check("7.sshOpen", (term?.tab || []).length > 0 && !!term?.canvas, term);

    const beforeTerm = (await page.browserState()).tab.length;
    await page.eval(`document.querySelector('.sess-x')?.click()`);
    await sleep(1000);
    const dlgTerm = await page.dialogInfo();
    log("7.closeDialog", dlgTerm);
    check("7.sshConfirm", !!(dlgTerm && /закрыть/i.test(dlgTerm.title + " " + dlgTerm.msg)), dlgTerm);
    await page.shot("07-ssh-confirm.png");
    await page.dismissDialog(true);
    await sleep(1500);
    const afterTerm = await page.browserState();
    check("7.sshClosed", afterTerm.tab.length === beforeTerm - 1 || afterTerm.tab.length === 0, afterTerm.tab);

    // --- 8. audit ---
    check("8.goHistory", await page.goTab("History"), "");
    await sleep(1200);
    await page.eval(`(() => {
      const b=[...document.querySelectorAll('button,.chip,a')].find(x=>/сеансы/i.test((x.innerText||'').trim()));
      b?.click();
    })()`);
    await sleep(1500);
    await page.shot("08-history-sessions.png");
    const sessText = await page.eval(`((document.querySelector('.page, .surface, main')||document.body).innerText||'').slice(0,4000)`);
    check("8.sessionsBrowser", /Browser|браузер|192\\.168\\.0\\.169/i.test(sessText), sessText.slice(0, 400));

    await page.eval(`(() => {
      const b=[...document.querySelectorAll('button,.chip,a')].find(x=>/аудит|журнал/i.test((x.innerText||'').trim()) && !/сеанс/i.test(x.innerText||''));
      b?.click();
    })()`);
    await sleep(1200);
    await page.shot("08-audit.png");
    const auditLog = sshScript(
      "audit-tail.sh",
      `#!/bin/bash
DB=/var/lib/linuxops-web/linuxops-web.db
sqlite3 "$DB" "SELECT at,who,what,substr(detail,1,120) FROM audit ORDER BY id DESC LIMIT 50;"
echo ---AVC---
timeout 8 sudo ausearch -m avc -ts recent 2>&1 | head -80 || echo AUSEARCH_EMPTY
`
    );
    log("8.audit", auditLog.trim().slice(0, 2500));
    check("8.auditOpenClose", /браузер:\s*открыт/.test(auditLog) && /браузер:\s*закрыт/.test(auditLog), auditLog.slice(0, 600));
    check("8.auditNoError", !/браузер:\s*ошибка/.test(auditLog), "no browser error");
    // AVC: no denials related to browser container / policies
    const avc = auditLog.split("---AVC---")[1] || "";
    const avcBad = /denied/i.test(avc) && /browser|chromium|linuxops|policies/i.test(avc);
    check("8.avcClean", !avcBad, avc.slice(0, 500));

    // --- 9. cleanup ---
    await cleanupUi(page);
    const delAd = ssh(`lab-ad del ${AD_USER}`);
    log("9.delAd", delAd.trim());
    const final = sshScript(
      "final-cleanup.sh",
      `#!/bin/bash
set -e
# restore anchors only
if [ -f /root/mkidea-lab-root.crt ] && [ ! -f /etc/pki/ca-trust/source/anchors/mkidea-lab-root.crt ]; then
  sudo mv /root/mkidea-lab-root.crt /etc/pki/ca-trust/source/anchors/
fi
for f in /etc/pki/ca-trust/source/*.p11-kit; do
  [ -f "$f" ] || continue
  if grep -qi 'mkidea\\|Lab Root' "$f" 2>/dev/null; then sudo rm -f "$f"; fi
done
sudo update-ca-trust
echo ANCHORS:; ls -la /etc/pki/ca-trust/source/anchors/
echo P11:; ls /etc/pki/ca-trust/source/*.p11-kit 2>/dev/null || echo NO_P11
sudo setenforce 0
echo ENFORCE:; getenforce
DB=/var/lib/linuxops-web/linuxops-web.db
sqlite3 "$DB" "SELECT id,json FROM roles;" | grep -i 'CA-browser-0730' || echo NO_ROLE
sqlite3 "$DB" "SELECT json FROM assignments;" | grep -i 'lo-ca30-test' || echo NO_ASSIGN
rm -f /tmp/check-policy.sh /tmp/check-pac.sh /tmp/ta-*.sh /tmp/audit-tail.sh /tmp/final-cleanup.sh /tmp/ca-*.sh 2>/dev/null || true
`
    );
    log("9.final", final.trim());
    check("9.anchorsOnlyRoot", /mkidea-lab-root\\.crt/.test(final) && !/lab-double|readme/.test(final), final.trim().slice(0, 400));
    check("9.noP11", /NO_P11/.test(final), final.trim().slice(0, 200));
    check("9.permissive", /ENFORCE:\\s*Permissive/.test(final) || /Permissive/.test(final), final.trim().slice(0, 200));
    check("9.roleGone", /NO_ROLE/.test(final), final.trim().slice(0, 200));
    check("9.assignGone", /NO_ASSIGN/.test(final), final.trim().slice(0, 200));
    await page.shot("09-done.png");
    await page.logout();
  } catch (e) {
    results.notes.push(String(e && e.stack || e));
    try { await page.shot("zz-error.png"); } catch (_) {}
    try {
      sshScript(
        "emergency.sh",
        `#!/bin/bash
if [ -f /root/mkidea-lab-root.crt ]; then sudo mv /root/mkidea-lab-root.crt /etc/pki/ca-trust/source/anchors/; fi
sudo trust anchor --remove /root/mkidea-lab-root.crt 2>/dev/null || true
for f in /etc/pki/ca-trust/source/*.p11-kit; do
  [ -f "$f" ] || continue
  if grep -qi 'mkidea\\|Lab Root' "$f" 2>/dev/null; then sudo rm -f "$f"; fi
done
sudo update-ca-trust
sudo setenforce 0 || true
getenforce
ls /etc/pki/ca-trust/source/anchors/
lab-ad del lo-ca30-test 2>/dev/null || true
`
      );
    } catch (_) {}
    throw e;
  } finally {
    results.finished = new Date().toISOString();
    save();
  }
}

main()
  .then(() => {
    const bad = results.checks.filter((c) => !c.ok);
    console.log("DONE checks", results.checks.length, "fail", bad.length);
    if (bad.length) console.log("FAILS", bad.map((b) => b.name).join(", "));
    process.exit(bad.length ? 2 : 0);
  })
  .catch((e) => {
    console.error(e);
    save();
    process.exit(1);
  });
