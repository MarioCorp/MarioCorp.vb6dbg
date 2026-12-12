// Runs one probe scenario under the debugger and saves everything it shows, plus the VB6 runtime's own dumps (the oracle).
//   node capture-probe.js [outDir]          env: VB6DBG_EXE (default: the installed binary), VB6DBG_PROBE_DIR (folder with the built DLL/PDB)
// The client is VBScript run by the 32-bit script host: it calls Fill() and Calc(...) on a ProbeTypes object, then writes both dumps.
const { spawn, execFileSync } = require('child_process');
const fs = require('fs'), path = require('path');
const ROOT = __dirname;
const OUT = process.argv[2] || path.join(ROOT, 'capture');
const PROBE = process.env.VB6DBG_PROBE_DIR || path.join(ROOT, 'out');
const exe = process.env.VB6DBG_EXE || (process.env.LOCALAPPDATA + '/vb6dbg/current/vb6dbg.exe');
const APP = process.env.VB6DBG_PROBE_APP || 'VB6DBG_PROBE';
const PROBE_NAME = process.env.VB6DBG_PROBE_NAME || 'VB6DBGPROBE';   // VB6DBGPROBEO for the optimized build
const cscript = 'C:/Windows/SysWOW64/cscript.exe';
fs.mkdirSync(OUT, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));
const srcFile = path.join(ROOT, 'src', 'ProbeTypes.cls').replace(/\\/g, '/');
const srcLines = fs.readFileSync(srcFile, 'latin1').split(/\r?\n/);
const lineOf = tag => { const i = srcLines.findIndex(l => l.includes(tag) && !/^\s*'/.test(l)); if (i < 0) throw new Error('marker not found: ' + tag); return i + 1; };
const recycle = () => { try { execFileSync('powershell', ['-NoProfile', '-Command', `(New-Object -ComObject COMAdmin.COMAdminCatalog).ShutdownApplication('${APP}'); Start-Sleep 2`], { stdio: 'ignore' }); } catch { } };

// ---- client
const vbs = `
Dim fso: Set fso = CreateObject("Scripting.FileSystemObject")
Dim o: Set o = CreateObject("${PROBE_NAME}.ProbeTypes")
Dim d
Do Until fso.FileExists("${OUT.replace(/\\/g, '/')}/go.txt"): WScript.Sleep 200: Loop
d = o.RunAll()
Dim f: Set f = fso.CreateTextFile("${OUT.replace(/\\/g, '/')}/oracle.txt", True, True): f.Write d: f.Close
`;
const vbsFile = path.join(OUT, 'client.vbs');
fs.writeFileSync(vbsFile, vbs);

// ---- MCP plumbing
const p = spawn(exe, ['serve', '--mcp'], { stdio: ['pipe', 'pipe', 'pipe'] });
let buf = '', id = 0; const waiters = new Map();
p.stdout.on('data', d => { buf += d; let i; while ((i = buf.indexOf('\n')) >= 0) { const line = buf.slice(0, i); buf = buf.slice(i + 1); if (!line.trim()) continue; const m = JSON.parse(line); if (m.id && waiters.has(m.id)) { waiters.get(m.id)(m); waiters.delete(m.id); } } });
const call = (method, params, ms = 120000) => new Promise((res, rej) => { const i = ++id; waiters.set(i, res); p.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n'); setTimeout(() => rej(new Error('timeout ' + method)), ms); });
const tool = async (name, args, ms) => { const r = await call('tools/call', { name, arguments: args }, ms); const t = r.result?.content?.[0]?.text; return r.result?.isError ? { error: t } : JSON.parse(t); };
const save = (name, obj) => fs.writeFileSync(path.join(OUT, name), JSON.stringify(obj, null, 1));

(async () => {
  let client;
  try {
    const init = await call('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'capture-probe', version: '1' } });
    console.log('vb6dbg ' + init.result.serverInfo.version);
    recycle();
    const st = await tool('vb6_debug_start', { comPlusApplication: APP, component: PROBE_NAME + '.dll', symbolSearchPath: PROBE, timeoutSec: 120, maxStopSeconds: 300 });
    save('start.json', st);
    const bp = await tool('vb6_debug_set_breakpoints', { file: srcFile, lines: [lineOf('MARKER_FILL'), lineOf('MARKER_CALC')] });
    save('breakpoints.json', bp);
    try { fs.unlinkSync(path.join(OUT, 'go.txt')); } catch { }
    client = spawn(cscript, ['//nologo', vbsFile], { stdio: 'ignore' });
    // the call must not start before the debugger is attached and the breakpoints are patched
    let ready = false;
    for (let i = 0; i < 120 && !ready; i++) {
      await sleep(500);
      const s = await tool('vb6_debug_status', {}); const st = s.status ?? s;
      ready = st.attached === true && (st.breakpoints || []).length > 0 && st.breakpoints.every(b => b.state === 'Enabled');
    }
    console.log('breakpoints enabled: ' + ready);
    fs.writeFileSync(path.join(OUT, 'go.txt'), 'go');
    for (const tag of ['fill', 'calc']) {
      const stop = await tool('vb6_debug_wait_for_stop', { timeoutSec: 120, maxFrames: 8 }, 150000);
      save(`stop-${tag}.json`, stop);
      console.log(`${tag}: ${stop.outcome} ${stop.snapshot?.frames?.[0]?.name} line ${stop.snapshot?.frames?.[0]?.line}`);
      if (stop.outcome !== 'stopped') break;
      // everything shown for Me, arguments and locals, fully expanded (arrays and objects included)
      const snap = stop.snapshot; const tree = {};
      const expand = async (ref, depth) => {
        if (!ref || depth > 4) return undefined;
        const r = await tool('vb6_debug_variables', { variablesReference: ref });
        const list = r.variables ?? r; const out = [];
        for (const v of list) out.push({ name: v.name, type: v.type, value: v.value, address: v.address, rawBytes: v.rawBytes, children: v.variablesReference ? await expand(v.variablesReference, depth + 1) : undefined });
        return out;
      };
      for (const k of ['me', 'arguments', 'locals', 'moduleVariables']) {
        tree[k] = [];
        for (const v of (snap[k] ?? [])) tree[k].push({ name: v.name, type: v.type, value: v.value, address: v.address, rawBytes: v.rawBytes, children: v.variablesReference ? await expand(v.variablesReference, 0) : undefined });
      }
      save(`tree-${tag}.json`, tree);
      if (tag === 'fill' && process.env.VB6DBG_PROBE_EXPLORE) {
        const pid = String(await (async () => { const s = await tool('vb6_debug_status', {}); return (s.status ?? s).pid; })());
        for (const member of process.env.VB6DBG_PROBE_EXPLORE.split(',')) {
          const entry = (tree.me || []).find(m => m.name === member); const addr = /0x([0-9A-F]+)/i.exec(String(entry?.value || ''))?.[1];
          if (!addr) { console.log('explore: no address for ' + member); continue; }
          try { fs.writeFileSync(path.join(OUT, `explore-${member}.txt`), execFileSync('python', [path.join(ROOT, 'explore-object.py'), pid, addr, process.env.VB6DBG_PROBE_EXPLORE_DEPTH || '2'], { encoding: 'utf8' })); console.log('explored ' + member + ' at 0x' + addr); } catch (e) { console.log('explore failed: ' + e.message.slice(0, 100)); }
        }
      }
      if (tag === 'calc' && process.env.VB6DBG_PROBE_IMAGEDUMP) {
        const st = await tool('vb6_debug_status', {}); const status = st.status ?? st;
        const mod = (status.modules || []).find(m => /VB6DBGPROBE\.dll$/i.test(m.path));
        if (mod) try { execFileSync('python', [path.join(ROOT, 'read-memory.py'), String(status.pid), mod.baseAddress.replace('0x', ''), String(0x20000), path.join(OUT, 'image-calc.bin')]); fs.writeFileSync(path.join(OUT, 'image-base.txt'), mod.baseAddress); console.log('image dumped at ' + mod.baseAddress); } catch (e) { console.log('image dump failed ' + e.message.slice(0, 80)); }
      }
      if (tag === 'calc' && process.env.VB6DBG_PROBE_MEMDUMP) {
        const meLocal = (tree.locals || []).find(l => l.name === 'Me'); const meAddr = /0x([0-9A-F]+)/i.exec(String(meLocal?.value || ''))?.[1];
        const frameAddr = (tree.locals || []).map(l => l.address).filter(Boolean)[0];
        if (meAddr) try { execFileSync('python', [path.join(ROOT, 'read-memory.py'), String(((await tool('vb6_debug_status', {})).status ?? {}).pid ?? (await (async () => { const s = await tool('vb6_debug_status', {}); return (s.status ?? s).pid; })())), meAddr, '4096', path.join(OUT, 'instance-calc.bin')]); console.log('calc instance dumped at 0x' + meAddr); } catch (e) { console.log('calc memdump failed ' + e.message.slice(0, 80)); }
      }
      if (tag === 'fill' && process.env.VB6DBG_PROBE_MEMDUMP && snap.me?.[0]?.address) {
        const base = (BigInt(snap.me[0].address) - 0x34n).toString(16);
        try { console.log(execFileSync('python', [path.join(ROOT, 'read-memory.py'), String(await (async () => { const s = await tool('vb6_debug_status', {}); return (s.status ?? s).pid; })()), base, '4096', path.join(OUT, 'instance.bin')], { encoding: 'utf8' }).trim() + ' at 0x' + base); } catch (e) { console.log('memdump failed: ' + e.message.slice(0, 120)); }
      }
      await tool('vb6_debug_continue', {});
    }
    await tool('vb6_debug_clear_breakpoints', {}); await tool('vb6_debug_stop', {});
    if (client.exitCode === null) await Promise.race([new Promise(r => client.on('exit', r)), sleep(60000)]);
    recycle();
    console.log('captured to ' + OUT);
  } catch (e) { console.log('FAIL ' + (e.stack || e.message).split('\n').slice(0, 3).join(' | ')); try { await tool('vb6_debug_stop', {}); } catch { } recycle(); }
  finally { try { p.stdin.end(); } catch { } setTimeout(() => { try { p.kill(); } catch { } process.exit(0); }, 800); }
})();
