// Client for `sift-engine serve` (docs/PROTOCOL.md). No `vscode` imports: usable from plain node tests.
import { ChildProcess, spawn } from 'child_process';
import { EventEmitter } from 'events';
import * as readline from 'readline';

export interface Hit {
  line: number;
  col: number;
  text: string;
  spans: [number, number][];
}
export interface FileResult {
  path: string;
  matches: number;
  truncated: boolean;
  hits: Hit[];
}
export interface DoneInfo {
  files: number;
  matches: number;
  lines_sent: number;
  elapsed_ms: number;
  plan: 'index' | 'scan' | 'disk';
  cancelled: boolean;
  [k: string]: unknown;
}

export type EngineEvent =
  | { ev: 'files'; id: number | null; files: FileResult[] }
  | ({ ev: 'done'; id: number | null } & DoneInfo)
  | { ev: 'error'; id: number | null; kind: string; message: string }
  | { ev: 'index_progress'; id: number | null; root: string; files_done: number; files_total: number }
  | { ev: 'index_ready'; id: number | null; root: string; files: number; elapsed_ms: number; [k: string]: unknown }
  | { ev: 'status'; id: number | null; [k: string]: unknown }
  | { ev: 'ok'; id: number | null };

export type EventHandler = (ev: EngineEvent) => void;

export interface EngineOptions {
  /** Absolute path of the sift-engine executable. */
  path: string;
  cwd?: string;
  /** Engine stderr (logs) and client diagnostics. */
  log?: (text: string) => void;
}

/**
 * One lazily started engine process. `request` starts it when needed. Handlers are registered per request
 * id and removed once the request's terminal event arrives; events nobody waits for (id null, or a
 * finished request) go to the 'unsolicited' event. When the process dies, pending handlers receive a
 * synthetic error of kind "engine", 'exit' is emitted, and the next request starts a fresh process
 * (after emitting 'start' again, so the owner can re-send configure / open_folder).
 *
 * Events: 'start' (process spawned), 'exit' (message: string, unexpected: boolean), 'unsolicited' (ev).
 */
export class EngineClient extends EventEmitter {
  private proc: ChildProcess | undefined;
  private handlers = new Map<number, { cmd: string; fn: EventHandler }>();
  private nextId = 0;
  private stopping = false;
  launchCount = 0;

  constructor(private readonly opts: EngineOptions) {
    super();
  }

  get running(): boolean {
    return this.proc !== undefined;
  }

  private start(): ChildProcess {
    const proc = spawn(this.opts.path, ['serve'], {
      cwd: this.opts.cwd,
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
    });
    this.proc = proc;
    this.stopping = false;
    this.launchCount++;
    let ended = false;
    const end = (message: string) => {
      if (ended) return;
      ended = true;
      if (this.proc === proc) this.proc = undefined;
      const unexpected = !this.stopping;
      if (this.proc === undefined) this.stopping = false;
      const pending = [...this.handlers.values()];
      this.handlers.clear();
      for (const h of pending) {
        try {
          h.fn({ ev: 'error', id: null, kind: 'engine', message });
        } catch (e) {
          this.opts.log?.(`handler failed: ${e}\n`);
        }
      }
      this.emit('exit', message, unexpected);
    };
    proc.stdin?.on('error', () => { /* broken pipe: 'exit'/'close' reports it */ });
    proc.stderr?.setEncoding('utf8');
    proc.stderr?.on('data', (d: string) => this.opts.log?.(d));
    proc.on('error', (e) => end(`could not run ${this.opts.path}: ${e.message}`));
    proc.on('close', (code, signal) =>
      end(`the Sift engine stopped (${signal ? 'signal ' + signal : 'exit code ' + code})`));
    if (proc.stdout) {
      proc.stdout.setEncoding('utf8');
      const rl = readline.createInterface({ input: proc.stdout, crlfDelay: Infinity });
      rl.on('line', (line) => this.onLine(line));
    }
    this.emit('start');
    return proc;
  }

  private onLine(line: string): void {
    line = line.trim();
    if (!line) return;
    let ev: EngineEvent;
    try {
      ev = JSON.parse(line) as EngineEvent;
    } catch {
      this.opts.log?.(`unparseable engine line: ${line.slice(0, 200)}\n`);
      return;
    }
    const h = typeof ev.id === 'number' ? this.handlers.get(ev.id) : undefined;
    if (!h) {
      this.emit('unsolicited', ev);
      return;
    }
    if (isTerminal(h.cmd, ev)) this.handlers.delete(ev.id as number);
    try {
      h.fn(ev);
    } catch (e) {
      this.opts.log?.(`handler failed: ${e}\n`);
    }
  }

  /** Sends a command (without id); returns the id assigned. Starts the engine if it is not running. */
  request(cmd: { cmd: string; [k: string]: unknown }, fn?: EventHandler): number {
    const proc = this.proc ?? this.start();
    const id = ++this.nextId;
    if (fn) this.handlers.set(id, { cmd: cmd.cmd, fn });
    // `id`/`cmd` first for readable logs; spread last so callers cannot override the id.
    const line = JSON.stringify({ id, ...cmd }) + '\n';
    try {
      proc.stdin?.write(line);
    } catch (e) {
      this.opts.log?.(`write failed: ${e}\n`);
    }
    return id;
  }

  /** Cancel a search. No reply. A no-op when the engine is not running. */
  cancel(target: number): void {
    if (!this.proc) return;
    this.request({ cmd: 'cancel', target });
  }

  /** `shutdown`, close stdin, kill after `graceMs` if the process lingers. Resolves when it has exited. */
  shutdown(graceMs = 2000): Promise<void> {
    const proc = this.proc;
    if (!proc) return Promise.resolve();
    this.stopping = true;
    return new Promise<void>((resolve) => {
      const timer = setTimeout(() => {
        try { proc.kill(); } catch { /* gone */ }
      }, graceMs);
      timer.unref?.();
      proc.once('close', () => {
        clearTimeout(timer);
        resolve();
      });
      try {
        proc.stdin?.write(JSON.stringify({ id: ++this.nextId, cmd: 'shutdown' }) + '\n');
        proc.stdin?.end();
      } catch {
        try { proc.kill(); } catch { /* gone */ }
      }
    });
  }

  /** Kill without ceremony (e.g. before swapping the engine path). */
  kill(): void {
    this.stopping = true;
    try { this.proc?.kill(); } catch { /* gone */ }
  }
}

/** Whether `ev` ends the request that sent `cmd`. */
function isTerminal(cmd: string, ev: EngineEvent): boolean {
  switch (cmd) {
    case 'search':
      // io/index/internal errors are followed by a `done`; query/protocol errors are not.
      return ev.ev === 'done' || (ev.ev === 'error' && (ev.kind === 'query' || ev.kind === 'protocol' || ev.kind === 'engine'));
    case 'open_folder':
      return ev.ev === 'index_ready' || ev.ev === 'ok' || ev.ev === 'error';
    default:
      return ev.ev === 'ok' || ev.ev === 'status' || ev.ev === 'error';
  }
}
