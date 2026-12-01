/**
 * LinuxOps Web 0.7.28 — вкладки Actions/History/Reports по ролям + снятие права.
 * Chrome CDP :9222, https://192.168.0.169/
 */
const fs = require("fs");
const path = require("path");
const http = require("http");
const { execSync } = require("child_process");

const ROOT = "C:/Code/MKADIdea/docs/agent_reports/linuxops.web-0.7.28";
const SHOTS = path.join(ROOT, "shots");
const OUT = path.join(ROOT, "results.json");
fs.mkdirSync(SHOTS, { recursive: true });
const BASE = "https://192.168.0.169";
// Пароли тестовых учёток лабы — из переменных LO_PW_<ЛОГИН> (lab-ad user <логин>), в репозиторий не кладутся.

const ACCOUNTS = {
  admin: { login: "admin", pass: "admin", expectTabs: ["Inventory", "Actions", "Vulnerabilities", "SSH Files", "Connections", "Browser", "PowerShell", "History", "Reports"], first: "Actions" },
  oper: { login: "lo-oper-test", pass: process.env["LO_PW_" + "lo-oper-test".replace(/-/g, "_").toUpperCase()] || "", expectHas: ["Actions", "Connections", "History", "Reports", "SSH Files", "Vulnerabilities"], expectNo: ["Inventory", "PowerShell"], first: "Actions" },
  audit: { login: "lo-audit-test", pass: process.env["LO_PW_" + "lo-audit-test".replace(/-/g, "_").toUpperCase()] || "", expectHas: ["Actions", "History", "Reports", "Vulnerabilities", "SSH Files"], expectNo: ["Inventory", "PowerShell", "Connections"], first: "Actions" },
  dept: { login: "lo-dept-test", pass: process.env["LO_PW_" + "lo-dept-test".replace(/-/g, "_").toUpperCase()] || "", expectHas: ["Actions", "History", "Reports", "Connections"], first: "Actions", folderHosts: true },
  siem: { login: "lo-verify-siem", pass: process.env["LO_PW_" + "lo-verify-siem".replace(/-/g, "_").toUpperCase()] || "", expectHas: ["Connections"], expectNo: ["Actions", "History", "Reports", "Inventory", "Vulnerabilities", "SSH Files", "PowerShell", "Browser"], first: "Connections" },
};

const results = { steps: [], checks: [], notes: [] };
const log = (step, data) => {
  const row = { t: new Date().toISOString(), step, ...(typeof data === "object" && data && !Array.isArray(data) ? data : { data }) };
  results.steps.push(row);
  console.log("::", step, typeof data === "string" ? data : JSON.stringify(data)?.slice(0, 700));
};
const check = (name, ok, detail) => {
  results.checks.push({ name, ok, detail });
  console.log(ok ? "OK" : "FAIL", name, detail || "");
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function get(url) {
  return new Promise((resolve, reject) => {
    http.get(url, (res) => {
      let d = "";
      res.on("data", (c) => (d += c));
      res.on("end", () => { try { resolve(JSON.parse(d)); } catch (e) { reject(e); } });
    }).on("error", reject);
  });
}

class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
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
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); reject(new Error("cdp timeout " + method)); } }, 90000);
    });
  }
}

async function attachPage(browser) {
  const { targetId } = await browser.send("Target.createTarget", { url: "about:blank" });
  const { sessionId } = await browser.send("Target.attachToTarget", { targetId, flatten: true });
  const p = (method, params) => browser.send(method, params, sessionId);
  await p("Page.enable"); await p("Runtime.enable");
  await p("Emulation.setDeviceMetricsOverride", { width: 1400, height: 900, deviceScaleFactor: 1, mobile: false });
  return {
    targetId, p,
    async goto(u) { await p("Page.navigate", { url: u }); await sleep(2200); },
    async eval(expr) {
      const r = await p("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true });
      if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails));
      return r.result?.value;
    },
    async shot(name) {
      const { data } = await p("Page.captureScreenshot", { format: "png" });
      fs.writeFileSync(path.join(SHOTS, name), Buffer.from(data, "base64"));
      log("shot", name);
    },
    async tabs() { return this.eval(`([...document.querySelectorAll('header .chip')].map(b => (b.innerText||'').trim()).filter(Boolean))`); },
    async active() { return this.eval(`((document.querySelector('header .chip.on')||{}).innerText||'').trim()`); },
    async hosts() { return this.eval(`([...document.querySelectorAll('.tree-row.host .tree-title')].map(e => (e.innerText||'').trim()))`); },
    async folders() { return this.eval(`([...document.querySelectorAll('.tree-row:not(.host) .tree-title')].map(e => (e.innerText||'').trim()))`); },
    async login(user, pass) {
      await this.eval(`try{sessionStorage.clear();localStorage.removeItem('lo.tab')}catch(e){}`);
      await this.goto(BASE + "/login");
      await sleep(800);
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
        active: await this.active(),
        ver: await this.eval(`((document.querySelector('.ver')||{}).innerText||'').trim()`),
      };
    },
    async logout() {
      await this.eval(`([...document.querySelectorAll('button')].find(x => (x.title||'').includes('Выйти'))||{click:()=>{}}).click()`);
      await sleep(2000);
    },
    async goTab(name) {
      const ok = await this.eval(`(() => {
        const el=[...document.querySelectorAll('header .chip')].find(b=>(b.innerText||'').trim()===${JSON.stringify(name)});
        if(!el) return false; el.click(); return true;
      })()`);
      await sleep(1400);
      return ok;
    },
  };
}

function sshFile(localName, remoteBody) {
  const local = path.join(ROOT, localName);
  fs.writeFileSync(local, remoteBody.replace(/\r\n/g, "\n"));
  execSync(`scp -q "${local}" stand:/var/tmp/${localName}`, { encoding: "utf8" });
  const out = execSync(`ssh stand "bash /var/tmp/${localName}; rm -f /var/tmp/${localName}"`, { encoding: "utf8" });
  return out;
}

async function main() {
  const ver = await get("http://127.0.0.1:9222/json/version");
  const ws = new WebSocket(ver.webSocketDebuggerUrl);
  await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
  const browser = new Cdp(ws);
  log("start", { browser: ver.Browser });
  const page = await attachPage(browser);

  try {
    for (const [key, a] of Object.entries(ACCOUNTS)) {
      const r = await page.login(a.login, a.pass);
      log(key + ".login", r);
      await page.shot(`${key}-home.png`);
      check(key + ".version", /0\.7\.28/.test(r.ver || ""), r.ver);
      check(key + ".first", r.active === a.first, { active: r.active, expect: a.first });
      if (a.expectHas) for (const t of a.expectHas) check(key + ".has." + t, r.tabs.includes(t), r.tabs);
      if (a.expectNo) for (const t of a.expectNo) check(key + ".no." + t, !r.tabs.includes(t), r.tabs);
      if (a.expectTabs) {
        const missing = a.expectTabs.filter((t) => !r.tabs.includes(t));
        check(key + ".allTabs", missing.length === 0, { missing, tabs: r.tabs });
      }
      if (r.tabs.includes("Actions")) {
        await page.goTab("Actions");
        const hosts = await page.hosts();
        const folders = await page.folders();
        log(key + ".actions.tree", { hosts, folders });
        await page.shot(`${key}-actions.png`);
        if (key === "dept") {
          // Отдел Б: vm в папке; lab-178 только просмотр без Actions — в дереве Actions не должен быть
          check("dept.actions.no-lab178", !hosts.some((h) => /lab-178|178/i.test(h)), hosts);
        }
      }
      if (r.tabs.includes("History")) {
        await page.goTab("History");
        await page.shot(`${key}-history.png`);
      }
      if (r.tabs.includes("Reports")) {
        await page.goTab("Reports");
        await page.shot(`${key}-reports.png`);
      }
      await page.logout();
    }

    // Снятие права: у Host188 роли убрать Actions, вход lo-host-test — вкладки Actions нет; вернуть
    log("strip.start", "remove actions.view from Host188 role");
    log("strip.out", sshFile("strip-actions.sh", `#!/bin/bash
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
`));
    const host = await page.login("lo-host-test", process.env.LO_PW_LO_HOST_TEST || "");
    log("host.strip.login", host);
    await page.shot("host-no-actions.png");
    check("strip.no-actions", !host.tabs.includes("Actions"), host.tabs);
    check("strip.still-history", host.tabs.includes("History"), host.tabs);
    check("strip.first-not-actions", host.active !== "Actions", host.active);
    await page.logout();
    log("strip.restore", sshFile("restore-actions.sh", `#!/bin/bash
python3 - <<'PY'
import sqlite3
db='/var/lib/linuxops-web/linuxops-web.db'
c=sqlite3.connect(db)
rid='b637869eb7ae4ea48441774f7dd3d997'
j=open('/tmp/lo-role-host188.bak').read()
c.execute('update roles set json=? where id=?',(j,rid)); c.commit(); print('restored')
PY
`));

  } catch (e) {
    log("error", String(e && e.stack || e));
    try { await page.shot("error.png"); } catch (_) {}
  }

  fs.writeFileSync(OUT, JSON.stringify(results, null, 2));
  const failed = results.checks.filter((c) => !c.ok);
  log("summary", { total: results.checks.length, failed: failed.length, fails: failed });
  await browser.send("Target.closeTarget", { targetId: page.targetId }).catch(() => {});
  ws.close();
  if (failed.length) process.exit(2);
}

main().catch((e) => { console.error(e); process.exit(1); });
