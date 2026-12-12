// Live proof of the patch repair: arm breakpoints in the probe, kill the debugger abruptly (the target keeps its INT3 patches),
// run `vb6dbg repair`, and only then let the call run. The call must complete (an unrepaired INT3 would crash the surrogate).
//   node kill-adapter-test.js      env: VB6DBG_EXE, VB6DBG_PROBE_DIR (as capture-probe.js)
const { spawn, execFileSync } = require('child_process');
const fs = require('fs'), path = require('path'), os = require('os');
const ROOT = __dirname, OUT = fs.mkdtempSync(path.join(os.tmpdir(), 'vb6dbg-kill-'));
const exe = process.env.VB6DBG_EXE || (process.env.LOCALAPPDATA + '/vb6dbg/current/vb6dbg.exe');
const PROBE = process.env.VB6DBG_PROBE_DIR || path.join(ROOT, 'out');
const sleep = ms => new Promise(r => setTimeout(r, ms));
const srcFile = path.join(ROOT, 'src', 'ProbeTypes.cls').replace(/\\/g, '/');
const lines = fs.readFileSync(srcFile, 'latin1').split(/\r?\n/);
const markerLine = lines.findIndex(l => l.includes('MARKER_FILL') && !/^\s*'/.test(l)) + 1;
const recycle = () => { try { execFileSync('powershell', ['-NoProfile', '-Command', "(New-Object -ComObject COMAdmin.COMAdminCatalog).ShutdownApplication('VB6DBG_PROBE'); Start-Sleep 2"], { stdio: 'ignore' }); } catch { } };
const go = path.join(OUT, 'go.txt'), done = path.join(OUT, 'done.txt');
fs.writeFileSync(path.join(OUT, 'client.vbs'), `
Dim fso: Set fso = CreateObject("Scripting.FileSystemObject")
Dim o: Set o = CreateObject("VB6DBGPROBE.ProbeTypes")
Do Until fso.FileExists("${go.replace(/\\/g, '/')}"): WScript.Sleep 200: Loop
Dim d: d = o.RunAll()
Dim f: Set f = fso.CreateTextFile("${done.replace(/\\/g, '/')}", True): f.Write "completed " & Len(d): f.Close
`);
const p = spawn(exe, ['serve', '--mcp'], { stdio: ['pipe', 'pipe', 'pipe'] });
let buf = '', id = 0; const waiters = new Map();
p.stdout.on('data', d => { buf += d; let i; while ((i = buf.indexOf('\n')) >= 0) { const line = buf.slice(0, i); buf = buf.slice(i + 1); if (!line.trim()) continue; const m = JSON.parse(line); if (m.id && waiters.has(m.id)) { waiters.get(m.id)(m); waiters.delete(m.id); } } });
const call = (method, params, ms = 120000) => new Promise((res, rej) => { const i = ++id; waiters.set(i, res); p.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n'); setTimeout(() => rej(new Error('timeout ' + method)), ms); });
const tool = async (name, args) => { const r = await call('tools/call', { name, arguments: args }); const t = r.result?.content?.[0]?.text; return r.result?.isError ? { error: t } : JSON.parse(t); };
(async () => {
  let ok = false;
  try {
    await call('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'kill-test', version: '1' } });
    recycle();
    await tool('vb6_debug_start', { comPlusApplication: 'VB6DBG_PROBE', component: 'VB6DBGPROBE.dll', symbolSearchPath: PROBE, timeoutSec: 120, maxStopSeconds: 300 });
    await tool('vb6_debug_set_breakpoints', { file: srcFile, lines: [markerLine] });
    const client = spawn('C:/Windows/SysWOW64/cscript.exe', ['//nologo', path.join(OUT, 'client.vbs')], { stdio: 'ignore' });
    let pid = 0;
    for (let i = 0; i < 120; i++) { await sleep(500); const s = await tool('vb6_debug_status', {}); const st = s.status ?? s; pid = st.pid; if (st.attached && (st.breakpoints || []).length && st.breakpoints.every(b => b.state === 'Enabled')) break; }
    console.log('breakpoint armed in surrogate pid ' + pid + '; killing the debugger now (taskkill /F)');
    execFileSync('taskkill', ['/F', '/PID', String(p.pid)], { stdio: 'ignore' });
    await sleep(2000);
    console.log('journals present: ' + fs.readdirSync(path.join(process.env.LOCALAPPDATA, 'vb6dbg', 'patches')).filter(f => f.startsWith(pid + '-')).join(', '));
    if (process.env.SKIP_REPAIR) console.log('repair SKIPPED (control run: the call is expected to fail)');
    else console.log('repair: ' + execFileSync(exe, ['repair', '--pid', String(pid)], { encoding: 'utf8' }).trim());
    fs.writeFileSync(go, 'go');
    for (let i = 0; i < 60 && !fs.existsSync(done); i++) await sleep(500);
    ok = fs.existsSync(done);
    console.log(ok ? 'RESULT: PASSED, the call completed after the repair (' + fs.readFileSync(done, 'utf8') + ')' : 'RESULT: FAILED, the call did not complete (the surrogate probably crashed on an unrepaired INT3)');
    try { client.kill(); } catch { }
  } catch (e) { console.log('ERROR ' + e.message); }
  recycle(); process.exit(ok ? 0 : 1);
})();
