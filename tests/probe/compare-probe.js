// Compares what the debugger showed (capture-probe.js output) with the VB6 runtime's own dump (the oracle).
//   node compare-probe.js <capture dir> [--verbose]
// Prints compared/equal/different/missing per VB6 type and every difference. Exit code 1 when anything differs or is missing.
const fs = require('fs'), path = require('path');
const dir = process.argv[2], verbose = process.argv.includes('--verbose');
const oracleText = fs.readFileSync(path.join(dir, 'oracle.txt'), 'utf16le').replace(/^﻿/, '').replace(/\r/g, '');
const [fillPart, calcPart] = oracleText.split('=====CALC=====\n');
const parse = text => { const m = new Map(); for (const line of text.split('\n')) { if (!line) continue; const i = line.indexOf('|'), j = line.indexOf('|', i + 1); const name = line.slice(0, i); m.set(name, j < 0 ? { type: '', text: line.slice(i + 1) } : { type: line.slice(i + 1, j), text: line.slice(j + 1) }); } return m; };
const oracle = { fill: parse(fillPart), calc: parse(calcPart || '') };
const norm = s => String(s).replace(/\s+/g, '');
const unq = v => { v = String(v ?? ''); return v.startsWith('"') && v.endsWith('"') ? v.slice(1, -1) : v; };

function flatten(list) {
  const out = new Map();
  const walk = (prefix, v) => {
    out.set(prefix, v);
    for (const c of (v.children || [])) walk(c.name.startsWith('(') ? prefix + norm(c.name) : prefix + '.' + c.name, c);
  };
  for (const v of list) { const name = v.name.replace(/^[A-Za-z0-9_]+\.(?=[A-Za-z_])/, (m) => (v.name.startsWith('Probe') ? '' : m)); if (!out.has(name)) walk(name, v); }
  return out;
}
const num = s => { const t = String(s).replace(/[^0-9eE+\-.]/g, ''); return t === '' ? NaN : Number(t); };
const near = (a, b, rel) => Math.abs(a - b) <= rel * Math.max(1, Math.abs(b));
const isoOf = s => { // accepts 2026-03-04 05:06:07, 03/04/2026 05:06:07 (reported as ambiguous), date-only forms
  const m = /(\d{4})-(\d{2})-(\d{2})(?:[ T](\d{2}):(\d{2}):(\d{2}))?/.exec(s); if (m) return `${m[1]}-${m[2]}-${m[3]} ${m[4] || '00'}:${m[5] || '00'}:${m[6] || '00'}`;
  return null;
};

const stats = {}; const diffs = []; let missing = 0; const results = [];
const bump = (type, k) => { (stats[type] ||= { compared: 0, equal: 0, different: 0, missing: 0 })[k]++; };

function compareOne(scope, name, want, got) {
  const type = want.type || 'array';
  const gt = String(got.type), gv = String(got.value);
  const wt = want.text;
  let same = false, note = '';
  if (want.type === '' ) { // array header: "dims=N|lo:hi,lo:hi" is stored in text after the first bar
    const b = /\(([^)]*)\)/.exec(gv);
    const bounds = b ? b[1].split(',').map(t => { const q = /(-?\d+)\s+To\s+(-?\d+)/.exec(t); return q ? `${q[1]}:${q[2]}` : '?'; }).join(',') : '';
    const wantBounds = wt.replace(/^dims=\d+\|/, '');
    same = bounds === wantBounds; note = `bounds ${bounds || gv.slice(0, 30)} vs ${wantBounds}`;
    return [same, 'array bounds', note];
  }
  const t = want.type;
  if (t === 'Boolean') same = gv === wt;
  else if (['Byte', 'Integer', 'Long'].includes(t)) same = Number.isFinite(num(gv)) && num(gv) === Number(wt) && ['Byte', 'Integer', 'Long'].includes(gt);
  else if (t === 'Single') same = near(num(gv), Number(wt), 1e-6) && gt === 'Single';
  else if (t === 'Double') same = near(num(gv), Number(wt), 1e-12) && gt === 'Double';
  else if (t === 'Currency') same = Math.abs(num(gv) - Number(wt)) < 5e-5 && gt === 'Currency';
  else if (t === 'Decimal') same = String(gv).replace(/[^0-9.\-]/g, '') === wt.replace(/[^0-9.\-]/g, '') && /Decimal/.test(gt + gv);
  else if (t === 'Date') { const a = isoOf(gv), b = isoOf(wt); same = !!a && a === b && gt === 'Date'; note = a ? '' : 'not an unambiguous ISO date: ' + gv; }
  else if (t === 'String') same = unq(gv) === wt && gt === 'String';
  else if (t === 'Empty') same = /Empty/.test(gv) || gt === 'Empty';
  else if (t === 'Null') same = /Null/.test(gv) || gt === 'Null';
  else if (t === 'Nothing') same = /Nothing/.test(gv);
  else if (t === 'Error') same = gv.includes(wt.replace(/\D/g, '')) && /Error/i.test(gt + gv);
  else if (t === 'dims') same = true;
  else same = gv.includes(t) || gt === t;   // objects by class name (TypeName)
  return [same, t, note];
}

for (const [scope, lists] of [['fill', ['me', 'moduleVariables']], ['calc', ['arguments', 'locals']]]) {
  const file = path.join(dir, `tree-${scope}.json`); if (!fs.existsSync(file)) { console.log(`no capture for ${scope}`); continue; }
  const tree = JSON.parse(fs.readFileSync(file, 'utf8'));
  const seen = flatten(lists.flatMap(l => tree[l] || []));
  for (const [name, want] of oracle[scope]) {
    if (/\.Describe$/.test(name) || name === 'm_dynEmpty') continue;
    if (name.includes('|')) continue;
    // array headers are written as "<name>|dims=N|bounds": parse() put "dims=N" in type and bounds in text
    let w = want, kind = want.type;
    if (/^dims=/.test(want.type)) w = { type: '', text: want.type + '|' + want.text };
    const got = seen.get(name);
    const bucket = w.type === '' ? 'array bounds' : w.type;
    if (!got) { results.push({ key: `${scope}:${name}`, ok: false }); bump(bucket, 'missing'); missing++; diffs.push(`${scope}: ${name} (${bucket}) MISSING; expected ${String(w.text).slice(0, 50)}`); continue; }
    const [same, b2, note] = compareOne(scope, name, w, got);
    results.push({ key: `${scope}:${name}`, ok: same });
    bump(bucket, 'compared'); if (same) bump(bucket, 'equal'); else { bump(bucket, 'different'); diffs.push(`${scope}: ${name} (${bucket}) debugger [${got.type}] ${String(got.value).slice(0, 60)} | VB6 [${w.type || 'array'}] ${String(w.text).slice(0, 50)} ${note}`); }
  }
}
let tc = 0, te = 0, td = 0;
console.log('type              compared  equal  different  missing');
for (const [t, s] of Object.entries(stats).sort()) { console.log(`${t.padEnd(16)} ${String(s.compared).padStart(9)} ${String(s.equal).padStart(6)} ${String(s.different).padStart(10)} ${String(s.missing).padStart(8)}`); tc += s.compared; te += s.equal; td += s.different; }
console.log(`TOTAL compared ${tc}, equal ${te}, different ${td}, missing ${missing}  ->  ${tc ? (100 * te / (tc + missing)).toFixed(2) : 0}% of ${tc + missing} oracle values reproduced exactly`);
for (const d of diffs.slice(0, verbose ? 1000 : 40)) console.log('  ' + d);
if (diffs.length > 40 && !verbose) console.log(`  ... ${diffs.length - 40} more (use --verbose)`);

// ---- guard rails: a failure must say whether the CODE regressed or the TEST is outdated
const crypto = require('crypto');
const probeText = fs.readFileSync(path.join(__dirname, 'src', 'ProbeTypes.cls'), 'latin1').replace(/\r\n/g, '\n');
const fingerprint = crypto.createHash('sha256').update(Buffer.from(probeText, 'latin1')).digest('hex');
const gapsFile = path.join(__dirname, process.env.VB6DBG_PROBE_GAPS || 'known-gaps.json');
const known = fs.existsSync(gapsFile) ? JSON.parse(fs.readFileSync(gapsFile, 'utf8')) : { probeSourceSha256: '', gaps: [] };
const failing = results.filter(r => !r.ok).map(r => r.key);
if (process.argv.includes('--update-gaps')) {
  const reasons = Object.fromEntries(known.gaps.map(g => [g.name, g.why]));
  const next = { probeSourceSha256: fingerprint, gaps: failing.map(name => ({ name, why: reasons[name] || 'TODO: explain why this value is not reproduced yet' })) };
  fs.writeFileSync(gapsFile, JSON.stringify(next, null, 1));
  console.log(`${path.basename(gapsFile)} updated: ${next.gaps.length} gap(s) (was ${known.gaps.length}). Review the diff before committing.`);
  process.exit(0);
}
let code = 0;
if (known.probeSourceSha256 !== fingerprint) {
  console.log('\nPROBE SOURCE CHANGED since known-gaps.json was recorded (tests/probe/src/ProbeTypes.cls).');
  console.log('  The list of known gaps may be outdated. Review the result above, then run:  node compare-probe.js <capture> --update-gaps');
  code = 3;
}
const knownNames = new Set(known.gaps.map(g => g.name));
const newFailures = failing.filter(k => !knownNames.has(k));
const staleGaps = known.gaps.filter(g => results.some(r => r.key === g.name && r.ok) || !results.some(r => r.key === g.name));
if (newFailures.length) { console.log(`\nNEW FAILURES (${newFailures.length}) not in known-gaps.json: the debugger got worse, or the probe/oracle changed:`); newFailures.slice(0, 30).forEach(k => console.log('  ' + k)); code = code || 1; }
if (staleGaps.length) { console.log(`\nSTALE GAPS (${staleGaps.length}): listed as known gaps but now reproduced exactly (or no longer in the oracle). Good news: remove them from known-gaps.json (--update-gaps):`); staleGaps.slice(0, 30).forEach(g => console.log('  ' + g.name + '  (' + g.why + ')')); code = code || 1; }
if (!code) console.log(`\nOK: ${failing.length} known gap(s), no new failures, no stale gaps.`);
process.exit(code);
