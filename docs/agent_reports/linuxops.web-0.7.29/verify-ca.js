/**
 * LinuxOps Web 0.7.29 — пользовательская проверка доверенных CA хоста в Browser.
 * Chrome CDP :9222, https://192.168.0.169/, окно 1280×800.
 * Код продукта не меняет. Пароли AD — только из env LO_PW_LO_CA_TEST.
 */
const fs = require("fs");
const path = require("path");
const http = require("http");
const { execSync } = require("child_process");

const ROOT = "C:/Code/MKADIdea/docs/agent_reports/linuxops.web-0.7.29";
const SHOTS = path.join(ROOT, "shots");
const OUT = path.join(ROOT, "results.json");
fs.mkdirSync(SHOTS, { recursive: true });
const BASE = "https://192.168.0.169";
const ROLE_NAME = "CA-browser-0729";
const AD_USER = "lo-ca-test";
const AD_PASS = process.env.LO_PW_LO_CA_TEST || "";

const results = { steps: [], checks: [], notes: [], started: new Date().toISOString() };
const log = (step, data) => {
  const row = { t: new Date().toISOString(), step, ...(typeof data === "object" && data && !Array.isArray(data) ? data : { data }) };
  results.steps.push(row);
  console.log("::", step, typeof data === "string" ? data : JSON.stringify(data)?.slice(0, 900));
};
const check = (name, ok, detail) => {
  results.checks.push({ name, ok: !!ok, detail });
  console.log(ok ? "OK" : "FAIL", name, detail || "");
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
  const out = execSync(`ssh stand ${JSON.stringify(cmd)}`, { encoding: "utf8", windowsHide: true });
  return out;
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
        return {tab, header, empty, notice, canvas, busy};
      })()`);
    },
    async waitBrowser(timeoutMs = 90000) {
      const t0 = Date.now();
      let last = null;
      while (Date.now() - t0 < timeoutMs) {
        last = await this.browserState();
        if (last.canvas && last.tab.some((t) => /\bon\b/.test(t.dot) || t.on)) return last;
        if (last.empty && /отказ|ошибка|предел|не в белом/i.test(last.empty + " " + last.notice)) return last;
        await sleep(1500);
      }
      return last;
    },
    async disconnectBrowser() {
      await this.eval(`(() => {
        const b=[...document.querySelectorAll('button')].find(x=>/отключить/i.test(x.innerText||''));
        if(b && !b.disabled) b.click();
      })()`);
      await sleep(2500);
    },
    async closeBrowserTabs() {
      await this.eval(`(() => {
        [...document.querySelectorAll('.sess-x')].forEach(b => b.click());
      })()`);
      await sleep(2000);
    },
  };
}

async function openAndShot(page, url, shotName, waitMs = 90000) {
  await page.openBrowser(url);
  const st = await page.waitBrowser(waitMs);
  await sleep(2500); // дать Chromium внутри отрисовать страницу/ошибку
  const shot = await page.shot(shotName);
  const after = await page.browserState();
  return { st, after, shot };
}

async function ensureRoleAndAssign(page) {
  // ⚙ → Права
  const settingsOk = await page.eval(`(() => {
    const b=[...document.querySelectorAll('header .chip, header button, .chip')].find(x=>/⚙|настрой/i.test(x.innerText||'') || (x.title||'').includes('Настрой'));
    if(!b) return false; b.click(); return true;
  })()`);
  await sleep(1500);
  log("settings.open", { settingsOk, tabs: await page.tabs() });

  // секция Права
  await page.eval(`(() => {
    const b=[...document.querySelectorAll('button,.chip,a,div')].find(x=>/права/i.test((x.innerText||'').trim()) && (x.innerText||'').trim().length < 20);
    // боковое меню настроек
    const side=[...document.querySelectorAll('.settings-nav button, .sec-nav button, aside button, .nav button, button')].find(x => (x.innerText||'').includes('Права') || (x.innerText||'').includes('🛡'));
    (side||b)?.click();
  })()`);
  await sleep(1200);
  await page.shot("03-settings-rights.png");

  // если роль уже есть — выбрать; иначе создать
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
      // снять все галки, оставить только Браузер
      [...document.querySelectorAll('.role-edit label.check')].forEach(lab => {
        const t=(lab.innerText||'');
        const cb=lab.querySelector('input[type=checkbox]');
        if(!cb) return;
        const want=/браузер/i.test(t);
        if(cb.checked !== want){
          cb.click();
        }
      });
    })()`);
    await sleep(500);
    await page.shot("03-role-edit.png");
    await page.eval(`([...document.querySelectorAll('button')].find(x=>/сохранить роль/i.test(x.innerText||''))||{click:()=>{}}).click()`);
    await sleep(1500);
  } else {
    await page.eval(`(() => {
      const tr=[...document.querySelectorAll('table.grid tbody tr')].find(r => (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)}));
      tr?.click();
    })()`);
    await sleep(800);
  }
  await page.shot("03-role-saved.png");

  // назначение: человеку AD lo-ca-test на Отдел А
  const already = await page.eval(`([...document.querySelectorAll('table.grid tbody tr')].some(r => (r.innerText||'').includes(${JSON.stringify(AD_USER)}) && (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)})))`);
  if (!already) {
    // radio человеку AD
    await page.eval(`(() => {
      const labs=[...document.querySelectorAll('label.check')];
      const lab=labs.find(l=>/человеку AD/i.test(l.innerText||''));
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
    await page.shot("03-ad-search.png");
    // выбрать строку или Enter
    const picked = await page.eval(`(() => {
      const row=[...document.querySelectorAll('.ad-row')].find(r => (r.innerText||'').toLowerCase().includes(${JSON.stringify(AD_USER.toLowerCase())}));
      if(row){ row.dispatchEvent(new MouseEvent('mousedown',{bubbles:true})); return 'row'; }
      const inp=document.querySelector('.ad-picker input.input');
      if(inp){ inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true})); return 'enter'; }
      return 'fail';
    })()`);
    await sleep(1000);
    log("assign.pickWho", picked);

    await page.eval(`(() => {
      const sels=[...document.querySelectorAll('.role-edit select.input, .form-grid select.input')];
      // роль
      const roleSel=sels.find(s => [...s.options].some(o => (o.text||'').includes(${JSON.stringify(ROLE_NAME)})));
      if(roleSel){
        const opt=[...roleSel.options].find(o => (o.text||'').includes(${JSON.stringify(ROLE_NAME)}));
        roleSel.value=opt.value;
        roleSel.dispatchEvent(new Event('change',{bubbles:true}));
      }
      // объект — Отдел А (не вложенный Отдел Б)
      const objSel=sels.find(s => [...s.options].some(o => /Отдел А/.test(o.text||'')));
      if(objSel){
        const opt=[...objSel.options].find(o => /📁\\s*Отдел А\\s*$/.test(o.text||'') || (o.text||'').trim()==='📁 Отдел А' || ((o.text||'').includes('Отдел А') && !(o.text||'').includes('Отдел Б') && !(o.text||'').includes('/')));
        if(opt){ objSel.value=opt.value; objSel.dispatchEvent(new Event('change',{bubbles:true})); }
      }
    })()`);
    await sleep(500);
    await page.shot("03-assign-form.png");
    await page.eval(`([...document.querySelectorAll('button')].find(x=>/^назначить$/i.test((x.innerText||'').trim()))||{click:()=>{}}).click()`);
    await sleep(1500);
  }
  await page.shot("03-assign-done.png");
  const assignRows = await page.eval(`([...document.querySelectorAll('table.grid tbody tr')].map(r=>r.innerText.trim()).filter(t=>t.includes(${JSON.stringify(AD_USER)})))`);
  return assignRows;
}

async function cleanupUi(page) {
  // открыть ⚙ → Права, снять назначение, удалить роль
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

  // убрать назначения lo-ca-test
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

  // удалить роль
  await page.eval(`(() => {
    const tr=[...document.querySelectorAll('table.grid tbody tr')].find(r => (r.innerText||'').includes(${JSON.stringify(ROLE_NAME)}));
    tr?.click();
  })()`);
  await sleep(600);
  await page.eval(`([...document.querySelectorAll('button')].find(x=>/удалить/i.test(x.innerText||''))||{click:()=>{}}).click()`);
  await sleep(800);
  // подтверждение если есть
  await page.eval(`(() => {
    const b=[...document.querySelectorAll('button')].find(x=>/да|удалить|подтверд/i.test(x.innerText||''));
    // не кликать «Отмена»
    if(b && !/отмен/i.test(b.innerText||'')) b.click();
  })()`);
  await sleep(1200);
  await page.shot("07-cleanup-rights.png");
}

async function main() {
  if (!AD_PASS) throw new Error("LO_PW_LO_CA_TEST пуст — пароль AD не передан");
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
    // --- 1. admin + trusted site ---
    let r = await page.login("admin", "admin");
    log("1.login", r);
    check("1.version", /0\.7\.29/.test(r.ver || ""), r.ver);
    check("1.hasBrowser", (r.tabs || []).includes("Browser"), r.tabs);
    await page.shot("01-admin-home.png");
    check("1.goBrowser", await page.goTab("Browser"), "");
    await page.shot("01-browser-empty.png");
    let o = await openAndShot(page, "https://192.168.0.169/login", "01-admin-169-login.png");
    log("1.open", o);
    check("1.canvas", o.after?.canvas, o.after);
    // политики CA на стенде
    const cas1 = sshScript(
      "check-cas1.sh",
      `#!/bin/bash
latest=$(ls -1dt /var/lib/linuxops-web/browser/work/*/policies/linuxops.json 2>/dev/null | head -1)
echo POLICY:$latest
if [ -n "$latest" ]; then jq '.CACertificates|length' "$latest"; jq -r '.CACertificates[0][0:40]' "$latest"; fi
ls -la /etc/pki/ca-trust/source/anchors/
`
    );
    log("1.cas", cas1.trim());
    check("1.policyHasCa", /POLICY:/.test(cas1) && !/POLICY:\s*$/.test(cas1) && !/\b0\b/.test(cas1.split("\n")[1] || "0"), cas1.trim());

    // --- 2. self-signed foreign CA ---
    await page.disconnectBrowser();
    await page.closeBrowserTabs();
    await sleep(1000);
    o = await openAndShot(page, "https://192.168.0.188/", "02-admin-188-cert.png");
    log("2.open", o);
    check("2.canvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabs();

    // --- 3. role + lo-ca-test ---
    const assigns = await ensureRoleAndAssign(page);
    log("3.assignRows", assigns);
    check("3.assigned", assigns.some((t) => t.includes(AD_USER) && (t.includes(ROLE_NAME) || t.includes("браузер") || t.includes("Отдел А"))), assigns);
    await page.logout();

    r = await page.login(AD_USER, AD_PASS);
    log("3.login", { url: r.url, tabs: r.tabs, ver: r.ver, notice: r.notice });
    check("3.loginOk", /login/i.test(r.url) === false && (r.tabs || []).includes("Browser"), r);
    await page.shot("03-user-home.png");
    check("3.goBrowser", await page.goTab("Browser"), "");
    o = await openAndShot(page, "https://192.168.0.169/login", "03-user-169-login.png");
    log("3.open", o);
    check("3.canvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabs();
    await page.logout();

    // --- 4. reverse: remove CA ---
    const moveOut = sshScript(
      "ca-move-out.sh",
      `#!/bin/bash
set -e
sudo mv /etc/pki/ca-trust/source/anchors/mkidea-lab-root.crt /root/
sudo update-ca-trust
ls /etc/pki/ca-trust/source/anchors/ || true
echo MOVED
`
    );
    log("4.moveOut", moveOut.trim());
    r = await page.login("admin", "admin");
    await page.goTab("Browser");
    o = await openAndShot(page, "https://192.168.0.169/login", "04-no-ca-169.png", 100000);
    log("4.openNoCa", o);
    const casEmpty = sshScript(
      "check-cas-empty.sh",
      `#!/bin/bash
latest=$(ls -1dt /var/lib/linuxops-web/browser/work/*/policies/linuxops.json 2>/dev/null | head -1)
echo POLICY:$latest
jq '.CACertificates|length' "$latest"
`
    );
    log("4.casEmpty", casEmpty.trim());
    check("4.policyEmpty", /\\n0\\s*$|\\n0$/.test("\n" + casEmpty.trim()) || casEmpty.trim().endsWith("\n0") || casEmpty.trim().split("\n").pop() === "0", casEmpty.trim());
    await page.disconnectBrowser();
    await page.closeBrowserTabs();

    const moveBack = sshScript(
      "ca-move-back.sh",
      `#!/bin/bash
set -e
sudo mv /root/mkidea-lab-root.crt /etc/pki/ca-trust/source/anchors/
sudo update-ca-trust
ls /etc/pki/ca-trust/source/anchors/
echo RESTORED
`
    );
    log("4.moveBack", moveBack.trim());
    o = await openAndShot(page, "https://192.168.0.169/login", "04-restored-169.png");
    log("4.openRestored", o);
    check("4.restoredCanvas", o.after?.canvas, o.after);
    await page.disconnectBrowser();
    await page.closeBrowserTabs();

    // --- 5. formats: pem×2, der, garbage ---
    const fmt = sshScript(
      "ca-formats.sh",
      `#!/bin/bash
set -e
ANCH=/etc/pki/ca-trust/source/anchors
ROOTCRT=$ANCH/mkidea-lab-root.crt
# (a) PEM with root twice
{ cat "$ROOTCRT"; echo; cat "$ROOTCRT"; } | sudo tee $ANCH/lab-double.pem >/dev/null
# (b) DER
sudo openssl x509 -in "$ROOTCRT" -outform DER -out $ANCH/lab-root.der
# (c) garbage
echo 'this is not a cert' | sudo tee $ANCH/readme.txt >/dev/null
sudo update-ca-trust
ls -la $ANCH
# dry-run host cas via deployed script function
bash -c 'source /opt/linuxops-web/current/deploy/browser-ctl.sh' 2>/dev/null || true
# extract _host_cas by calling a tiny wrapper
python3 - <<'PY'
import os,subprocess,tempfile,textwrap,json
script=textwrap.dedent(r'''
source /opt/linuxops-web/current/deploy/browser-ctl.sh
# redefine apply path: just print cas
_host_cas | jq -r 'length'
''')
# browser-ctl.sh ends with apply logic; call functions by extracting?
print('skip-source')
PY
# count CAs via same awk as ctl
sudo bash <<'EOS'
HOST_CA_DIRS="/etc/pki/ca-trust/source/anchors /usr/share/pki/ca-trust-source/anchors /usr/local/share/ca-certificates"
_host_cas() {
  local d f
  for d in $HOST_CA_DIRS; do
    [[ -d "$d" ]] || continue
    while IFS= read -r -d '' f; do
      if grep -q -- '-----BEGIN CERTIFICATE-----' "$f" 2>/dev/null; then
        awk '/-----BEGIN CERTIFICATE-----/{c="";on=1;next} /-----END CERTIFICATE-----/{if(on&&c!="")print c;on=0;next} on{gsub(/[\\r \\t]/,"");c=c $0}' "$f"
      else
        openssl x509 -inform DER -in "$f" -outform DER 2>/dev/null | base64 -w0 && echo
      fi
    done < <(find -L "$d" -maxdepth 1 -type f -print0 2>/dev/null)
  done | { grep -E '^[A-Za-z0-9+/]{100,}={0,2}$' || true; } | sort -u | jq -R . | jq -s 'length'
}
_host_cas
EOS
echo FORMATS_READY
`
    );
    log("5.formatsPrep", fmt.trim().slice(-800));
    o = await openAndShot(page, "https://192.168.0.169/login", "05-formats-169.png");
    log("5.open", o);
    check("5.canvas", o.after?.canvas, o.after);
    const casFmt = sshScript(
      "check-cas-fmt.sh",
      `#!/bin/bash
latest=$(ls -1dt /var/lib/linuxops-web/browser/work/*/policies/linuxops.json 2>/dev/null | head -1)
echo POLICY:$latest
jq '.CACertificates|length' "$latest"
`
    );
    log("5.casFmt", casFmt.trim());
    check("5.policyHasCa", (casFmt.trim().split("\n").pop() || "0") !== "0", casFmt.trim());
    await page.disconnectBrowser();
    await page.closeBrowserTabs();

    // cleanup temp format files
    const fmtClean = sshScript(
      "ca-formats-clean.sh",
      `#!/bin/bash
set -e
ANCH=/etc/pki/ca-trust/source/anchors
sudo rm -f $ANCH/lab-double.pem $ANCH/lab-root.der $ANCH/readme.txt
sudo update-ca-trust
ls -la $ANCH
echo CLEANED
`
    );
    log("5.formatsClean", fmtClean.trim());
    check("5.onlyRootLeft", /mkidea-lab-root\\.crt/.test(fmtClean) && !/lab-double|lab-root\\.der|readme\\.txt/.test(fmtClean), fmtClean.trim());

    // --- 6. audit / history ---
    check("6.goHistory", await page.goTab("History"), "");
    await sleep(1500);
    // вкладка Сеансы
    await page.eval(`(() => {
      const b=[...document.querySelectorAll('button,.chip,a')].find(x=>/сеансы/i.test((x.innerText||'').trim()));
      b?.click();
    })()`);
    await sleep(1500);
    await page.shot("06-history-sessions.png");
    const sessText = await page.eval(`((document.querySelector('.page, .surface, main')||document.body).innerText||'').slice(0,4000)`);
    log("6.sessionsSnippet", sessText.slice(0, 1200));
    check("6.sessionsHaveBrowser", /Browser|браузер|vnc|192\\.168\\.0\\.169/i.test(sessText), sessText.slice(0, 400));

    // журнал аудита
    await page.eval(`(() => {
      const b=[...document.querySelectorAll('button,.chip,a')].find(x=>/аудит|журнал/i.test((x.innerText||'').trim()) && !/сеанс/i.test(x.innerText||''));
      b?.click();
    })()`);
    await sleep(1200);
    await page.shot("06-audit.png");
    const auditUi = await page.eval(`((document.querySelector('.page, .surface, main')||document.body).innerText||'').slice(0,4000)`);
    const auditLog = sshScript(
      "audit-tail.sh",
      `#!/bin/bash
DB=/var/lib/linuxops-web/linuxops-web.db
sqlite3 "$DB" "SELECT at,who,what,substr(detail,1,120) FROM audit ORDER BY id DESC LIMIT 40;"
echo ---FILE---
tail -n 60 /var/lib/linuxops-web/audit.log | grep -i 'браузер' || true
`
    );
    log("6.auditDb", auditLog.trim().slice(0, 2000));
    check("6.auditOpenClose", /браузер:\\s*открыт/.test(auditLog) && /браузер:\\s*закрыт/.test(auditLog), auditLog.slice(0, 500));
    check("6.auditNoError", !/браузер:\\s*ошибка/.test(auditLog), "no browser error lines in recent audit");
    log("6.auditUi", auditUi.slice(0, 800));

    // --- 7. cleanup ---
    await cleanupUi(page);
    const delAd = ssh(`lab-ad del ${AD_USER}`);
    log("7.delAd", delAd.trim());
    const anchors = ssh("ls -la /etc/pki/ca-trust/source/anchors/");
    log("7.anchors", anchors.trim());
    check("7.anchorsOnlyRoot", /mkidea-lab-root\\.crt/.test(anchors) && !/lab-double|readme\\.txt|lab-root\\.der/.test(anchors), anchors.trim());
    const left = sshScript(
      "cleanup-check.sh",
      `#!/bin/bash
DB=/var/lib/linuxops-web/linuxops-web.db
sqlite3 "$DB" "SELECT id,json FROM roles;" | grep -i 'CA-browser-0729' || echo NO_ROLE
sqlite3 "$DB" "SELECT json FROM assignments;" | grep -i 'lo-ca-test' || echo NO_ASSIGN
`
    );
    log("7.dbLeft", left.trim());
    check("7.roleGone", /NO_ROLE/.test(left), left.trim());
    check("7.assignGone", /NO_ASSIGN/.test(left), left.trim());
    await page.shot("07-done.png");
    await page.logout();
  } catch (e) {
    results.notes.push(String(e && e.stack || e));
    try {
      await page.shot("zz-error.png");
    } catch (_) {}
    // best-effort restore CA
    try {
      sshScript(
        "ca-emergency-restore.sh",
        `#!/bin/bash
if [ -f /root/mkidea-lab-root.crt ]; then sudo mv /root/mkidea-lab-root.crt /etc/pki/ca-trust/source/anchors/; sudo update-ca-trust; fi
ls /etc/pki/ca-trust/source/anchors/
rm -f /etc/pki/ca-trust/source/anchors/lab-double.pem /etc/pki/ca-trust/source/anchors/lab-root.der /etc/pki/ca-trust/source/anchors/readme.txt 2>/dev/null || true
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
    process.exit(bad.length ? 2 : 0);
  })
  .catch((e) => {
    console.error(e);
    save();
    process.exit(1);
  });
