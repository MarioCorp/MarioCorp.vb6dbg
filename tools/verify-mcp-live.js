'use strict';
// Live end-to-end check of the MCP server against a real COM+ surrogate.
//
// Drives `vb6dbg serve --mcp` the way an MCP client would: preflight, breakpoint before the
// session, start, trigger a client call, wait_for_stop, Step Over, evaluate, continue, stop.
// It asserts each step, prints timings, and always resumes and detaches (a stopped target
// freezes the whole COM+ process). Exit code 0 = all checks passed.
//
// Required environment variables:
//   VB6_VERIFY_SOURCE   absolute path of a VB6 .cls/.bas file
//   VB6_VERIFY_LINE     line with code to break on
//   VB6_VERIFY_APP      COM+ application name hosting the component
//   VB6_VERIFY_SYMBOLS  folder with the deployed DLL and its PDB
//   VB6_HOLD_PROGID     ProgID the client creates (see hold-com-client.vbs)
//   VB6_HOLD_METHOD     method the client calls after the trigger (it must reach the line)
// Optional:
//   VB6_VERIFY_COMPONENT  component DLL name (inferred from the source otherwise)
//   VB6_VERIFY_EVAL       expression to evaluate at the stop (e.g. Me.m_sName)
//   VB6_VERIFY_ADAPTER    path of vb6dbg.exe (default tools\vb6dbg-vscode\bin\vb6dbg.exe)
//   VB6_VERIFY_TRACE      adapter trace file (sets VB6DBG_TRACE_FILE); default next to this script's temp dir
//   VB6_VERIFY_STOP_TIMEOUT  seconds to wait for the stop (default 90)
//
// The COM+ application must NOT have a surrogate running when this starts: the debugger binds only
// to a surrogate created after the session starts. The client activates it.

const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

function required(name) {
    const value = process.env[name];
    if (!value) { console.error(`Set ${name} (see the header of this script)`); process.exit(2); }
    return value;
}
const source = required('VB6_VERIFY_SOURCE');
const line = Number(required('VB6_VERIFY_LINE'));
const app = required('VB6_VERIFY_APP');
const symbols = required('VB6_VERIFY_SYMBOLS');
required('VB6_HOLD_PROGID'); required('VB6_HOLD_METHOD');
const component = process.env.VB6_VERIFY_COMPONENT || undefined;
const evalExpression = process.env.VB6_VERIFY_EVAL || '';
const stopTimeout = Number(process.env.VB6_VERIFY_STOP_TIMEOUT || 90);
const adapter = process.env.VB6_VERIFY_ADAPTER || path.join(__dirname, 'vb6dbg-vscode', 'bin', 'vb6dbg.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'vb6dbg-mcp-live-'));
const tracePath = process.env.VB6_VERIFY_TRACE || path.join(work, 'adapter-trace.log');
const ready = path.join(work, 'client.ready');
const trigger = path.join(work, 'client.trigger');
const cscript = path.join(process.env.SystemRoot || 'C:\\Windows', 'SysWOW64', 'cscript.exe');

const t0 = Date.now();
const log = (...a) => console.log(`[${((Date.now() - t0) / 1000).toFixed(1)}s]`, ...a);
const sleep = ms => new Promise(r => setTimeout(r, ms));
let failures = 0;
function check(ok, message) {
    console.log(`   ${ok ? 'PASS' : 'FAIL'}  ${message}`);
    if (!ok) failures++;
    return ok;
}

const server = spawn(adapter, ['serve', '--mcp', '--journal', path.join(work, 'journal.json')], {
    stdio: ['pipe', 'pipe', 'pipe'],
    env: { ...process.env, VB6DBG_TRACE_FILE: tracePath },
});
server.stderr.on('data', d => fs.appendFileSync(path.join(work, 'server-stderr.txt'), d));
let buffer = '', nextId = 1;
const waiting = new Map();
server.stdout.on('data', chunk => {
    buffer += chunk;
    let i;
    while ((i = buffer.indexOf('\n')) >= 0) {
        const text = buffer.slice(0, i).trim(); buffer = buffer.slice(i + 1);
        if (!text) continue;
        try {
            const message = JSON.parse(text);
            if (message.id != null && waiting.has(message.id)) { waiting.get(message.id)(message); waiting.delete(message.id); }
        } catch { /* ignore non-JSON noise */ }
    }
});
function rpc(method, params, timeoutMs = 30000) {
    const id = nextId++;
    server.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    return new Promise((resolve, reject) => {
        waiting.set(id, resolve);
        setTimeout(() => { if (waiting.delete(id)) reject(new Error(`no answer to ${method} within ${timeoutMs / 1000}s`)); }, timeoutMs);
    });
}
async function tool(name, args = {}, timeoutMs = 30000) {
    const started = Date.now();
    const response = await rpc('tools/call', { name, arguments: args }, timeoutMs);
    const text = response.error ? JSON.stringify(response.error) : (response.result.content || []).map(c => c.text).join('\n');
    let json; try { json = JSON.parse(text); } catch { /* plain text */ }
    return { isError: !!response.error || !!response.result?.isError, text, json, ms: Date.now() - started };
}
const brief = (r, n = 300) => `${r.isError ? 'ERROR ' : ''}(${r.ms}ms) ${r.text.replace(/\s+/g, ' ').slice(0, n)}`;
const firstLine = r => { const m = /"line":\s*(\d+)/.exec(r.text); return m ? Number(m[1]) : null; };

let client;
let clientOutputBuffer = '';
const clientOutputText = () => clientOutputBuffer;
async function main() {
    const init = await rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'verify-mcp-live', version: '1' } });
    server.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');
    check(!!init.result?.serverInfo, `initialize: ${JSON.stringify(init.result?.serverInfo)}`);
    const list = await rpc('tools/list', {});
    check((list.result?.tools?.length ?? 0) >= 16, `tools/list: ${list.result?.tools?.length} tools`);

    const doctor = await tool('vb6_debug_doctor', { sourceFile: source, line, symbolSearchPath: symbols, comPlusApplication: app, component });
    check(!doctor.isError && /ready/.test(doctor.text), `doctor: ${(doctor.json?.verdict) ?? brief(doctor)} (${doctor.ms}ms)`);

    const bps = await tool('vb6_debug_set_breakpoints', { file: source, lines: [line] });
    check(!bps.isError, `set_breakpoints before the session: ${brief(bps, 160)}`);

    client = spawn(cscript, ['//nologo', path.join(__dirname, 'hold-com-client.vbs')], {
        env: { ...process.env, VB6_HOLD_READY: ready, VB6_HOLD_TRIGGER: trigger },
        stdio: ['ignore', 'pipe', 'pipe'],
    });
    client.stdout.on('data', d => clientOutputBuffer += d); client.stderr.on('data', d => clientOutputBuffer += d);
    for (let i = 0; i < 300 && !fs.existsSync(ready); i++) await sleep(100);
    check(fs.existsSync(ready), `client created the object (activated the surrogate): ${clientOutputBuffer.trim()}`);

    const start = await tool('vb6_debug_start', { comPlusApplication: app, component, symbolSearchPath: symbols, timeoutSec: 120 }, 60000);
    check(!start.isError && start.json?.started === true, `start: ${brief(start, 200)}`);

    let status;
    for (let i = 0; i < 90; i++) {
        status = await tool('vb6_debug_status', {}, 15000);
        if (status.json?.replayDrained) break;
        await sleep(2000);
    }
    check(status?.json?.replayDrained === true, `attach replay drained (state ${status?.json?.state}, ${((Date.now() - t0) / 1000).toFixed(0)}s since start)`);

    fs.writeFileSync(trigger, 'go');
    const stop = await tool('vb6_debug_wait_for_stop', { timeoutSec: stopTimeout }, (stopTimeout + 30) * 1000);
    log('wait_for_stop:', brief(stop, 500));
    check(!stop.isError && stop.json?.outcome === 'stopped', `wait_for_stop outcome: ${stop.json?.outcome ?? 'none'}`);
    check(firstLine(stop) === line, `top frame is at line ${line} (got ${firstLine(stop)})`);

    if (!stop.isError) {
        const step = await tool('vb6_debug_step', { kind: 'over' }, 90000);
        log('step over:', brief(step, 400));
        const after = firstLine(step);
        check(!step.isError && after !== null && after > line, `Step Over advanced past line ${line} (now ${after})`);

        if (evalExpression) {
            const frameMatch = /"id":\s*(\d+)/.exec(step.text) || /"frameId":\s*(\d+)/.exec(step.text);
            const evaluated = await tool('vb6_debug_evaluate', { expression: evalExpression, frameId: frameMatch ? Number(frameMatch[1]) : 1000 });
            check(!evaluated.isError, `evaluate ${evalExpression}: ${brief(evaluated, 160)}`);
        }
    }
}

(async () => {
    try { await main(); }
    catch (e) { check(false, `unexpected failure: ${e.message}`); }
    finally {
        try { const c = await tool('vb6_debug_continue', {}, 20000); log('continue:', brief(c, 120)); } catch (e) { log('continue failed:', e.message); }
        await sleep(1000);
        try { const s = await tool('vb6_debug_stop', {}, 30000); check(!s.isError && s.json?.detached !== false, `stop: ${brief(s, 160)}`); } catch (e) { check(false, `stop failed: ${e.message}`); }
        // The in-flight COM call must complete once the target is released: this is what "detach leaves the
        // surrogate usable" means for a call that was frozen at the breakpoint.
        if (client) {
            for (let i = 0; i < 150 && client.exitCode === null; i++) await sleep(100);
            check(client.exitCode === 0 && /result/i.test(clientOutputText()), `client call completed after detach (exit ${client.exitCode}): ${clientOutputText().replace(/\s+/g, ' ').slice(-120)}`);
            if (client.exitCode === null) { try { client.kill(); } catch { } }
        }
        server.stdin.end(); await sleep(500); try { server.kill(); } catch { }
        console.log(`\nadapter trace: ${tracePath}\nworking dir:   ${work}`);
        console.log(failures === 0 ? 'MCP LIVE CHECK: ALL PASSED' : `MCP LIVE CHECK: ${failures} FAILED`);
        process.exit(failures === 0 ? 0 : 1);
    }
})();
