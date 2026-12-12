'use strict';
// Live regression scenarios for the vb6dbg MCP server against a real COM+ surrogate.
//
//   node tools/verify-live-scenarios.js              trace, conditionFalse, twoHits
//   node tools/verify-live-scenarios.js trace        one scenario
//   node tools/verify-live-scenarios.js abruptKill   DESTRUCTIVE, opt-in (see below)
//
// Scenarios:
//   trace          a non-stopping logpoint records values and never freezes the call
//   conditionFalse a false breakpoint condition never stops the target
//   twoHits        a true condition stops, continue releases, and the breakpoint re-arms for a second call
//   abruptKill     kills the adapter while the target is stopped, then calls the component with no debugger.
//                  It documents what an abrupt adapter exit leaves behind: the INT3 patches stay in the
//                  surrogate, so calls through that line fail until the COM+ application is recycled. It
//                  recycles the application at the end. Never part of the default run.
//
// Each scenario recycles the COM+ application first (the debugger binds only to a surrogate created after
// the session starts) and then lets a 32-bit client activate it. Run it only against a development
// application you may restart.
//
// Required environment variables:
//   VB6_VERIFY_SOURCE, VB6_VERIFY_LINE, VB6_VERIFY_APP, VB6_VERIFY_SYMBOLS   as in verify-mcp-live.js
//   VB6_VERIFY_COMPONENT   component DLL name
//   VB6_HOLD_PROGID, VB6_HOLD_METHOD   the client call that reaches the line (see hold-com-client.vbs)
//   VB6_VERIFY_EXPR        an expression valid at the line (traced, and used to build the conditions)
//   VB6_VERIFY_EXPR_VALUE  its VB6 literal value at the stop, for example "" or 0 or "abc"
// Optional: VB6_VERIFY_ADAPTER (default tools\vb6dbg-vscode\bin\vb6dbg.exe)

const { spawn, execSync } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

function required(name) {
    const value = process.env[name];
    if (!value) { console.error(`Set ${name} (see the header of this script)`); process.exit(2); }
    return value;
}
const src = required('VB6_VERIFY_SOURCE');
const line = Number(required('VB6_VERIFY_LINE'));
const app = required('VB6_VERIFY_APP');
const symbols = required('VB6_VERIFY_SYMBOLS');
const component = required('VB6_VERIFY_COMPONENT');
const expr = required('VB6_VERIFY_EXPR');
const exprValue = required('VB6_VERIFY_EXPR_VALUE');
required('VB6_HOLD_PROGID'); required('VB6_HOLD_METHOD');
const exe = process.env.VB6_VERIFY_ADAPTER || path.join(__dirname, 'vb6dbg-vscode', 'bin', 'vb6dbg.exe');
const holdVbs = path.join(__dirname, 'hold-com-client.vbs');
const cscript = path.join(process.env.SystemRoot || 'C:\\Windows', 'SysWOW64', 'cscript.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'vb6dbg-scenarios-'));

const sleep = ms => new Promise(r => setTimeout(r, ms));
const only = process.argv[2];
let failures = 0;
const check = (ok, msg) => { console.log(`   ${ok ? 'PASS' : 'FAIL'}  ${msg}`); if (!ok) failures++; return ok; };
const oneLine = text => text.replace(/\s+/g, ' ').trim();

function recycleApp() {
    const name = app.replace(/'/g, "''");
    execSync(`powershell -NoProfile -Command "$c = New-Object -ComObject COMAdmin.COMAdminCatalog; $c.ShutdownApplication('${name}')"`, { stdio: 'ignore' });
}
function pidAlive(pid) {
    try { return execSync(`tasklist /FI "PID eq ${pid}" /NH`, { encoding: 'utf8' }).includes(String(pid)); } catch { return false; }
}

function startClient(tag) {
    const ready = path.join(work, `c-${tag}.ready`), trigger = path.join(work, `c-${tag}.trigger`);
    const proc = spawn(cscript, ['//nologo', holdVbs], {
        env: { ...process.env, VB6_HOLD_READY: ready, VB6_HOLD_TRIGGER: trigger },
        stdio: ['ignore', 'pipe', 'pipe'],
    });
    const c = { proc, out: '', exited: null };
    proc.stdout.on('data', d => c.out += d); proc.stderr.on('data', d => c.out += d);
    proc.on('exit', code => c.exited = code);
    c.waitReady = async () => { for (let i = 0; i < 300 && !fs.existsSync(ready); i++) await sleep(100); return fs.existsSync(ready); };
    c.fire = () => fs.writeFileSync(trigger, 'go');
    c.waitExit = async ms => { for (let i = 0; i < ms / 100 && c.exited === null; i++) await sleep(100); return c.exited; };
    return c;
}

function startServer(tag) {
    const trace = path.join(work, `trace-${tag}.log`);
    const server = spawn(exe, ['serve', '--mcp'], { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, VB6DBG_TRACE_FILE: trace } });
    server.stderr.on('data', () => { });
    let buf = '', id = 1; const waiting = new Map();
    server.stdout.on('data', d => {
        buf += d; let i;
        while ((i = buf.indexOf('\n')) >= 0) {
            const text = buf.slice(0, i).trim(); buf = buf.slice(i + 1);
            if (!text) continue;
            try { const m = JSON.parse(text); if (m.id != null && waiting.has(m.id)) { waiting.get(m.id)(m); waiting.delete(m.id); } } catch { }
        }
    });
    const rpc = (method, params, ms = 30000) => new Promise((res, rej) => {
        const i = id++; waiting.set(i, res);
        server.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n');
        setTimeout(() => { if (waiting.delete(i)) rej(new Error(`timeout ${method}`)); }, ms);
    });
    const tool = async (name, args = {}, ms = 30000) => {
        const r = await rpc('tools/call', { name, arguments: args }, ms);
        const text = r.error ? JSON.stringify(r.error) : (r.result.content || []).map(c => c.text).join('\n');
        let json; try { json = JSON.parse(text); } catch { }
        return { isError: !!r.error || !!r.result?.isError, text, json };
    };
    return { server, rpc, tool, trace };
}

async function openSession(tag, setup) {
    recycleApp(); await sleep(4000);
    const s = startServer(tag);
    await s.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'verify-live-scenarios', version: '1' } });
    s.server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');
    await setup(s.tool);
    s.client = startClient(`${tag}-1`);
    check(await s.client.waitReady(), 'client created the object');
    const start = await s.tool('vb6_debug_start', { comPlusApplication: app, component, symbolSearchPath: symbols, timeoutSec: 120 }, 60000);
    check(start.json?.started === true, 'session started');
    let st;
    for (let i = 0; i < 90; i++) { st = await s.tool('vb6_debug_status'); if (st.json?.replayDrained) break; await sleep(1000); }
    check(st.json?.replayDrained === true, `replay drained (${st.json?.state})`);
    return s;
}
async function closeSession(s) {
    try { await s.tool('vb6_debug_continue', {}, 8000); } catch { }
    try { await s.tool('vb6_debug_stop', {}, 15000); } catch { }
    await sleep(500);
    try { s.server.stdin.end(); s.server.kill(); } catch { }
}

const scenarios = {
    async trace() {
        const s = await openSession('trace', t => t('vb6_debug_trace', { file: src, lines: [line], expressions: [expr] }));
        s.client.fire();
        const code = await s.client.waitExit(20000);
        check(code === 0 && /result/.test(s.client.out), `client call finished without stopping (exit ${code}): ${oneLine(s.client.out).slice(-70)}`);
        const tr = await s.tool('vb6_debug_trace_read', {});
        console.log('   trace_read:', oneLine(tr.text).slice(0, 240));
        check(!tr.isError && (tr.json?.count ?? 0) >= 1, 'trace entry recorded');
        const st = await s.tool('vb6_debug_status');
        check(st.json?.state !== 'stopped', `target never stopped (state ${st.json?.state})`);
        await closeSession(s);
    },

    async conditionFalse() {
        const never = exprValue.startsWith('"') ? '"__vb6dbg_never__"' : `${exprValue}9`;
        const s = await openSession('condf', t => t('vb6_debug_set_breakpoints', { file: src, lines: [line], condition: `${expr} = ${never}` }));
        s.client.fire();
        const stop = await s.tool('vb6_debug_wait_for_stop', { timeoutSec: 8 }, 30000);
        check(stop.json?.outcome === 'timeout', `did not stop on a false condition (outcome ${stop.json?.outcome})`);
        const code = await s.client.waitExit(15000);
        check(code === 0, `client completed unfrozen (exit ${code})`);
        await closeSession(s);
    },

    async twoHits() {
        const s = await openSession('two', t => t('vb6_debug_set_breakpoints', { file: src, lines: [line], condition: `${expr} = ${exprValue}` }));
        const c2 = startClient('two-2'); check(await c2.waitReady(), 'second client ready');
        s.client.fire();
        const first = await s.tool('vb6_debug_wait_for_stop', { timeoutSec: 30 }, 60000);
        check(first.json?.outcome === 'stopped', `first hit stopped on a true condition (outcome ${first.json?.outcome})`);
        const seq = (await s.tool('vb6_debug_status')).json?.stopSequence ?? 0;
        check((await s.tool('vb6_debug_continue')).isError === false, 'continue');
        check((await s.client.waitExit(15000)) === 0, 'first client completed');
        c2.fire();
        const second = await s.tool('vb6_debug_wait_for_stop', { timeoutSec: 30, afterStopSequence: seq }, 60000);
        check(second.json?.outcome === 'stopped' && new RegExp(`"line":\\s*${line}\\b`).test(second.text), `second hit stopped again at line ${line} (breakpoint re-armed)`);
        await closeSession(s);
        check((await c2.waitExit(15000)) === 0, 'second client completed');
    },

    async abruptKill() {
        const s = await openSession('kill', t => t('vb6_debug_set_breakpoints', { file: src, lines: [line] }));
        const surrogate = (await s.tool('vb6_debug_status')).json?.pid;
        s.client.fire();
        const stop = await s.tool('vb6_debug_wait_for_stop', { timeoutSec: 30 }, 60000);
        check(stop.json?.outcome === 'stopped', 'target stopped at the patched line');
        execSync(`taskkill /F /T /PID ${s.server.pid}`, { stdio: 'ignore' });
        console.log(`   adapter killed while stopped; surrogate pid ${surrogate}`);
        const code1 = await s.client.waitExit(20000);
        await sleep(1500);
        console.log(`   frozen client after the kill: exit=${code1} output=${oneLine(s.client.out).slice(-100)}`);
        console.log(`   surrogate alive after the kill: ${pidAlive(surrogate)}`);
        const c2 = startClient('kill-2');
        const ready = await c2.waitReady(); c2.fire();
        const code2 = await c2.waitExit(30000);
        console.log(`   second call, no debugger: ready=${ready} exit=${code2} output=${oneLine(c2.out).slice(-140)}`);
        console.log(`   surrogate alive after the second call: ${pidAlive(surrogate)}`);
        check(true, 'observation recorded (see lines above); recycling the application');
        recycleApp();
    },
};

(async () => {
    for (const [name, fn] of Object.entries(scenarios)) {
        if (only ? only !== name : name === 'abruptKill') continue;
        console.log(`\n=== ${name}`);
        try { await fn(); } catch (e) { check(false, `${name} failed: ${e.message}`); }
    }
    console.log(`\nworking dir: ${work}`);
    console.log(failures ? `SCENARIOS: ${failures} FAILED` : 'SCENARIOS: ALL PASSED');
    process.exit(failures ? 1 : 0);
})();
