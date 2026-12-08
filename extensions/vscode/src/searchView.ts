import * as crypto from 'crypto';
import * as vscode from 'vscode';

export interface SearchState {
  query: string;
  caseSensitive: boolean;
  wholeWord: boolean;
  regex: boolean;
  include: string;
  /** Empty = use the sift.skip setting (built-in list by default). */
  skip: string;
  folder: string;
}

export interface FolderChoice {
  label: string;
  path: string;
}

export class SearchViewProvider implements vscode.WebviewViewProvider {
  static readonly viewType = 'sift.searchView';
  private view?: vscode.WebviewView;
  private ready = false;
  state: SearchState = {
    query: '', caseSensitive: false, wholeWord: false, regex: false, include: '', skip: '', folder: '',
  };
  folders: FolderChoice[] = [];
  skipPlaceholder = 'Built-in list';
  status = { text: '', error: false };
  running = false;

  private readonly _onSearch = new vscode.EventEmitter<SearchState>();
  readonly onSearch = this._onSearch.event;
  private readonly _onStop = new vscode.EventEmitter<void>();
  readonly onStop = this._onStop.event;
  private readonly _onBrowse = new vscode.EventEmitter<void>();
  readonly onBrowse = this._onBrowse.event;
  private readonly _onFolder = new vscode.EventEmitter<string>();
  readonly onFolderChanged = this._onFolder.event;

  constructor(private readonly extUri: vscode.Uri) {}

  resolveWebviewView(view: vscode.WebviewView): void {
    this.view = view;
    this.ready = false;
    view.webview.options = { enableScripts: true, localResourceRoots: [vscode.Uri.joinPath(this.extUri, 'media')] };
    view.webview.html = this.html(view.webview);
    view.webview.onDidReceiveMessage((m) => {
      switch (m?.type) {
        case 'ready':
          this.ready = true;
          this.pushAll();
          break;
        case 'state':
          this.mergeState(m.state);
          break;
        case 'search':
          this.mergeState(m.state);
          this._onSearch.fire(this.state);
          break;
        case 'stop':
          this._onStop.fire();
          break;
        case 'folder':
          if (typeof m.path === 'string' && m.path) {
            this.state = { ...this.state, folder: m.path };
            this._onFolder.fire(m.path);
          }
          break;
        case 'browse':
          this._onBrowse.fire();
          break;
      }
    });
    view.onDidDispose(() => {
      if (this.view === view) this.view = undefined;
      this.ready = false;
    });
  }

  /** Accepts only the fields the webview owns, with type checks (the webview is not trusted blindly). */
  private mergeState(s: Partial<SearchState> | undefined): void {
    if (!s || typeof s !== 'object') return;
    const next = { ...this.state };
    if (typeof s.query === 'string') next.query = s.query;
    if (typeof s.include === 'string') next.include = s.include;
    if (typeof s.skip === 'string') next.skip = s.skip;
    if (typeof s.caseSensitive === 'boolean') next.caseSensitive = s.caseSensitive;
    if (typeof s.wholeWord === 'boolean') next.wholeWord = s.wholeWord;
    if (typeof s.regex === 'boolean') next.regex = s.regex;
    this.state = next;
  }

  private post(msg: unknown): void {
    if (this.view && this.ready) void this.view.webview.postMessage(msg);
  }
  private pushAll(): void {
    this.post({
      type: 'init', state: this.state, folders: this.folders, skipPlaceholder: this.skipPlaceholder,
      status: this.status, running: this.running,
    });
  }

  update(patch: Partial<SearchState>): void {
    this.state = { ...this.state, ...patch };
    this.post({ type: 'state', state: this.state, folders: this.folders });
  }
  setFolders(folders: FolderChoice[]): void {
    this.folders = folders;
    this.post({ type: 'state', state: this.state, folders });
  }
  setSkipPlaceholder(p: string): void {
    this.skipPlaceholder = p;
    this.post({ type: 'placeholder', skipPlaceholder: p });
  }
  focusInput(): void {
    this.post({ type: 'focus', select: true });
  }
  setStatus(text: string, error = false): void {
    this.status = { text, error };
    this.post({ type: 'status', status: this.status });
  }
  setRunning(r: boolean): void {
    this.running = r;
    this.post({ type: 'running', running: r });
  }

  private html(webview: vscode.Webview): string {
    const nonce = crypto.randomBytes(16).toString('base64');
    const uri = (f: string) => webview.asWebviewUri(vscode.Uri.joinPath(this.extUri, 'media', f));
    const csp = ["default-src 'none'", `style-src ${webview.cspSource}`, `script-src 'nonce-${nonce}'`].join('; ');
    return `<!DOCTYPE html>
<html lang="en"><head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<link rel="stylesheet" href="${uri('search.css')}">
<title>Sift</title>
</head><body>
<div class="row input-wrap">
  <input id="query" type="text" placeholder="Search" aria-label="Search query" spellcheck="false" autocomplete="off">
  <div class="toggles">
    <button id="tCase" class="toggle" role="switch" aria-checked="false" title="Match Case (Alt+C)" aria-label="Match Case">Aa</button>
    <button id="tWord" class="toggle" role="switch" aria-checked="false" title="Match Whole Word (Alt+W)" aria-label="Match Whole Word"><u>ab</u></button>
    <button id="tRegex" class="toggle" role="switch" aria-checked="false" title="Use Regular Expression (Alt+R)" aria-label="Use Regular Expression">.*</button>
  </div>
</div>
<label for="include">Files</label>
<input id="include" type="text" placeholder="e.g. cs, json, Makefile  (* = any text file)" spellcheck="false" autocomplete="off">
<label for="skip">Skip folders</label>
<input id="skip" type="text" placeholder="Built-in list" spellcheck="false" autocomplete="off">
<label for="folder">In folder</label>
<select id="folder" aria-label="Folder to search"></select>
<button id="go" class="primary">Search</button>
<div id="status" role="status" aria-live="polite"></div>
<script nonce="${nonce}" src="${uri('search.js')}"></script>
</body></html>`;
  }
}
