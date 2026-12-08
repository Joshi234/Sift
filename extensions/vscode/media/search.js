(function () {
  const vscode = acquireVsCodeApi();
  const $ = (id) => document.getElementById(id);
  const q = $('query'), inc = $('include'), skip = $('skip'), folder = $('folder'), go = $('go'), status = $('status');
  const toggles = { caseSensitive: $('tCase'), wholeWord: $('tWord'), regex: $('tRegex') };
  const BROWSE = '\u0000browse';
  let running = false;
  let current = '';

  const flag = (k) => toggles[k].getAttribute('aria-checked') === 'true';
  const setFlag = (k, v) => toggles[k].setAttribute('aria-checked', v ? 'true' : 'false');
  const read = () => ({
    query: q.value, include: inc.value, skip: skip.value,
    caseSensitive: flag('caseSensitive'), wholeWord: flag('wholeWord'), regex: flag('regex'),
  });
  const sync = () => vscode.postMessage({ type: 'state', state: read() });

  const fillFolders = (folders, selected) => {
    current = selected || '';
    folder.textContent = '';
    const list = (folders || []).slice();
    if (current && !list.some((f) => f.path === current)) list.push({ label: current, path: current });
    for (const f of list) {
      const o = document.createElement('option');
      o.value = f.path;
      o.textContent = f.label === f.path ? f.path : f.label + '  —  ' + f.path;
      o.title = f.path;
      folder.appendChild(o);
    }
    if (!list.length) {
      const o = document.createElement('option');
      o.value = '';
      o.textContent = '(no folder open)';
      folder.appendChild(o);
    }
    const b = document.createElement('option');
    b.value = BROWSE;
    b.textContent = 'Browse…';
    folder.appendChild(b);
    folder.value = current;
    folder.title = current;
  };
  const apply = (s, folders) => {
    if (s) {
      q.value = s.query; inc.value = s.include; skip.value = s.skip;
      for (const k in toggles) setFlag(k, s[k]);
    }
    fillFolders(folders, s && s.folder);
  };
  const setRunning = (r) => {
    running = r;
    go.textContent = r ? 'Stop' : 'Search';
    go.classList.toggle('stop', r);
  };
  const setStatus = (s) => {
    status.textContent = s ? s.text : '';
    status.classList.toggle('error', !!(s && s.error));
  };
  const search = () => vscode.postMessage({ type: 'search', state: read() });
  const stop = () => vscode.postMessage({ type: 'stop' });

  for (const k in toggles) toggles[k].addEventListener('click', () => { setFlag(k, !flag(k)); sync(); });
  for (const el of [q, inc, skip]) el.addEventListener('input', sync);
  go.addEventListener('click', () => (running ? stop() : search()));
  folder.addEventListener('change', () => {
    if (folder.value === BROWSE) {
      folder.value = current; // the host answers with a 'state' message if a folder is chosen
      vscode.postMessage({ type: 'browse' });
    } else if (folder.value) {
      current = folder.value;
      folder.title = current;
      vscode.postMessage({ type: 'folder', path: current });
    }
  });

  window.addEventListener('keydown', (e) => {
    const inField = e.target instanceof HTMLInputElement;
    if (e.key === 'Enter' && inField) { e.preventDefault(); search(); }
    else if (e.key === 'Escape' && running) { e.preventDefault(); stop(); }
    else if (e.altKey && !e.ctrlKey && !e.metaKey) {
      const k = { KeyC: 'caseSensitive', KeyW: 'wholeWord', KeyR: 'regex' }[e.code];
      if (k) { e.preventDefault(); setFlag(k, !flag(k)); sync(); }
    }
  });

  window.addEventListener('message', (ev) => {
    const m = ev.data;
    switch (m.type) {
      case 'init':
        skip.placeholder = m.skipPlaceholder;
        apply(m.state, m.folders); setStatus(m.status); setRunning(m.running);
        break;
      case 'state': apply(m.state, m.folders); break;
      case 'placeholder': skip.placeholder = m.skipPlaceholder; break;
      case 'status': setStatus(m.status); break;
      case 'running': setRunning(m.running); break;
      case 'focus': q.focus(); if (m.select) q.select(); break;
    }
  });
  vscode.postMessage({ type: 'ready' });
  q.focus();
})();
