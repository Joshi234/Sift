import * as path from 'path';
import * as vscode from 'vscode';
import { FileResult, Hit } from './engine';

export class FileNode {
  readonly kind = 'file' as const;
  readonly lines: LineNode[];
  constructor(public readonly result: FileResult, public readonly uri: vscode.Uri, public readonly rel: string) {
    this.lines = result.hits.map((h) => new LineNode(h, this));
  }
}
export class LineNode {
  readonly kind = 'line' as const;
  constructor(public readonly hit: Hit, public readonly file: FileNode) {}
}
export type Node = FileNode | LineNode;

const MAX_TEXT = 240;

export class ResultsProvider implements vscode.TreeDataProvider<Node> {
  private files: FileNode[] = [];
  private sortedCache: FileNode[] | undefined;
  private root = '';
  private emitter = new vscode.EventEmitter<Node | undefined>();
  readonly onDidChangeTreeData = this.emitter.event;
  private timer: NodeJS.Timeout | undefined;

  get fileCount(): number {
    return this.files.length;
  }

  /** Start a new result set; `root` is the folder searched (paths are shown relative to it). */
  reset(root: string): void {
    this.files = [];
    this.sortedCache = undefined;
    this.root = root;
    this.flush();
  }

  add(r: FileResult): void {
    const rel = this.root ? path.relative(this.root, r.path) || r.path : r.path;
    this.files.push(new FileNode(r, vscode.Uri.file(r.path), rel));
    this.sortedCache = undefined;
    this.schedule();
  }

  /** Sorts by relative path (the protocol gives no ordering) and refreshes now. Call when the search is done. */
  finish(): void {
    this.files.sort(byRel);
    this.sortedCache = this.files;
    this.flush();
  }

  /** Debounced refresh while results stream in. */
  private schedule(): void {
    if (this.timer) return;
    this.timer = setTimeout(() => {
      this.timer = undefined;
      this.emitter.fire(undefined);
    }, 100);
  }

  flush(): void {
    if (this.timer) {
      clearTimeout(this.timer);
      this.timer = undefined;
    }
    this.emitter.fire(undefined);
  }

  /** All line nodes in display order (for next/previous). */
  allLines(): LineNode[] {
    return this.children().flatMap((f) => f.lines);
  }

  private children(): FileNode[] {
    // While streaming, show arrival order (no re-sorting on every refresh); sorted once done.
    return this.sortedCache ?? this.files;
  }

  getChildren(el?: Node): Node[] {
    if (!el) return this.children();
    return el.kind === 'file' ? el.lines : [];
  }

  getParent(el: Node): Node | undefined {
    return el.kind === 'line' ? el.file : undefined;
  }

  getTreeItem(el: Node): vscode.TreeItem {
    if (el.kind === 'file') {
      const r = el.result;
      const item = new vscode.TreeItem(el.rel, vscode.TreeItemCollapsibleState.Expanded);
      item.resourceUri = el.uri;
      item.description = r.truncated ? `${r.matches} · + more` : String(r.matches);
      item.tooltip = r.truncated
        ? `${r.path}\n${r.matches} matches; only some lines are shown (sift.maxPerFile / sift.maxTotal)`
        : `${r.path}\n${r.matches} matches`;
      item.contextValue = 'siftFile';
      item.iconPath = vscode.ThemeIcon.File;
      item.id = `f:${r.path}`;
      return item;
    }
    const h = el.hit;
    const prefix = `${h.line}: `;
    let text = h.text.replace(/\t/g, ' ');
    if (text.length > MAX_TEXT) text = text.slice(0, MAX_TEXT) + '…';
    const highlights: [number, number][] = [];
    for (const [s, e] of h.spans) {
      if (s >= MAX_TEXT) break;
      highlights.push([prefix.length + s, prefix.length + Math.min(e, MAX_TEXT)]);
    }
    const item = new vscode.TreeItem({ label: prefix + text, highlights }, vscode.TreeItemCollapsibleState.None);
    item.tooltip = `${el.file.rel}:${h.line}:${h.col}`;
    item.id = `l:${el.file.result.path}:${h.line}`;
    item.command = { command: 'sift.openMatch', title: 'Open Match', arguments: [el] };
    item.contextValue = 'siftLine';
    return item;
  }
}

function byRel(a: FileNode, b: FileNode): number {
  return a.rel < b.rel ? -1 : a.rel > b.rel ? 1 : 0;
}

export async function openMatch(node: LineNode, preserveFocus = true): Promise<void> {
  const h = node.hit;
  // `col` is a 1-based UTF-16 column in the original line: exactly VS Code's character + 1.
  const len = h.spans.length ? Math.max(0, h.spans[0][1] - h.spans[0][0]) : 0;
  const line = Math.max(0, h.line - 1);
  const col = Math.max(0, h.col - 1);
  const range = new vscode.Range(line, col, line, col + len);
  const editor = await vscode.window.showTextDocument(node.file.uri, { selection: range, preview: true, preserveFocus });
  editor.selection = new vscode.Selection(range.start, range.end);
  editor.revealRange(range, vscode.TextEditorRevealType.InCenter);
}
