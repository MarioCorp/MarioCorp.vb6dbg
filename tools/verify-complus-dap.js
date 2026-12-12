'use strict';

const fs = require('fs');
const { spawn, spawnSync } = require('child_process');

const path = require('path');

function required(name, description) {
    const value = process.env[name];
    if (!value) {
        console.error(`Set ${name}: ${description}`);
        process.exit(2);
    }
    return value;
}

// Required: the component under test, its source, and where the deployed DLL/PDB live.
const component = process.env.VB6_VERIFY_COMPONENT || '';
const sourcePath = required('VB6_VERIFY_SOURCE', 'absolute path of a VB6 .cls/.bas file with the breakpoint line');
const comPlusApplication = required('VB6_VERIFY_APP', 'COM+ application name that hosts the component');
const symbolSearchPath = required('VB6_VERIFY_SYMBOLS', 'folder holding the deployed DLL and its matching PDB');
const sourceFileMap = process.env.VB6_VERIFY_SOURCE_MAP ? JSON.parse(process.env.VB6_VERIFY_SOURCE_MAP) : undefined;
const sourceLine = Number(required('VB6_VERIFY_LINE', 'line number of the breakpoint'));
const method = required('VB6_VERIFY_METHOD', 'procedure name expected in the top stack frame');
const expectedLocals = (process.env.VB6_VERIFY_LOCALS || '')
    .split(',').map(value => value.trim()).filter(Boolean);
// The client script calls the component: see tools\hold-com-client.vbs for the VB6_HOLD_* variables it reads.
const clientScript = process.env.VB6_VERIFY_CLIENT || path.join(__dirname, 'hold-com-client.vbs');
const repoRoot = path.resolve(__dirname, '..');
const gate = process.env.VB6_VERIFY_GATE || path.join(require('os').tmpdir(), `vb6dbg-node-${process.pid}`);
const readyPath = `${gate}.ready`;
const triggerPath = `${gate}.trigger`;
const journal = process.env.VB6_VERIFY_JOURNAL || path.join(repoRoot, 'live-dap-node.log');
const adapter = process.env.VB6_VERIFY_ADAPTER || path.join(__dirname, 'vb6dbg-vscode', 'bin', 'vb6dbg.exe');
const tracePath = process.env.VB6_VERIFY_TRACE || path.join(repoRoot, 'node-dap-trace.log');
const launchMode = process.env.VB6_VERIFY_LAUNCH === '1';
const explicitPidMode = process.env.VB6_VERIFY_EXPLICIT_PID === '1';
const activationMode = process.env.VB6_VERIFY_ACTIVATE_AFTER_ATTACH === '1';
const configuredPid = Number(process.env.VB6_VERIFY_PID || 0);
const clientReadyTimeoutMs = activationMode ? 120000 : 15000;

function trace(message) {
    fs.appendFileSync(tracePath, `${new Date().toISOString()} ${message}\n`);
}

function sleep(milliseconds) {
    return new Promise(resolve => setTimeout(resolve, milliseconds));
}

async function waitForFile(filePath, timeoutMs) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        if (fs.existsSync(filePath)) return;
        await sleep(50);
    }
    throw new Error(`Timed out waiting for ${filePath}`);
}

class DapClient {
    constructor(processHandle) {
        this.processHandle = processHandle;
        this.sequence = 0;
        this.buffer = Buffer.alloc(0);
        this.pending = new Map();
        this.events = [];
        this.eventWaiters = [];
        processHandle.stdout.on('data', chunk => this.consume(chunk));
        processHandle.stderr.on('data', chunk => process.stderr.write(`ADAPTER_STDERR ${chunk}`));
        processHandle.on('exit', (code, signal) => {
            trace(`adapter exit code=${code} signal=${signal}`);
            const error = new Error(`DAP adapter exited (code=${code}, signal=${signal})`);
            for (const pending of this.pending.values()) pending.reject(error);
            this.pending.clear();
        });
    }

    consume(chunk) {
        this.buffer = Buffer.concat([this.buffer, chunk]);
        while (true) {
            const separator = this.buffer.indexOf('\r\n\r\n');
            if (separator < 0) return;
            const header = this.buffer.subarray(0, separator).toString('ascii');
            const match = /Content-Length:\s*(\d+)/i.exec(header);
            if (!match) throw new Error(`Invalid DAP header: ${header}`);
            const length = Number(match[1]);
            const bodyStart = separator + 4;
            if (this.buffer.length < bodyStart + length) return;
            const body = this.buffer.subarray(bodyStart, bodyStart + length).toString('utf8');
            this.buffer = this.buffer.subarray(bodyStart + length);
            trace(`dap ${body}`);
            this.dispatch(JSON.parse(body));
        }
    }

    dispatch(message) {
        if (message.type === 'response') {
            const pending = this.pending.get(message.request_seq);
            if (pending) {
                this.pending.delete(message.request_seq);
                if (message.success === false) pending.reject(new Error(message.message || `${message.command} failed`));
                else pending.resolve(message);
            }
            return;
        }
        if (message.type === 'event') {
            if (message.event === 'output') {
                process.stdout.write(`OUTPUT ${message.body?.output || ''}`);
                this.noteStatus(message);
            }
            const waiter = this.eventWaiters.find(item => item.event === message.event);
            if (waiter) {
                this.eventWaiters.splice(this.eventWaiters.indexOf(waiter), 1);
                waiter.resolve(message);
            } else {
                this.events.push(message);
            }
        }
    }

    request(command, argumentsObject) {
        const seq = ++this.sequence;
        const message = { seq, type: 'request', command };
        if (argumentsObject !== undefined) message.arguments = argumentsObject;
        const json = JSON.stringify(message);
        const frame = `Content-Length: ${Buffer.byteLength(json, 'utf8')}\r\n\r\n${json}`;
        trace(`request ${json}`);
        this.processHandle.stdin.write(frame);
        return new Promise((resolve, reject) => {
            const timeout = setTimeout(() => {
                this.pending.delete(seq);
                reject(new Error(`Timed out waiting for ${command}`));
            }, 30000);
            this.pending.set(seq, {
                resolve: response => { clearTimeout(timeout); resolve(response); },
                reject: error => { clearTimeout(timeout); reject(error); }
            });
        });
    }

    waitForEvent(event, timeoutMs) {
        const queued = this.events.find(message => message.event === event);
        if (queued) {
            this.events.splice(this.events.indexOf(queued), 1);
            return Promise.resolve(queued);
        }
        return new Promise((resolve, reject) => {
            const timeout = setTimeout(() => {
                const waiter = this.eventWaiters.find(item => item.resolve === resolve);
                if (waiter) this.eventWaiters.splice(this.eventWaiters.indexOf(waiter), 1);
                reject(new Error(`Timed out waiting for ${event}`));
            }, timeoutMs);
            this.eventWaiters.push({ event, resolve: message => { clearTimeout(timeout); resolve(message); } });
        });
    }

    async waitForOutput(text, timeoutMs) {
        const deadline = Date.now() + timeoutMs;
        while (Date.now() < deadline) {
            const remaining = Math.max(1, deadline - Date.now());
            const message = await this.waitForEvent('output', remaining);
            if (String(message.body?.output || '').includes(text)) return message;
        }
        throw new Error(`Timed out waiting for output containing "${text}"`);
    }

    // 'vb6/status state: <x>' is emitted on every state transition, but some
    // states (notably debug-replay-drained) are one-shot: they can fire before a
    // caller has started listening, so a bare waitForOutput() would hang
    // forever. Remember every status line we have seen and let callers match
    // against the whole history as well as future events.
    noteStatus(message) {
        const text = String(message.body?.output || '');
        if (text.includes('vb6/status state: ')) {
            const state = text.split('vb6/status state: ')[1].trim();
            this.lastStatus = state;
            (this.seenStatuses || (this.seenStatuses = new Set())).add(state);
        }
    }

    async waitForStatus(text, timeoutMs) {
        if (this.lastStatus === text || this.seenStatuses?.has(text)) return text;
        const deadline = Date.now() + timeoutMs;
        while (Date.now() < deadline) {
            const remaining = Math.max(1, deadline - Date.now());
            const message = await this.waitForEvent('output', remaining);
            if (String(message.body?.output || '').includes(text)) return text;
        }
        throw new Error(`Timed out waiting for status "${text}" (last seen: ${this.lastStatus})`);
    }
}

function terminate(child) {
    if (child && !child.killed) child.kill();
}

function locatePid() {
    const result = spawnSync(adapter, ['locate', component], { encoding: 'utf8', windowsHide: true });
    const match = `${result.stdout}\n${result.stderr}`.match(/pid\s+(\d+)/i);
    if (!match) throw new Error(`Could not locate ${component}: ${result.stdout || result.stderr}`);
    trace(`located pid=${match[1]}`);
    return Number(match[1]);
}

async function main() {
    let adapterProcess;
    let clientProcess;
    try {
        trace('start');
        for (const filePath of [readyPath, triggerPath, journal]) {
            try { fs.unlinkSync(filePath); } catch { }
        }

        adapterProcess = spawn(adapter, ['serve', '--dap', '--journal', journal], {
            stdio: ['pipe', 'pipe', 'pipe'],
            windowsHide: true
        });
        trace(`adapter spawned pid=${adapterProcess.pid}`);
        const dap = new DapClient(adapterProcess);
        await dap.request('initialize', { adapterID: 'vb6dbg', clientID: 'node-verification-script' });
        trace('initialize complete');

        const sourceDrivenMode = process.env.VB6_VERIFY_SOURCE_DRIVEN === '1';
        const sessionArguments = {
            ...(sourceDrivenMode ? {} : { component }),
            comPlusApplication,
            timeoutSec: 30,
            symbolSearchPath,
            ...(sourceFileMap ? { sourceFileMap } : {})
        };
        if (launchMode) {
            await dap.request('launch', sessionArguments);
            trace('launch complete');
        } else {
            if (!activationMode) {
                clientProcess = spawn(`${process.env.WINDIR}\\SysWOW64\\cscript.exe`, ['//nologo', clientScript], {
                    stdio: ['pipe', 'pipe', 'pipe'],
                    windowsHide: true,
                    env: { ...process.env, VB6_HOLD_READY: readyPath, VB6_HOLD_TRIGGER: triggerPath }
                });
                trace(`client spawned pid=${clientProcess.pid}`);
                clientProcess.stdout.on('data', chunk => process.stdout.write(`CLIENT ${chunk}`));
                clientProcess.stderr.on('data', chunk => process.stderr.write(`CLIENT_STDERR ${chunk}`));
                await waitForFile(readyPath, clientReadyTimeoutMs);
                trace('client ready');
                console.log(`CLIENT_READY pid=${clientProcess.pid}`);
            }
            const attachArguments = explicitPidMode
                ? { component, pid: configuredPid || locatePid() }
                : sessionArguments;
            await dap.request('attach', attachArguments);
            trace('attach complete');
        }

        const condition = process.env.VB6_VERIFY_CONDITION || undefined;
        const breakpointResponse = await dap.request('setBreakpoints', {
            source: { path: sourcePath },
            breakpoints: [{ line: sourceLine, functionName: method, ...(condition ? { condition } : {}) }]
        });
        console.log(`BREAKPOINT ${JSON.stringify(breakpointResponse.body || {})}`);
        let breakpointEvent;
        const waitForVerifiedBreakpoint = async () => {
            do {
                breakpointEvent = await dap.waitForEvent('breakpoint', 30000);
            } while (breakpointEvent.body?.breakpoint?.verified !== true);
            trace('breakpoint verified');
        };
        if (!launchMode && !activationMode) await waitForVerifiedBreakpoint();
        await dap.request('configurationDone', {});
        trace('configuration complete');
        if (launchMode || activationMode) {
            clientProcess = spawn(`${process.env.WINDIR}\\SysWOW64\\cscript.exe`, ['//nologo', clientScript], {
                stdio: ['pipe', 'pipe', 'pipe'],
                windowsHide: true,
                env: { ...process.env, VB6_HOLD_READY: readyPath, VB6_HOLD_TRIGGER: triggerPath }
            });
            trace(`client spawned pid=${clientProcess.pid}`);
            clientProcess.stdout.on('data', chunk => process.stdout.write(`CLIENT ${chunk}`));
            clientProcess.stderr.on('data', chunk => process.stderr.write(`CLIENT_STDERR ${chunk}`));
            await waitForFile(readyPath, clientReadyTimeoutMs);
            trace('client ready');
            console.log(`CLIENT_READY pid=${clientProcess.pid}`);
        }
        if (launchMode || activationMode) await waitForVerifiedBreakpoint();
        await dap.waitForStatus('debug-replay-drained', 120000);
        trace('debug replay drained');
        fs.writeFileSync(triggerPath, 'trigger');
        trace('trigger written');

        const stopped = await dap.waitForEvent('stopped', 60000);
        trace('stopped received');
        const threadId = stopped.body.threadId;
        const stack = await dap.request('stackTrace', { threadId, levels: 1 });
        console.log(`STACK ${JSON.stringify(stack.body || {})}`);
        const frame = stack.body.stackFrames?.[0];
        if (!frame || frame.entryBreak === true) throw new Error('Stopped without a valid VB6 source frame');

        const scopes = await dap.request('scopes', { frameId: frame.id });
        console.log(`SCOPES ${JSON.stringify(scopes.body || {})}`);
        for (const scope of scopes.body.scopes.filter(scope => scope.name !== 'Locals')) {
            const scopeVariables = await dap.request('variables', { variablesReference: scope.variablesReference });
            console.log(`SCOPE ${scope.name} ${JSON.stringify((scopeVariables.body.variables || []).map(v => `${v.name}=${v.value}`))}`);
        }
        const localsScope = scopes.body.scopes.find(scope => scope.name === 'Locals');
        if (!localsScope) throw new Error('Stopped frame returned no Locals scope');
        const localsResponse = await dap.request('variables', { variablesReference: localsScope.variablesReference });
        // The PDB lists procedure arguments as locals; the debugger now reports them under Arguments, so a name from
        // VB6_VERIFY_LOCALS may be in either scope.
        const argumentsScope = scopes.body.scopes.find(scope => scope.name === 'Arguments');
        const argumentVariables = argumentsScope
            ? ((await dap.request('variables', { variablesReference: argumentsScope.variablesReference })).body.variables || [])
            : [];
        const locals = [...(localsResponse.body.variables || []), ...argumentVariables];
        if (process.env.VB6_VERIFY_DUMP_ME === '1') {
            const me = locals.find(value => value.name === 'Me');
            const meAddress = /0x([0-9A-Fa-f]+)/.exec(me?.value || '')?.[1];
            if (meAddress) {
                const dump = await dap.request('vb6/readMemory', { address: meAddress, length: 256 });
                const bytes = Buffer.from(dump.body.hex, 'hex');
                console.log(`MEDUMP 0x${meAddress} ${dump.body.hex}`);
                for (let offset = 0; offset + 4 <= bytes.length; offset += 4) {
                    const pointer = bytes.readUInt32LE(offset);
                    if (pointer < 0x10000) continue;
                    try {
                        const bstr = await dap.request('vb6/readMemory', { address: (pointer - 4).toString(16), length: 48 });
                        const raw = Buffer.from(bstr.body.hex, 'hex');
                        const byteLength = raw.readUInt32LE(0);
                        if (byteLength > 0 && byteLength < 40 && byteLength % 2 === 0)
                            console.log(`MEMBER +0x${offset.toString(16)} BSTR ${JSON.stringify(raw.subarray(4, 4 + byteLength).toString('utf16le'))}`);
                    } catch { }
                }
            }
        }
        console.log(`LOCALS ${JSON.stringify(locals)}`);
        for (const name of expectedLocals) {
            const local = locals.find(value => value.name === name);
            if (!local || !String(local.value || '').trim()) throw new Error(`Local '${name}' has no rendered value`);
        }
        if (process.env.VB6_VERIFY_STEP_OVER === '1') {
            await dap.request('next', { threadId });
            const stepped = await dap.waitForEvent('stopped', 30000);
            const snapAfterStep = await dap.request('vb6/snapshot', { maxFrames: 4 });
            console.log(`STEP_OVER reason=${stepped.body.reason} line=${snapAfterStep.body.frames?.[0]?.line} locals=${JSON.stringify((snapAfterStep.body.locals || []).map(v => `${v.name}=${v.value}`))}`);
        }
        await dap.request('continue', { threadId });
        await dap.request('disconnect', {});
        console.log(`RESULT ${JSON.stringify({ stopped: true, sourcePath, sourceLine, locals })}`);
    } finally {
        terminate(clientProcess);
        terminate(adapterProcess);
        for (const filePath of [readyPath, triggerPath]) {
            try { fs.unlinkSync(filePath); } catch { }
        }
    }
}

main().catch(error => {
    trace(`failure ${error.stack || error.message}`);
    console.error(`VERIFY_FAILED ${error.stack || error.message}`);
    process.exitCode = 1;
});