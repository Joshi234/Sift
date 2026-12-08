import * as vscode from 'vscode';
import { DoneInfo, EngineClient, EngineEvent } from './engine';
import { resolveEngine } from './resolve';
import { FileNode, LineNode, Node, openMatch, ResultsProvider } from './results';
import { SearchState, SearchViewProvider } from './searchView';

const fmt = (n: number): string => n.toLocaleString('en-US');
const plural = (n: number, w: string): string => `${fmt(n)} ${w}${n === 1 ? '' : 's'}`;

interface IndexState {
  building: boolean;
  done: number;
  total: number;
  files?: number;
}

class Controller implements vscode.Disposable {
  readonly results = new ResultsProvider();
  readonly view: SearchViewProvider;
  readonly tree: vscode.TreeView<Node>;
  private readonly out = vscode.window.createOutputChannel('Sift');
  private readonly bar = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 0);
  private barTimer: NodeJS.Timeout | undefined;
  private engine: EngineClient | undefined;
  private engineSig = '';
  private searchId: number | undefined;
  private openedRoot = '';
  private index: IndexState = { building: false, done: 0, total: 0 };
  /** Text for the status line from the last search (empty when none). */
  private searchText = '';
  private searchError = false;
  private notified = false;

  constructor(private readonly ctx: vscode.ExtensionContext) {
    this.view = new SearchViewProvider(ctx.extensionUri);
    this.tree = vscode.window.createTreeView<Node>('sift.results', { treeDataProvider: this.results });
    this.bar.command = 'sift.search';
    this.setRunning(false);
    this.refreshFolders();
    this.applyConfigToView();
    if (!this.view.state.folder) this.view.update({ folder: this.defaultFolder() });
  }

  dispose(): void {
    if (this.barTimer) clearTimeout(this.barTimer);
    this.tree.dispose();
    this.out.dispose();
    this.bar.dispose();
  }

  private get cfg(): vscode.WorkspaceConfiguration {
    return vscode.workspace.getConfiguration('sift');
  }

  private defaultFolder(): string {
    return vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? '';
  }

  // ---- engine -------------------------------------------------------------------------------------------

  /** The engine client, created (not started) on first use; null with a message shown when it cannot be found. */
  private getEngine(): EngineClient | undefined {
    const r = resolveEngine({ enginePath: this.cfg.get<string>('enginePath'), extensionPath: this.ctx.extensionPath });
    if (!r.ok) {
      this.fail(r.error);
      if (!this.notified) {
        this.notified = true;
        void vscode.window.showErrorMessage(r.error, 'Open Settings').then((c) => {
          if (c) void vscode.commands.executeCommand('workbench.action.openSettings', 'sift.enginePath');
        });
      }
      return undefined;
    }
    if (this.engine && this.engineSig !== r.path) {
      void this.engine.shutdown(500);
      this.engine = undefined;
    }
    if (!this.engine) {
      this.engineSig = r.path;
      this.out.appendLine(`engine: ${r.path} (${r.source})`);
      const e = new EngineClient({ path: r.path, log: (t) => this.out.append(t) });
      e.on('start', () => this.onEngineStart(e));
      e.on('exit', (msg: string, unexpected: boolean) => this.onEngineExit(e, msg, unexpected));
      e.on('unsolicited', (ev: EngineEvent) => this.onIndexEvent(ev));
      this.engine = e;
    }
    return this.engine;
  }

  /** Called every time a process is spawned: configure it, and (re)open the folder after a restart. */
  private onEngineStart(e: EngineClient): void {
    e.request({ cmd: 'configure', cache_enabled: this.cfg.get<boolean>('useIndex', true) });
    if (e.launchCount > 1 && this.openedRoot) {
      const root = this.openedRoot;
      this.openedRoot = '';
      queueMicrotask(() => this.openFolder(root));
    }
  }

  private onEngineExit(e: EngineClient, msg: string, unexpected: boolean): void {
    if (this.engine !== e) return;
    this.index = { building: false, done: 0, total: 0 };
    this.bar.hide();
    if (unexpected) {
      this.out.appendLine(`engine exited: ${msg}`);
      this.searchId = undefined;
      this.setRunning(false);
      this.fail(`${msg[0].toUpperCase()}${msg.slice(1)}. It restarts on the next search.`);
    }
  }

  /** Index folder in the background so searches are fast. */
  private openFolder(root: string): void {
    if (!root || !this.cfg.get<boolean>('useIndex', true)) return;
    const e = this.getEngine();
    if (!e) return;
    this.openedRoot = root;
    const skip = this.cfg.get<string | null>('skip', null);
    const cmd: { cmd: string; root: string; include: string; skip?: string } = {
      cmd: 'open_folder', root, include: this.cfg.get<string>('include', ''),
    };
    if (typeof skip === 'string') cmd.skip = skip;
    e.request(cmd, (ev) => this.onIndexEvent(ev));
  }

  private onIndexEvent(ev: EngineEvent): void {
    switch (ev.ev) {
      case 'index_progress':
        this.index = { building: true, done: ev.files_done, total: ev.files_total };
        this.bar.text = `$(sync~spin) Sift: indexing ${fmt(ev.files_done)}/${fmt(ev.files_total)}`;
        this.bar.tooltip = `Sift is indexing ${ev.root}`;
        if (this.barTimer) clearTimeout(this.barTimer);
        this.bar.show();
        break;
      case 'index_ready':
        this.index = { building: false, done: 0, total: 0, files: ev.files };
        this.bar.text = `$(check) Sift: ${fmt(ev.files)} files indexed`;
        this.bar.tooltip = `Sift index of ${ev.root} is up to date (${ev.elapsed_ms} ms)`;
        this.bar.show();
        if (this.barTimer) clearTimeout(this.barTimer);
        this.barTimer = setTimeout(() => this.bar.hide(), 4000);
        break;
      case 'error':
        if (ev.kind === 'engine') return; // reported by onEngineExit
        this.out.appendLine(`index error (${ev.kind}): ${ev.message}`);
        this.index = { building: false, done: 0, total: 0 };
        this.bar.hide();
        if (!this.searchText) this.fail(ev.message);
        return;
      default:
        return;
    }
    this.renderStatus();
  }

  // ---- status line --------------------------------------------------------------------------------------

  private renderStatus(): void {
    if (this.searchError) return;
    const parts: string[] = [];
    if (this.searchText) parts.push(this.searchText);
    if (this.index.building) parts.push(`indexing ${fmt(this.index.done)}/${fmt(this.index.total)}`);
    else if (!this.searchText && this.index.files !== undefined) parts.push(`${plural(this.index.files, 'file')} indexed`);
    this.view.setStatus(parts.join(' · '));
  }

  private setSearchText(text: string): void {
    this.searchText = text;
    this.searchError = false;
    this.renderStatus();
  }

  private fail(text: string): void {
    this.searchText = text;
    this.searchError = true;
    this.view.setStatus(text, true);
  }

  private setRunning(r: boolean): void {
    this.view.setRunning(r);
    void vscode.commands.executeCommand('setContext', 'sift.running', r);
  }

  // ---- searching ----------------------------------------------------------------------------------------

  start(s: SearchState): void {
    if (!s.query) {
      this.setSearchText('Enter something to search for.');
      return;
    }
    const folder = s.folder || this.defaultFolder();
    if (!folder) {
      this.fail('Open a folder or choose one to search in.');
      return;
    }
    const e = this.getEngine();
    if (!e) return;
    this.notified = false;

    const cfg = this.cfg;
    const maxFiles = Math.max(1, cfg.get<number>('maxFiles', 2000));
    const cfgSkip = cfg.get<string | null>('skip', null);
    const cmd: Record<string, unknown> & { cmd: string } = {
      cmd: 'search',
      root: folder,
      query: s.query,
      case: s.caseSensitive,
      word: s.wholeWord,
      regex: s.regex,
      include: s.include.trim() || cfg.get<string>('include', ''),
      max_per_file: Math.max(1, cfg.get<number>('maxPerFile', 1000)),
      max_total: Math.max(1, cfg.get<number>('maxTotal', 50000)),
    };
    const skip = s.skip.trim();
    if (skip) cmd.skip = skip;
    else if (typeof cfgSkip === 'string') cmd.skip = cfgSkip;

    this.results.reset(folder);
    this.searchText = '';
    this.searchError = false;
    this.setRunning(true);
    this.view.setStatus('Searching…');
    if (folder !== this.openedRoot) this.openFolder(folder);

    let matches = 0;
    let shown = 0;
    let files = 0;
    // The engine cancels the previous search itself; its events are ignored by id below.
    const id: number = e.request(cmd, (ev) => {
      if (this.searchId !== id) return;
      switch (ev.ev) {
        case 'files':
          for (const f of ev.files) {
            files++;
            matches += f.matches;
            if (shown < maxFiles) {
              shown++;
              this.results.add(f);
            }
          }
          this.view.setStatus(`${plural(matches, 'match')} in ${plural(files, 'file')}…`);
          break;
        case 'done':
          this.searchId = undefined;
          this.setRunning(false);
          this.results.finish();
          this.setSearchText(summary(ev, files, matches, shown < files ? maxFiles : 0));
          break;
        case 'error':
          if (ev.kind === 'io' || ev.kind === 'index' || ev.kind === 'internal') {
            this.out.appendLine(`search ${ev.kind} error: ${ev.message}`);
            return; // a `done` follows
          }
          this.out.appendLine(`search ${ev.kind} error: ${ev.message}`);
          this.searchId = undefined;
          this.setRunning(false);
          this.results.finish();
          this.fail(ev.kind === 'engine' ? ev.message : cleanError(ev.message));
          break;
        default:
          break;
      }
    });
    this.searchId = id;
  }

  stop(): void {
    const id = this.searchId;
    if (id === undefined) return;
    this.searchId = undefined;
    this.engine?.cancel(id);
    this.results.finish();
    this.setRunning(false);
    this.setSearchText(`Stopped · ${plural(this.results.fileCount, 'file')} with matches so far`);
  }

  clear(): void {
    this.stop();
    this.results.reset('');
    this.setSearchText('');
  }

  // ---- folder -------------------------------------------------------------------------------------------

  refreshFolders(): void {
    this.view.setFolders(
      (vscode.workspace.workspaceFolders ?? []).map((f) => ({ label: f.name, path: f.uri.fsPath })),
    );
  }

  setFolder(p: string): void {
    this.view.update({ folder: p });
    this.openFolder(p);
  }

  async browse(): Promise<void> {
    const r = await vscode.window.showOpenDialog({
      canSelectFolders: true, canSelectFiles: false, canSelectMany: false,
      defaultUri: vscode.Uri.file(this.view.state.folder || this.defaultFolder() || '/'),
      openLabel: 'Search This Folder',
    });
    if (r?.[0]) this.setFolder(r[0].fsPath);
    else this.view.update({}); // re-sync the dropdown
  }

  // ---- config -------------------------------------------------------------------------------------------

  applyConfigToView(): void {
    const skip = this.cfg.get<string | null>('skip', null);
    this.view.setSkipPlaceholder(
      typeof skip !== 'string' ? 'Built-in list (node_modules, .git, …)'
        : skip.trim() ? `${skip.trim()}  (sift.skip)` : 'Nothing skipped (sift.skip)',
    );
  }

  onConfigChanged(e: vscode.ConfigurationChangeEvent): void {
    if (!e.affectsConfiguration('sift')) return;
    this.applyConfigToView();
    if (e.affectsConfiguration('sift.enginePath')) {
      this.notified = false;
      this.searchId = undefined;
      this.setRunning(false);
      this.engine?.kill();
      this.engine = undefined;
      this.openedRoot = '';
    }
    if (e.affectsConfiguration('sift.useIndex')) {
      const on = this.cfg.get<boolean>('useIndex', true);
      this.engine?.request({ cmd: 'configure', cache_enabled: on });
      if (on) this.openFolder(this.view.state.folder);
    }
    if (e.affectsConfiguration('sift.include') || e.affectsConfiguration('sift.skip') || e.affectsConfiguration('sift.enginePath')) {
      this.openFolder(this.view.state.folder);
    }
  }

  rebuildIndex(): void {
    const e = this.getEngine();
    if (!e) return;
    const root = this.view.state.folder;
    e.request({ cmd: 'clear_cache' }, () => {
      this.openedRoot = '';
      this.openFolder(root);
    });
  }

  async shutdown(): Promise<void> {
    const e = this.engine;
    this.engine = undefined;
    await e?.shutdown(2000);
  }

  // ---- commands -----------------------------------------------------------------------------------------

  async stepMatch(dir: 1 | -1): Promise<void> {
    const lines = this.results.allLines();
    if (!lines.length) return;
    const sel = this.tree.selection[0];
    let idx = -1;
    if (sel?.kind === 'line') idx = lines.indexOf(sel);
    else if (sel?.kind === 'file') idx = lines.findIndex((l) => l.file === sel) - (dir === 1 ? 1 : 0);
    const next = lines[(idx + dir + lines.length) % lines.length];
    await this.tree.reveal(next, { select: true, focus: false });
    await openMatch(next, true);
  }
}

function cleanError(m: string): string {
  return m.replace(/^invalid regex: /, 'Invalid regular expression: ');
}

function summary(d: DoneInfo, files: number, matches: number, cappedAt: number): string {
  const ms = typeof d.elapsed_ms === 'number' ? d.elapsed_ms : 0;
  const t = ms >= 1000 ? `${(ms / 1000).toFixed(2)} s` : `${ms.toFixed(1)} ms`;
  let s = `${plural(d.matches ?? matches, 'match')} in ${plural(d.files ?? files, 'file')} · ${t} · ${d.plan}`;
  if (d.cancelled) s = `Stopped · ${s}`;
  if (cappedAt) s += ` · showing the first ${fmt(cappedAt)} files (sift.maxFiles)`;
  return s;
}

let controller: Controller | undefined;

export function activate(context: vscode.ExtensionContext): void {
  const c = (controller = new Controller(context));
  const focusSearch = async () => {
    await vscode.commands.executeCommand('sift.searchView.focus');
    c.view.focusInput();
  };

  context.subscriptions.push(
    c,
    vscode.window.registerWebviewViewProvider(SearchViewProvider.viewType, c.view, {
      webviewOptions: { retainContextWhenHidden: true },
    }),
    c.view.onSearch((s) => c.start(s)),
    c.view.onStop(() => c.stop()),
    c.view.onBrowse(() => void c.browse()),
    c.view.onFolderChanged((p) => c.setFolder(p)),
    vscode.workspace.onDidChangeWorkspaceFolders(() => {
      c.refreshFolders();
      const d = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? '';
      if (!c.view.state.folder && d) c.setFolder(d);
    }),
    vscode.workspace.onDidChangeConfiguration((e) => c.onConfigChanged(e)),
    vscode.commands.registerCommand('sift.search', async () => {
      const ed = vscode.window.activeTextEditor;
      let text = ed && !ed.selection.isEmpty ? ed.document.getText(ed.selection) : '';
      if (text.includes('\n')) text = '';
      if (text) c.view.update({ query: text });
      await focusSearch();
    }),
    vscode.commands.registerCommand('sift.searchInFolder', async (uri?: vscode.Uri) => {
      if (uri?.fsPath) c.setFolder(uri.fsPath);
      await focusSearch();
    }),
    vscode.commands.registerCommand('sift.stop', () => c.stop()),
    vscode.commands.registerCommand('sift.clear', () => c.clear()),
    vscode.commands.registerCommand('sift.nextMatch', () => c.stepMatch(1)),
    vscode.commands.registerCommand('sift.previousMatch', () => c.stepMatch(-1)),
    vscode.commands.registerCommand('sift.collapseAll', () =>
      vscode.commands.executeCommand('workbench.actions.treeView.sift.results.collapseAll')),
    vscode.commands.registerCommand('sift.copyPath', async (node?: Node) => {
      const n = node ?? c.tree.selection[0];
      if (!n) return;
      const f: FileNode = n.kind === 'file' ? n : (n as LineNode).file;
      await vscode.env.clipboard.writeText(f.result.path);
    }),
    vscode.commands.registerCommand('sift.rebuildIndex', () => c.rebuildIndex()),
    vscode.commands.registerCommand('sift.openMatch', (n: LineNode) => openMatch(n, true)),
  );

  // Warm the index for the workspace in the background.
  if (c.view.state.folder && vscode.workspace.getConfiguration('sift').get<boolean>('indexOnStartup', true)) {
    c.setFolder(c.view.state.folder);
  }
}

export async function deactivate(): Promise<void> {
  const c = controller;
  controller = undefined;
  await c?.shutdown();
}
