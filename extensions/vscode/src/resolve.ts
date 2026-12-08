// Finds the sift-engine executable. No `vscode` imports.
import * as fs from 'fs';
import * as path from 'path';

export type Resolved = { ok: true; path: string; source: 'setting' | 'bundled' | 'path' } | { ok: false; error: string };

export interface ResolveOptions {
  enginePath?: string;
  extensionPath: string;
  platform?: NodeJS.Platform;
  pathEnv?: string;
}

const isFile = (p: string): boolean => {
  try {
    return fs.statSync(p).isFile();
  } catch {
    return false;
  }
};

function ensureExecutable(p: string, platform: NodeJS.Platform): void {
  if (platform === 'win32') return;
  try {
    fs.accessSync(p, fs.constants.X_OK);
  } catch {
    try {
      fs.chmodSync(p, 0o755);
    } catch {
      /* read-only install: spawn will report the failure */
    }
  }
}

export function resolveEngine(o: ResolveOptions): Resolved {
  const platform = o.platform ?? process.platform;
  const exe = platform === 'win32' ? 'sift-engine.exe' : 'sift-engine';

  const configured = (o.enginePath ?? '').trim().replace(/^"(.*)"$/, '$1');
  if (configured) {
    if (!isFile(configured)) {
      return { ok: false, error: `The setting sift.enginePath points to "${configured}", which is not a file.` };
    }
    ensureExecutable(configured, platform);
    return { ok: true, path: configured, source: 'setting' };
  }

  const bundled = path.join(o.extensionPath, 'bin', exe);
  if (isFile(bundled)) {
    ensureExecutable(bundled, platform);
    return { ok: true, path: bundled, source: 'bundled' };
  }

  const pathEnv = o.pathEnv ?? process.env.PATH ?? '';
  for (const dir of pathEnv.split(path.delimiter)) {
    if (!dir) continue;
    const p = path.join(dir.replace(/^"(.*)"$/, '$1'), exe);
    if (isFile(p)) return { ok: true, path: p, source: 'path' };
  }

  return {
    ok: false,
    error:
      `The Sift engine (${exe}) was not found. Install a Sift build for your platform, put ${exe} on your PATH, ` +
      `or set sift.enginePath.`,
  };
}
