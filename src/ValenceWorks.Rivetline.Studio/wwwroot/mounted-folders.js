// Browse one level at a time. Only the relative location belongs in the source.
export function chooseFolder({ api, node, button, p, label, task, navigate }) {
  const name = node('input', { required: true, maxlength: 60, placeholder: 'For example, Foundation packages' });
  const picker = node('div', { class: 'folder-picker' });
  const submit = document.getElementById('dialog-submit');
  let current;
  let request;

  task('Connect a mounted folder', [
    p('Choose a folder on the Studio worker. Studio reads packages from that folder and its subfolders.', 'hint'),
    picker, label('Package source name', name)
  ], 'Connect folder', async () => {
    if (!current) throw new Error('Choose an available folder.');
    const source = await api('/package-sources', { name: name.value, kind: 'Folder', location: current.location });
    await navigate('#/sources/' + source.id);
  });
  open('.');

  function enterPath(path) {
    current = null;
    submit.disabled = true;
    const input = node('input', { value: path, maxlength: 512, spellcheck: false });
    const go = () => open(input.value.trim() || '.');
    input.onkeydown = event => {
      if (event.key === 'Enter') { event.preventDefault(); go(); }
    };
    picker.replaceChildren(label('Folder within the mount', input, 'For example, team/packages. Use . for the root.'),
      node('div', { class: 'actions' }, button('Open folder', go), button('Back', () => open(path))));
    input.select();
  }

  async function open(path, offset = 0) {
    request?.abort();
    request = new AbortController();
    const { signal } = request;
    current = null;
    submit.disabled = true;
    const loading = node('p', { class: 'hint', role: 'status' }, 'Reading folders…');
    picker.replaceChildren(loading);
    try {
      const result = await api('/mounted-folders?' + new URLSearchParams({ path, offset }), undefined, signal);
      if (signal.aborted || !picker.isConnected) return;
      const { folder, children, archiveCount, previousOffset, nextOffset } = result;
      current = folder;
      const parts = folder.location === '.' ? [] : folder.location.split('/');
      const trail = node('nav', { class: 'folder-trail', 'aria-label': 'Selected folder' });
      for (const [level, part] of ['Mount root', ...parts].entries()) {
        if (level) trail.append(node('span', { 'aria-hidden': 'true' }, '/'));
        trail.append(level === parts.length ? node('span', { 'aria-current': 'location' }, part)
          : button(part, () => open(parts.slice(0, level).join('/') || '.'), 'text-action'));
      }
      trail.append(button('Enter path', () => enterPath(folder.location), 'text-action folder-jump'));
      const list = node('div', { class: 'folder-list' });
      for (const child of children) {
        const row = button(child, () => open([...parts, child].join('/')), 'folder-row');
        row.append(node('span', { 'aria-hidden': 'true' }, '›'));
        list.append(row);
      }
      if (archiveCount || !children.length) list.append(p(archiveCount
        ? archiveCount.toLocaleString() + ' .nupkg ' + (archiveCount === 1 ? 'file' : 'files') + ' in this folder'
        : 'No package archives or subfolders here.', 'hint'));
      const pages = node('div', { class: 'actions' },
        previousOffset != null ? button('Previous folders', () => open(path, previousOffset)) : null,
        nextOffset != null ? button('Next folders', () => open(path, nextOffset)) : null);
      picker.replaceChildren(trail, list);
      if (pages.childElementCount) picker.append(pages);
      picker.append(node('div', { class: 'folder-paths', role: 'status' },
        node('span', {}, 'Worker folder'), node('code', {}, folder.workerPath),
        folder.hostPath ? [node('span', {}, 'Host folder'), node('code', {}, folder.hostPath)] : null));
      submit.disabled = false;
      if (document.activeElement === document.body || document.activeElement === picker.closest('dialog'))
        (list.querySelector('button') || name).focus({ preventScroll: true });
    } catch (error) {
      if (signal.aborted || !picker.isConnected) return;
      picker.replaceChildren(p(error.message, 'form-error'),
        node('div', { class: 'actions' }, button('Retry', () => open(path, offset)),
          path !== '.' ? button('Mount root', () => open('.')) : null),
        p('Check RIVETLINE_LOCAL_FEEDS on the Docker host and the worker’s read permissions.', 'hint'));
    }
  }
}
