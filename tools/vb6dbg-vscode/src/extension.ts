import * as vscode from 'vscode';
import { basename, isAbsolute, join } from 'path';
import { execFile, spawn } from 'child_process';
import { existsSync, unlinkSync, writeFileSync } from 'fs';
import { tmpdir } from 'os';

/**
 * vscode extension for vb6dbg.
 *
 * Contributions:
 *  1. Debug adapter `vb6dbg` — spawns `bin/vb6dbg.exe serve --dap` so the
 *     VS Code debugger UI can attach to a VB6 COM+ component (F5 debugging).
 *  2. Copilot tools — registered with the VS Code language-model tool API and
 *     forwarded to the active `vb6dbg` DAP session (stack, variables, evaluate,
 *     breakpoints, trace, step) plus session-less helpers (doctor, invoke).
 */

export function activate(context: vscode.ExtensionContext): void {
	const exe = join(context.extensionPath, 'bin', 'vb6dbg.exe');
	cliExe = exe;

	// ---- 1. Debug adapter (F5) --------------------------------------------
	context.subscriptions.push(
		vscode.debug.registerDebugAdapterDescriptorFactory(
			'vb6dbg',
			new Vb6DebugAdapterFactory(exe)
		),
		vscode.debug.registerDebugConfigurationProvider('vb6dbg', new Vb6ConfigurationProvider()),
		vscode.debug.registerDebugAdapterTrackerFactory('vb6dbg', new Vb6RecorderFactory())
		);

	// ---- 2. Copilot tools for the active DAP session -----------------------
	registerCopilotTools(context);

	// ---- 3. Optional MCP server (off by default) ---------------------------
	registerMcpServer(context, exe);
}

/**
 * Offers `vb6dbg serve --mcp` to VS Code as an MCP server, so MCP clients that VS Code hosts can
 * use the same debugging tools without a hand-written mcp.json. It is opt-in
 * (`vb6dbg.mcp.enable`) because the extension already exposes the same operations as language-model
 * tools; enabling both would show Copilot every tool twice. The MCP server never offers
 * `vb6_debug_invoke`.
 */
function registerMcpServer(context: vscode.ExtensionContext, exe: string): void {
	const lmApi = vscode.lm as typeof vscode.lm & {
		registerMcpServerDefinitionProvider?: typeof vscode.lm.registerMcpServerDefinitionProvider;
	};
	if (typeof lmApi.registerMcpServerDefinitionProvider !== 'function') {
		return; // VS Code older than 1.101: no MCP provider API.
	}

	const changed = new vscode.EventEmitter<void>();
	const version = String((context.extension.packageJSON as { version?: string }).version ?? '0');
	context.subscriptions.push(
		changed,
		vscode.workspace.onDidChangeConfiguration(e => {
			if (e.affectsConfiguration('vb6dbg.mcp.enable')) { changed.fire(); }
		}),
		lmApi.registerMcpServerDefinitionProvider('vb6dbg.mcpServers', {
			onDidChangeMcpServerDefinitions: changed.event,
			provideMcpServerDefinitions: () => {
				const enabled = vscode.workspace.getConfiguration('vb6dbg').get<boolean>('mcp.enable', false);
				if (!enabled || !existsSync(exe)) { return []; }
				return [new vscode.McpStdioServerDefinition(
					'VB6 COM+ Debugger (vb6dbg)', exe, ['serve', '--mcp'], {}, version)];
			},
		})
	);
}

let cliExe = '';

/** Lets F5 work without a launch.json: fills defaults from settings and asks for the COM+ application once. */
class Vb6ConfigurationProvider implements vscode.DebugConfigurationProvider {
	async resolveDebugConfiguration(
		folder: vscode.WorkspaceFolder | undefined,
		config: vscode.DebugConfiguration
	): Promise<vscode.DebugConfiguration | undefined> {
		const settings = vscode.workspace.getConfiguration('vb6dbg', folder);
		if (!config.type && !config.request && !config.name) {
			config.type = 'vb6dbg';
			config.request = 'attach';
			config.name = 'VB6 COM+ (source-driven)';
		}

		config.symbolSearchPath ??= settings.get<string>('symbolSearchPath') || folder?.uri.fsPath;
		config.timeoutSec ??= settings.get<number>('timeoutSec') || 600;
		config.comPlusApplication ??= settings.get<string>('comPlusApplication') || undefined;
		config.arrayPreview ??= settings.get<string>('arrayPreview') || 'values';
		config.maxStopSeconds ??= settings.get<number>('maxStopSeconds') || undefined;

		if (!config.comPlusApplication && !config.applicationId) {
			const entered = await vscode.window.showInputBox({
				title: 'VB6 COM+ debugger',
				prompt: 'Name of the COM+ application that hosts the component (as shown in Component Services)',
				ignoreFocusOut: true,
			});
			if (!entered) return undefined;
			config.comPlusApplication = entered.trim();
			await settings.update('comPlusApplication', config.comPlusApplication, vscode.ConfigurationTarget.Workspace);
		}
		return config;
	}
}

class Vb6DebugAdapterFactory implements vscode.DebugAdapterDescriptorFactory {
	constructor(private readonly exe: string) {}

	createDebugAdapterDescriptor(
		_session: vscode.DebugSession,
		_executable: vscode.DebugAdapterExecutable | undefined
	): vscode.ProviderResult<vscode.DebugAdapterDescriptor> {
		const env = process.env as Record<string, string>;
		return new vscode.DebugAdapterExecutable(this.exe, ['serve', '--dap'], { env });
	}
}

// ---- Recorder: keeps stops and logpoint lines after the live session is gone ----

const RECORD_MAX_STOPS = 200;
const RECORD_MAX_TRACES = 1000;
/** How long an invoke waits for the replay to drain when a vb6dbg session is live. */
const WARMUP_TIMEOUT_MS = 120_000;

type RecordedStop = {
	stopSequence: number;
	reason: string;
	threadId?: number;
	time: string;
	snapshot?: unknown;
};

type RecordedTrace = {
	sequence: number;
	breakpointId?: unknown;
	threadId?: unknown;
	message: string;
	time?: unknown;
};

/** One per debug session. Bounded: the oldest stops and trace lines are dropped first. */
class SessionRecorder {
	readonly stops: RecordedStop[] = [];
	readonly traces: RecordedTrace[] = [];
	lastTraceSequence: number | undefined;
	private stopCount = 0;

	recordStop(body: any): number {
		const stopSequence = ++this.stopCount;
		this.stops.push({
			stopSequence,
			reason: typeof body?.reason === 'string' ? body.reason : 'unknown',
			threadId: typeof body?.threadId === 'number' ? body.threadId : undefined,
			time: new Date().toISOString(),
		});
		if (this.stops.length > RECORD_MAX_STOPS) this.stops.splice(0, this.stops.length - RECORD_MAX_STOPS);
		return stopSequence;
	}

	/** Keeps a snapshot only while its stop is still the newest; a late reply for an older stop would describe a later state. */
	storeSnapshot(stopSequence: number, snapshot: unknown): void {
		if (stopSequence !== this.stopCount) return;
		const newest = this.stops[this.stops.length - 1];
		if (newest?.stopSequence === stopSequence) newest.snapshot = snapshot;
	}

	recordTrace(trace: any, output: unknown): void {
		const sequence = Number(trace?.sequence);
		if (!Number.isInteger(sequence)) return;
		// Sequences only grow within a session; anything at or below the last one is a duplicate.
		if (this.lastTraceSequence !== undefined && sequence <= this.lastTraceSequence) return;
		this.lastTraceSequence = sequence;
		this.traces.push({
			sequence,
			breakpointId: trace.breakpointId,
			threadId: trace.threadId,
			message: typeof output === 'string' ? output.replace(/\r?\n$/, '') : '',
			time: trace.time,
		});
		if (this.traces.length > RECORD_MAX_TRACES) this.traces.splice(0, this.traces.length - RECORD_MAX_TRACES);
	}

	/** The oldest recorded stop newer than afterStopSequence, so a caller can walk forward one stop at a time. */
	stopAfter(afterStopSequence: number): RecordedStop | undefined {
		return this.stops.find(stop => stop.stopSequence > afterStopSequence);
	}

	latestStop(): RecordedStop | undefined {
		return this.stops[this.stops.length - 1];
	}

	latestSnapshot(): RecordedStop | undefined {
		for (let i = this.stops.length - 1; i >= 0; i--)
			if (this.stops[i].snapshot !== undefined) return this.stops[i];
		return undefined;
	}
}

/** Points at the most recent session's recorder. It is not cleared when the session stops; the next session replaces it. */
let latestRecorder: SessionRecorder | undefined;

class Vb6RecorderFactory implements vscode.DebugAdapterTrackerFactory {
	createDebugAdapterTracker(session: vscode.DebugSession): vscode.ProviderResult<vscode.DebugAdapterTracker> {
		const recorder = new SessionRecorder();
		latestRecorder = recorder;
		return {
			onDidSendMessage: (message: any) => {
				if (message?.type !== 'event') return;
				if (message.event === 'stopped') {
					const stopSequence = recorder.recordStop(message.body);
					// Not awaited: the stop is recorded even if the snapshot fails (the target may already have resumed).
					session.customRequest('vb6/snapshot', { maxFrames: 64 }).then(
						snapshot => recorder.storeSnapshot(stopSequence, snapshot),
						() => { /* no snapshot for this stop */ }
					);
				} else if (message.event === 'output') {
					const trace = message.body?.data?.vb6Trace;
					if (trace) recorder.recordTrace(trace, message.body.output);
				}
			},
		};
	}
}

function publicStop(stop: RecordedStop) {
	return { stopSequence: stop.stopSequence, reason: stop.reason, threadId: stop.threadId, time: stop.time };
}

/** Fallback for vb6_debug_wait_for_stop when no live session can answer. Returns the record, never throws. */
function recordedWaitForStop(afterStopSequence: number | undefined): unknown {
	const recorder = latestRecorder;
	// Same meaning as the live path: with no afterStopSequence, the current (latest) stop is returned.
	// VS Code exposes only the focused debug session, so a running session that is not focused looks the same as none.
	const stopNote = 'no active vb6dbg session (a session may still be running if another debug session is focused)';
	if (!recorder)
		return { outcome: 'session-ended', recorded: false, note: `${stopNote} and no recorded stops` };
	const stop = afterStopSequence === undefined ? recorder.latestStop() : recorder.stopAfter(afterStopSequence);
	if (stop)
		return { outcome: 'stopped', recorded: true, stop: publicStop(stop), snapshot: stop.snapshot ?? null };
	const last = recorder.latestStop();
	return {
		outcome: 'session-ended',
		recorded: true,
		lastStop: last ? publicStop(last) : null,
		note: `${stopNote}; no recorded stop after afterStopSequence`,
	};
}

/** Fallback for vb6_debug_snapshot: the newest snapshot recorded at a stop. */
function recordedSnapshot(): unknown {
	const stop = latestRecorder?.latestSnapshot();
	if (!stop)
		return { recorded: false, note: 'no active vb6dbg session and no recorded snapshot' };
	return { ...(stop.snapshot as object), recorded: true, stopSequence: stop.stopSequence, time: stop.time };
}

/** Fallback for vb6_debug_trace_read: same shape as the adapter's vb6/traces reply. */
function recordedTraces(afterSequence: number, clear: boolean): unknown {
	const recorder = latestRecorder;
	if (!recorder)
		return { count: 0, lastSequence: 0, entries: [], recorded: false, note: 'no active vb6dbg session and no recorded trace lines' };
	const entries = recorder.traces
		.filter(entry => entry.sequence > afterSequence)
		.map(({ sequence, breakpointId, threadId, message, time }) => ({ sequence, breakpointId, threadId, message, time }));
	return {
		count: entries.length,
		lastSequence: recorder.lastTraceSequence ?? 0,
		entries,
		recorded: true,
		...(clear ? { note: 'clear applies only to the live adapter buffer; recorded lines are kept' } : {}),
	};
}

export function deactivate(): void { /* nothing to clean up */ }

type LanguageModelApi = {
	registerTool?: (name: string, tool: unknown) => vscode.Disposable;
};

function registerCopilotTools(context: vscode.ExtensionContext): void {
	const lm = (vscode as any).lm as LanguageModelApi | undefined;
	if (!lm?.registerTool) {
		vscode.window.showWarningMessage(
			'vb6dbg: this VS Code build does not expose language-model tools; Copilot control is unavailable.'
		);
		return;
	}

	type ToolOptions = {
		properties?: Record<string, unknown>;
		required?: string[];
		confirmation?: string;
		defaults?: Record<string, unknown>;
	};

	const register = (name: string, description: string, command: string, options?: ToolOptions) => {
		const confirmation = options?.confirmation;
		context.subscriptions.push(lm.registerTool!(name, {
			description,
			inputSchema: {
				type: 'object',
				properties: options?.properties ?? {},
				...(options?.required ? { required: options.required } : {}),
			},
			prepareInvocation: confirmation
				? () => ({
					confirmationMessages: {
						title: confirmation,
						message: confirmation,
					},
				})
				: undefined,
			invoke: async (invocation?: { input?: unknown }) => {
				try {
					const session = getActiveVb6Session();
					const request: Record<string, unknown> = {
						...(options?.defaults ?? {}),
						...((invocation?.input as Record<string, unknown> | undefined) ?? {}),
					};
					if (request.summary === true) { request.compact = true; request.breakpoints = 'summary'; }
					delete request.summary;
					const response = await session.customRequest(command, request);
					return toolResult(response);
				} catch (error) {
					return toolResult({ error: error instanceof Error ? error.message : String(error) });
				}
			},
		}));
	};

	register(
		'vb6_debug_status',
		'Read the full status of the active VB6 COM+ debug session: process, stop location, every breakpoint with its state, the journal and the loaded modules. stopSequence is the number of the current stop (use it as afterStopSequence); stopAgeSeconds says how long the process has been frozen; maxStopSeconds and autoContinued show the stop safety net. Pass summary:true for a shorter answer.',
		'vb6/status',
		{
			defaults: { compact: false, breakpoints: 'full' },
			properties: { summary: { type: 'boolean', description: 'Shorter status: breakpoint counts and pending reasons, a trimmed journal, no module list.' } },
		}
	);
	register(
		'vb6_debug_continue',
		'Resume the active VB6 COM+ debug session after it has stopped at a breakpoint.',
		'vb6/continue'
	);
	register(
		'vb6_debug_stop',
		'Stop and detach the active VB6 COM+ debug session.',
		'vb6/stop',
		{ confirmation: 'Stop the active VB6 COM+ debug session' }
	);
	register(
		'vb6_debug_stack',
		'Read the stopped stack frames, source locations, RVAs, and stop state of the active VB6 COM+ debug session.',
		'vb6/stack'
	);
	register(
		'vb6_debug_scopes',
		'List the Arguments, Locals, and Me scopes (with variable references) for a frame returned by vb6_debug_stack.',
		'vb6/scopes',
		{
			properties: { frameId: { type: 'integer', description: 'Frame id from vb6_debug_stack.' } },
			required: ['frameId'],
		}
	);
	register(
		'vb6_debug_variables',
		'Read the decoded VB6 variables for a variablesReference returned by vb6_debug_scopes.',
		'vb6/variables',
		{
			properties: { variablesReference: { type: 'integer', description: 'Variable reference from vb6_debug_scopes.' } },
			required: ['variablesReference'],
		}
	);
	register(
		'vb6_debug_evaluate',
		'Evaluate a VB6 expression in a stopped frame (literals, parameters, locals, Me, Me.member, and VB6 operators).',
		'vb6/evaluate',
		{
			properties: {
				expression: { type: 'string', description: 'VB6 expression to evaluate against the selected frame.' },
				frameId: { type: 'integer', description: 'Frame id from vb6_debug_stack.' },
			},
			required: ['expression', 'frameId'],
		}
	);

	registerAgentTools(context, lm);
}

type ToolHandler = (input: any, token: vscode.CancellationToken) => Promise<unknown>;

const delay = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));

const VB6_SOURCE_EXTENSIONS = ['.bas', '.cls', '.frm', '.ctl'];

function registerAgentTools(context: vscode.ExtensionContext, lm: LanguageModelApi): void {
	const add = (name: string, handler: ToolHandler, confirmation?: string) => {
		context.subscriptions.push(lm.registerTool!(name, {
			prepareInvocation: confirmation
				? () => ({ confirmationMessages: { title: confirmation, message: confirmation } })
				: undefined,
			invoke: async (invocation?: { input?: unknown }, token?: vscode.CancellationToken) => {
				try {
					const cancellation = token ?? new vscode.CancellationTokenSource().token;
					return toolResult(await handler(invocation?.input ?? {}, cancellation));
				} catch (error) {
					return toolResult({ error: error instanceof Error ? error.message : String(error) });
				}
			},
		}));
	};

	add('vb6_debug_start', async input => {
		if (vscode.debug.activeDebugSession?.type === 'vb6dbg')
			throw new Error('a vb6dbg debug session is already active; stop it first');

		const folder = vscode.workspace.workspaceFolders?.[0];
		let started: boolean;
		if (typeof input.configurationName === 'string' && input.configurationName) {
			started = await vscode.debug.startDebugging(folder, input.configurationName);
		} else {
			if (!input.comPlusApplication && !input.applicationId)
				throw new Error('provide configurationName (from launch.json) or comPlusApplication/applicationId');
			started = await vscode.debug.startDebugging(folder, {
				type: 'vb6dbg',
				request: 'attach',
				name: 'VB6 COM+ (Copilot)',
				comPlusApplication: input.comPlusApplication,
				applicationId: input.applicationId,
				component: input.component,
				symbolSearchPath: input.symbolSearchPath,
				sourceFileMap: input.sourceFileMap,
				// Reading the target's variables is the purpose of the tool: arrays show their first elements unless bounds is asked.
				arrayPreview: input.arrayPreview === 'bounds' ? 'bounds' : 'values',
				// The adapter continues a stop that outlives this limit (a stopped COM+ process blocks every caller).
				maxStopSeconds: input.maxStopSeconds ?? (vscode.workspace.getConfiguration('vb6dbg').get<number>('maxStopSeconds') || undefined),
				timeoutSec: input.timeoutSec ?? 120,
			});
		}
		if (!started) throw new Error('VS Code could not start the vb6dbg session');
		await delay(500);
		return { started, status: await compactStatus() };
	}, 'Attach the VB6 native debugger to a COM+ application surrogate (dllhost.exe)');

	add('vb6_debug_set_breakpoints', async input => {
		const added: vscode.Breakpoint[] = [];
		const condition = typeof input.condition === 'string' && input.condition ? input.condition : undefined;
		const hitCondition = typeof input.hitCondition === 'string' && input.hitCondition ? input.hitCondition : undefined;
		const logMessage = typeof input.logMessage === 'string' && input.logMessage ? input.logMessage : undefined;
		const file = typeof input.file === 'string' ? requireAbsolutePath(input.file) : undefined;
		if (condition) await rejectBadExpression(condition, 'condition');
		const functionNamesRequested = (input.functionNames as string[] | undefined) ?? [];
		if (logMessage && functionNamesRequested.length > 0)
			throw new Error('A function breakpoint cannot carry a log message here: the VS Code debug protocol has no logMessage for function breakpoints, so it would be sent as a plain breakpoint and STOP the COM+ process. Put the logpoint on a source line (file + lines + logMessage), or use vb6_debug_trace.');
		if (file !== undefined && Array.isArray(input.lines)) {
			const uri = vscode.Uri.file(file);
			for (const line of input.lines as number[])
				added.push(new vscode.SourceBreakpoint(
					new vscode.Location(uri, new vscode.Position(Math.max(line - 1, 0), 0)),
					true, condition, hitCondition, logMessage));
		}
		for (const name of (input.functionNames as string[] | undefined) ?? [])
			added.push(new vscode.FunctionBreakpoint(name, true, condition, hitCondition, logMessage));
		if (added.length === 0) throw new Error('provide file + lines and/or functionNames');

		vscode.debug.addBreakpoints(added);
		await delay(800);
		const status = await compactStatus();
		const result: Record<string, unknown> = { added: added.length };
		if (condition) result.condition = condition;
		if (hitCondition) result.hitCondition = hitCondition;
		if (logMessage) result.logMessage = logMessage;
		result.breakpoints = status?.breakpoints
			? touchedBreakpoints(status.breakpoints, file ? [file] : [], (input.lines as number[] | undefined) ?? [],
				(input.functionNames as string[] | undefined) ?? [], input.touchedOnly !== true)
			: 'no active session: registered, they bind when a vb6dbg session starts';
		return result;
	});

	add('vb6_debug_trace', async input => {
		const expressions = (input.expressions as string[] | undefined) ?? [];
		if (typeof input.file !== 'string' || !Array.isArray(input.lines) || expressions.length === 0)
			throw new Error('provide file, lines and at least one expression');

		const traceFile = requireAbsolutePath(input.file);
		if (typeof input.condition === 'string' && input.condition) await rejectBadExpression(input.condition, 'condition');
		for (const expression of expressions) await rejectBadExpression(expression, 'trace expression');
		const uri = vscode.Uri.file(traceFile);
		const logMessage = expressions.map(e => `${e}={${e}}`).join(' | ');
		const added = (input.lines as number[]).map(line => new vscode.SourceBreakpoint(
			new vscode.Location(uri, new vscode.Position(Math.max(line - 1, 0), 0)),
			true,
			typeof input.condition === 'string' && input.condition ? input.condition : undefined,
			typeof input.hitCondition === 'string' && input.hitCondition ? input.hitCondition : undefined,
			logMessage));
		vscode.debug.addBreakpoints(added);
		await delay(800);
		const status = await compactStatus();
		const traceResult: Record<string, unknown> = { tracing: added.length, logMessage };
		if (typeof input.condition === 'string' && input.condition) traceResult.condition = input.condition;
		if (typeof input.hitCondition === 'string' && input.hitCondition) traceResult.hitCondition = input.hitCondition;
		traceResult.breakpoints = status?.breakpoints
			? touchedBreakpoints(status.breakpoints, [traceFile], input.lines as number[], [], input.touchedOnly !== true)
			: 'no active session: they bind when a vb6dbg session starts';
		return traceResult;
	});

	add('vb6_debug_trace_read', async input => {
		if (!liveVb6Session())
			return recordedTraces(Number(input.afterSequence ?? 0), input.clear === true);
		return getActiveVb6Session().customRequest('vb6/traces', {
			afterSequence: input.afterSequence ?? 0,
			clear: input.clear === true,
		});
	});

	add('vb6_debug_doctor', async input => runDoctor(input));

	add('vb6_debug_invoke', (input, token) => startInvocation(input, token),
		'Call a method on a COM class from a 32-bit script host. This runs real component code.');

	add('vb6_debug_invoke_result', async input => {
		const found = invocations.get(Number(input.invocationId));
		if (!found) throw new Error(`unknown invocationId ${input.invocationId}`);
		return found.snapshot();
	});

	add('vb6_debug_clear_breakpoints', async input => {
		const file = typeof input.file === 'string' ? vscode.Uri.file(requireAbsolutePath(input.file)).fsPath.toLowerCase() : undefined;
		const matching = vscode.debug.breakpoints.filter(bp => {
			if (bp instanceof vscode.FunctionBreakpoint) return file === undefined;
			if (bp instanceof vscode.SourceBreakpoint) {
				const path = bp.location.uri.fsPath.toLowerCase();
				return file !== undefined
					? path === file
					: VB6_SOURCE_EXTENSIONS.some(ext => path.endsWith(ext));
			}
			return false;
		});
		vscode.debug.removeBreakpoints(matching);
		return { removed: matching.length };
	});

	add('vb6_debug_wait_for_stop', async (input, token) => {
		const afterStopSequence = typeof input.afterStopSequence === 'number' ? input.afterStopSequence : undefined;
		if (!liveVb6Session()) return recordedWaitForStop(afterStopSequence);
		const result = await waitForStop(input.timeoutSec ?? 60, token, input.afterStopSequence);
		if (result.outcome === 'session-ended') return recordedWaitForStop(afterStopSequence);
		return result.outcome === 'stopped'
			? { outcome: result.outcome, snapshot: shapeSnapshot(await getActiveVb6Session().customRequest('vb6/snapshot', { maxFrames: input.maxFrames ?? 64 }), input) }
			: result;
	});

	add('vb6_debug_snapshot', async input => {
		if (!liveVb6Session()) return shapeSnapshot(recordedSnapshot(), input);
		return shapeSnapshot(await getActiveVb6Session().customRequest('vb6/snapshot', { maxFrames: input.maxFrames ?? 64 }), input);
	});

	add('vb6_debug_step', async (input, token) => {
		const session = getActiveVb6Session();
		const status = await session.customRequest('vb6/status', { compact: true });
		if (!status.stopped) throw new Error('the target is not stopped');

		const command = ({ over: 'next', into: 'stepIn', out: 'stepOut' } as Record<string, string>)[input.kind];
		if (!command) throw new Error("kind must be 'over', 'into' or 'out'");

		await session.customRequest(command, { threadId: status.stoppedThreadId });
		const result = await waitForStop(15, token, status.stopSequence);
		return result.outcome === 'stopped'
			? { outcome: result.outcome, snapshot: shapeSnapshot(await session.customRequest('vb6/snapshot', { maxFrames: input.maxFrames ?? 64 }), input) }
			: result;
	});
}

/** A source file must be an absolute path: vscode.Uri.file('src/A.cls') would become '\\src\\A.cls' and match nothing. */
function requireAbsolutePath(file: string): string {
	const normalized = file.trim().replace(/\//g, '\\');
	if (!isAbsolute(normalized) || /^[A-Za-z]:(?![\\/])/.test(normalized) || /^\\(?![\\])/.test(normalized))
		throw new Error(`the source file must be an absolute path (for example C:\\src\\Customer.cls), got '${file.trim()}'`);
	return normalized;
}

/** Asks the bundled CLI to parse an expression; an unparseable condition would stop on every pass at run time. */
function rejectBadExpression(expression: string, what: string): Promise<void> {
	return new Promise((resolve, reject) => {
		execFile(cliExe, ['check-expression', expression], { timeout: 15_000, windowsHide: true }, (error, stdout) => {
			const text = stdout.trim();
			if (!error && text === 'ok') return resolve();
			if (text && text !== 'ok') return reject(new Error(`${what} '${expression}' cannot be evaluated: ${text}`));
			resolve(); // the check itself failed to run: do not block the call
		});
	});
}


/** Optional filter for `me` (meMembers / maxMembers). With neither the snapshot is returned whole: an AI reads the full session. Mirrors the MCP server. */
function shapeSnapshot(snapshot: any, input: any): any {
	if (!snapshot || !Array.isArray(snapshot.me)) return snapshot;
	const names: string[] = Array.isArray(input?.meMembers) ? input.meMembers.map(String) : [];
	const limit = Number(input?.maxMembers);
	if (names.length === 0 && !(limit > 0)) return snapshot;
	const all: any[] = snapshot.me;
	const matches = (name: string, want: string) => want.endsWith('*')
		? name.toLowerCase().startsWith(want.slice(0, -1).toLowerCase())
		: name.toLowerCase() === want.toLowerCase();
	const chosen = names.length > 0
		? all.filter(m => typeof m?.name === 'string' && names.some(w => matches(m.name, w)))
		: all.slice(0, Math.min(limit, 5000));
	const shaped: any = { ...snapshot, me: chosen, meMemberCount: all.length };
	if (chosen.length < all.length)
		shaped.meNote = names.length > 0
			? `${chosen.length} of ${all.length} Me members match meMembers`
			: `showing ${chosen.length} of ${all.length} Me members (maxMembers); leave it out for all`;
	return shaped;
}

/** Only the breakpoints a set/trace call touched, plus a count of the rest; mirrors the MCP server. */
function touchedBreakpoints(list: any[], files: string[], lines: number[], functionNames: string[], all: boolean): unknown {
	if (all || !Array.isArray(list)) return list;
	const wantedFiles = new Set(files.map(f => basename(f).toLowerCase()));
	const wantedLines = new Set(lines);
	const wantedFunctions = new Set(functionNames.map(f => f.toLowerCase()));
	const touched: any[] = [];
	let others = 0, othersPending = 0;
	for (const bp of list) {
		const hit = bp.kind === 'Function'
			? typeof bp.functionName === 'string' && wantedFunctions.has(bp.functionName.toLowerCase())
			: bp.kind === 'Source' && typeof bp.sourceFile === 'string' && wantedFiles.has(basename(bp.sourceFile.replace(/\//g, '\\')).toLowerCase())
				&& wantedLines.has(bp.requestedLine ?? bp.sourceLine);
		if (hit) touched.push(bp);
		else { others++; if (bp.verified !== true) othersPending++; }
	}
	return { touched, otherBreakpoints: { count: others, pending: othersPending, note: 'touchedOnly was requested; leave it out for every breakpoint' } };
}

async function compactStatus(): Promise<any | undefined> {
	const session = vscode.debug.activeDebugSession;
	if (!session || session.type !== 'vb6dbg') return undefined;
	// The set/trace results pick the touched breakpoints out of the full list.
	return session.customRequest('vb6/status', { compact: true, breakpoints: 'full' });
}

/** Polls until the target stops (a stop newer than afterStopSequence), the session ends, or the timeout elapses. */
async function waitForStop(
	timeoutSec: number,
	token: vscode.CancellationToken,
	afterStopSequence?: number
): Promise<{ outcome: string; status?: any }> {
	const deadline = Date.now() + Math.min(Math.max(timeoutSec, 1), 300) * 1000;
	let last: any;
	while (Date.now() < deadline) {
		if (token.isCancellationRequested) return { outcome: 'cancelled', status: last };
		const session = vscode.debug.activeDebugSession;
		if (!session || session.type !== 'vb6dbg') return { outcome: 'session-ended', status: last };

		last = await session.customRequest('vb6/status', { compact: true });
		if (last.stopped && (afterStopSequence === undefined || last.stopSequence > afterStopSequence))
			return { outcome: 'stopped', status: last };
		if (last.state === 'target-exited' || last.state === 'component-rejected')
			return { outcome: last.state, status: last };
		await delay(250);
	}
	return { outcome: 'timeout', status: last };
}

function runDoctor(input: any): Promise<unknown> {
	const settings = vscode.workspace.getConfiguration('vb6dbg');
	const folder = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
	const args = ['doctor', '--json'];
	const option = (flag: string, value: unknown) => {
		if (value !== undefined && value !== null && value !== '') args.push(flag, String(value));
	};
	option('--source', input.sourceFile);
	option('--line', input.line);
	option('--component', input.component);
	option('--symbols', input.symbolSearchPath || settings.get<string>('symbolSearchPath') || folder);
	option('--app', input.comPlusApplication || settings.get<string>('comPlusApplication'));
	if (!input.sourceFile && !input.component)
		return Promise.reject(new Error('provide sourceFile and/or component'));

	return new Promise((resolve, reject) => {
		execFile(cliExe, args, { timeout: 60_000, windowsHide: true }, (error, stdout, stderr) => {
			const text = stdout.trim();
			if (!text) return reject(new Error(stderr.trim() || (error?.message ?? 'vb6dbg doctor produced no output')));
			try { resolve(JSON.parse(text)); } catch { reject(new Error(text)); }
		});
	});
}

type Invocation = { snapshot: () => unknown };
const invocations = new Map<number, Invocation>();
let nextInvocationId = 1;

const vbsString = (value: string) =>
	'"' + value.replace(/"/g, '""').replace(/\r?\n/g, '" & vbCrLf & "') + '"';

function vbsLiteral(value: unknown): string {
	if (typeof value === 'number' && Number.isFinite(value)) return String(value);
	if (typeof value === 'boolean') return value ? 'True' : 'False';
	if (typeof value === 'string') return vbsString(value);
	throw new Error('arguments must be string, number or boolean literals');
}

/** Runs CreateObject(progId).method(args) in the 32-bit script host; never blocks the tool on a breakpoint stop. */
async function startInvocation(input: any, token: vscode.CancellationToken): Promise<unknown> {
	const identifier = /^[A-Za-z_][A-Za-z0-9_]*$/;
	if (typeof input.progId !== 'string' || !/^[A-Za-z0-9_.]+$/.test(input.progId))
		throw new Error('progId must look like Project.Class');
	if (typeof input.method !== 'string' || !identifier.test(input.method))
		throw new Error('method must be a plain identifier');

	const args = ((input.args as unknown[] | undefined) ?? []).map(vbsLiteral).join(', ');
	const lines = [
		'On Error Resume Next',
		'Dim o',
		'Sub Report(prefix)',
		'  WScript.Echo prefix & "|" & Err.Number & "|0x" & Hex(Err.Number) & "|" & Err.Source & "|" & Replace(Err.Description, vbCrLf, " ")',
		'End Sub',
		'Sub Capture(v)',
		'  If IsObject(v) Then',
		'    WScript.Echo "OK|object|" & TypeName(v)',
		'  ElseIf IsNull(v) Then',
		'    WScript.Echo "OK|Null|"',
		'  ElseIf IsArray(v) Then',
		'    WScript.Echo "OK|array|upper bound " & UBound(v)',
		'  Else',
		'    WScript.Echo "OK|" & TypeName(v) & "|" & CStr(v)',
		'  End If',
		'End Sub',
		`Set o = CreateObject(${vbsString(input.progId)})`,
		'If Err.Number <> 0 Then Report "ERR-CREATE" : WScript.Quit 1',
	];
	for (const [name, value] of Object.entries((input.properties as Record<string, unknown> | undefined) ?? {})) {
		if (!identifier.test(name)) throw new Error(`property '${name}' is not a plain identifier`);
		lines.push(`o.${name} = ${vbsLiteral(value)}`, `If Err.Number <> 0 Then Report "ERR-PROPERTY ${name}" : WScript.Quit 1`);
	}
	const call = `o.${input.method}(${args})`;
	lines.push(input.returnsValue === false ? `Call ${call}` : `Capture(${call})`);
	lines.push('If Err.Number <> 0 Then Report "ERR-CALL" : WScript.Quit 1');
	if (input.returnsValue === false) lines.push('WScript.Echo "OK|none|"');

	const script = join(tmpdir(), `vb6dbg-invoke-${process.pid}-${Date.now()}.vbs`);
	// A BOM makes the script host read the file as UTF-16, so non-ASCII literals survive.
	writeFileSync(script, '\uFEFF' + lines.join('\r\n'), 'utf16le');
	const host = join(process.env.SystemRoot ?? 'C:\\Windows', 'SysWOW64', 'cscript.exe');
	if (!existsSync(host)) throw new Error(`32-bit script host not found: ${host}`);

	// With a live vb6dbg session, let the replay drain first so the call does not race the attach.
	const warmUp = await waitForReplayDrain(token);
	const id = nextInvocationId++;
	const child = spawn(host, ['//Nologo', script], { windowsHide: true });
	let output = '';
	let exitCode: number | null = null;
	const append = (chunk: Buffer) => { output += chunk.toString(); };
	child.stdout.on('data', append);
	child.stderr.on('data', append);
	const finish = (code: number | null) => {
		exitCode = code ?? -1;
		try { unlinkSync(script); } catch { /* temp file already gone */ }
	};
	child.on('close', finish);
	child.on('error', error => { output += String(error); finish(-1); });
	const killer = setTimeout(() => child.kill(), 10 * 60_000);
	child.on('close', () => clearTimeout(killer));

	const snapshot = () => {
		const text = output.trim();
		const warmUpField = warmUp ? { warmUp } : {};
		if (exitCode === null) return { invocationId: id, state: 'running', note: 'still executing; if a breakpoint is set it is probably stopped there', output: text, ...warmUpField };
		const first = text.split(/\r?\n/).find(l => l.startsWith('OK|') || l.startsWith('ERR')) ?? '';
		const [kind, a, b, c, d] = first.split('|');
		return kind === 'OK'
			? { invocationId: id, state: 'completed', resultType: a, result: b ?? '', ...warmUpField }
			: { invocationId: id, state: 'failed', stage: kind, errorNumber: a, errorHex: b, source: c, description: d, output: text, ...warmUpField };
	};
	invocations.set(id, { snapshot });

	const waitMs = Math.min(Math.max(Number(input.waitSec ?? 5), 0), 120) * 1000;
	const deadline = Date.now() + waitMs;
	while (exitCode === null && Date.now() < deadline) await delay(100);
	return snapshot();
}

function getActiveVb6Session(): vscode.DebugSession {
	const session = liveVb6Session();
	if (!session)
		throw new Error('no active vb6dbg debug session');
	return session;
}

function liveVb6Session(): vscode.DebugSession | undefined {
	const session = vscode.debug.activeDebugSession;
	return session?.type === 'vb6dbg' ? session : undefined;
}

type WarmUp = { outcome: string; waitedMs: number; note?: string };

/**
 * Waits until the replay has drained so the call does not race the debugger's attach.
 * Returns undefined when there is no live session, which leaves the invoke unchanged.
 */
async function waitForReplayDrain(token: vscode.CancellationToken): Promise<WarmUp | undefined> {
	const session = liveVb6Session();
	if (!session) return undefined;
	const started = Date.now();
	const deadline = started + WARMUP_TIMEOUT_MS;
	const done = (outcome: string, note?: string): WarmUp => ({
		outcome,
		waitedMs: Date.now() - started,
		...(note ? { note } : {}),
	});
	for (;;) {
		if (token.isCancellationRequested)
			throw new Error('invocation cancelled while the debugger was still replaying; nothing was called');
		const live = liveVb6Session();
		if (live?.id !== session.id) return done('session-ended');

		let status: any;
		let statusError: string | undefined;
		try {
			status = await live.customRequest('vb6/status', { compact: true });
		} catch (error) {
			// Transient while the adapter attaches: keep polling until the deadline instead of giving up.
			statusError = error instanceof Error ? error.message : String(error);
			status = undefined;
		}
		if (status?.replayDrained === true) return done('drained');
		if (status?.state === 'target-exited' || status?.state === 'component-rejected')
			return done(status.state, `the target is ${status.state}; the replay will not drain, so the call went out without waiting`);
		if (status?.stopped === true)
			return done('stopped', 'the target is stopped at a breakpoint during warm-up; the call went out before replay drained');
		if (Date.now() >= deadline) {
			const note = `the call went out before replay drained (waited ${WARMUP_TIMEOUT_MS / 1000} s${statusError ? `; last vb6/status error: ${statusError}` : ''})`;
			console.warn(`vb6dbg: ${note}`);
			return done('timeout', note);
		}
		await delay(250);
	}
}

function toolResult(value: unknown): vscode.LanguageModelToolResult {
	return new vscode.LanguageModelToolResult([
		new vscode.LanguageModelTextPart(JSON.stringify(value, null, 2)),
	]);
}