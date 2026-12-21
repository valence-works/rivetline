import { app } from './application.js';

// Inspect the latest listed version per package. This never changes the mounted host inventory.
export function feedFeatures(ui, page, back, review, params, candidates, selectionSize, missing = '') {
  const { node, p, api, button, link, label, definitions } = ui;
  const sources = ui.state.sources.filter(s => !s.archived && !s.builtIn);
  const close = button('Back to host', () => { request?.abort(); back(); });
  const selectionLabel = n => { close.textContent = n ? 'View selection (' + n + ')' : 'Back to host'; };
  selectionLabel(selectionSize);
  let request, offset = 0;
  if (!sources.length) return page.replaceChildren(ui.panel('Connect a package source',
    p('Choose a NuGet feed, a mounted folder or uploaded packages to browse their features.'),
    node('div', { class: 'actions' }, link('Package sources', '#/sources', 'button primary'), close)));
  const source = node('select', {}, sources.map(s => new Option(s.name, s.id)));
  if (sources.some(s => s.id === params.get('source'))) source.value = params.get('source');
  const query = node('input', { type: 'search', placeholder: 'All packages', maxlength: 100 });
  const previews = node('input', { type: 'checkbox', checked: params.get('prerelease') === 'true' });
  const start = button('Scan packages', scan, 'primary');
  const stop = button('Stop', () => request.abort());
  stop.hidden = true;
  const status = p('', 'hint');
  status.setAttribute('role', 'status');
  const warnings = node('div');
  const search = node('input', { type: 'search', placeholder: 'Search features, packages or categories',
    'aria-label': 'Search feed features' });
  const runtime = node('select', { 'aria-label': 'Runtime' });
  const controls = node('div', { class: 'feature-tools' }, search, runtime);
  const count = node('p', { class: 'hint', 'aria-live': 'polite' });
  const list = node('div', { class: 'feed-declarations' });
  const pages = node('div', { class: 'explore-bar feature-pages' });
  const results = node('section', { class: 'explore-surface feed-results', hidden: true }, controls, count, list, pages);
  const form = node('section', { class: 'explore-surface feed-scan' },
    node('div', { class: 'explore-bar' }, node('h2', {}, 'Browse feed features'), close),
    missing ? p('Find a provider for ' + missing + '. Choose a source and scan packages, then review one compatible provider. Your feature selection is preserved.', 'notice') : null,
    p('Inspect the latest listed version of up to 500 packages. Studio caches downloads without enabling features.', 'hint'),
    node('div', { class: 'feed-scan-fields' }, label('Package source', source), label('Package filter', query),
      node('label', { class: 'check' }, previews, 'Include prereleases'), start, stop), status, warnings);
  page.replaceChildren(form, results);
  const rows = [];
  const size = 20;
  search.oninput = runtime.onchange = () => { offset = 0; render(); };
  source.onchange = query.oninput = previews.onchange = () => {
    results.hidden = true;
    status.textContent = '';
    warnings.replaceChildren();
  };

  function render() {
    const term = search.value.toLowerCase().trim();
    const matches = rows.filter(({ feature: f, pkg }) =>
      (!runtime.value || f.runtimeKinds.includes(runtime.value) || runtime.value === '?' && !f.runtimeKinds.length) &&
      [f.id, f.manifestId, f.displayName, f.description, pkg.id, ...f.categories].some(v => v?.toLowerCase().includes(term)));
    count.textContent = matches.length + ' of ' + rows.length + ' features';
    list.replaceChildren(...matches.slice(offset, offset + size).map(({ feature: f, pkg }) => {
      const compatible = !f.runtimeKinds.length || f.runtimeKinds.includes(app.runtimeKind);
      const options = candidates(f, pkg);
      const choose = options.map(option => {
        const input = node('input', { type: 'checkbox', checked: option.selected });
        input.onchange = () => selectionLabel(option.toggle(input.checked));
        return node('label', { class: 'check' }, input, 'Include on ' + option.name);
      });
      const open = button('Review package', () => review({ sourceId: source.value, packages: [pkg] }));
      return node('details', { class: 'feed-feature' },
        node('summary', {}, node('span', {}, node('span', { class: 'feature-title' }, f.displayName || f.id),
          p(pkg.id + ' · ' + pkg.version, 'hint')),
          node('span', { class: 'feature-tag' }, f.runtimeKinds.join(', ') || 'Runtime unspecified')),
        f.description ? p(f.description) : null,
        definitions([['Manifest ID', f.manifestId], ['Host feature', f.id],
          ['Categories', f.categories.join(' · ') || 'Unspecified'], ['Requires', f.requires.join(', ') || 'None declared'],
          ['Public Boolean settings', f.publicBooleanSettings.join(', ') || 'None declared'],
          ['Package SHA-512', node('code', {}, pkg.sha512)]]),
        choose.length ? node('div', { class: 'actions' }, choose) : compatible ? open :
          p(Object.values(app.additionalTargets ?? {}).some(t => f.runtimeKinds.includes(t.runtimeKind))
            ? 'This version is outside the pinned packages for this host.'
            : 'No configured host declares this runtime.', 'hint'));
    }));
    if (!matches.length) list.append(p('No matches. Try a different search or runtime.', 'hint'));
    function move(step) {
      offset += step;
      render();
      controls.scrollIntoView({ block: 'start' });
      list.querySelector('summary')?.focus({ preventScroll: true });
    }
    const prev = button('Previous', () => move(-size)), next = button('Next', () => move(size));
    prev.disabled = !offset;
    next.disabled = offset + size >= matches.length;
    pages.hidden = matches.length <= size;
    pages.replaceChildren(p('Page ' + (1 + offset / size) + ' of ' + Math.ceil(matches.length / size), 'hint'),
      node('div', { class: 'actions' }, prev, next));
  }

  async function scan() {
    request = new AbortController();
    const { signal } = request;
    const seen = new Set(), errors = [];
    let inspected = 0, cursor = 0, limited = false;
    rows.length = offset = 0;
    results.hidden = start.hidden = source.disabled = previews.disabled = query.disabled = true;
    stop.hidden = false;
    warnings.replaceChildren();
    status.textContent = 'Reading package list…';
    try {
      // Bound work on large or non-paging feeds. Never assume a feed only lists NuGet artifacts.
      for (let n = 0; n < 25; n++) {
        const args = new URLSearchParams({ query: query.value.trim(), prerelease: previews.checked, offset: cursor });
        const batch = await api('/package-sources/' + source.value + '/browse?' + args, undefined, signal);
        const queue = batch.packages.filter(pkg => {
          const key = pkg.id.toLowerCase();
          if (seen.has(key) || key.startsWith('@')) return false;
          seen.add(key);
          return true;
        });
        async function inspect() {
          while (queue.length && form.isConnected && !signal.aborted) {
            const item = queue.shift();
            try {
              const info = await api('/discovery/inspect', { sourceId: source.value, package: item, allRuntimes: true }, signal);
              if (!form.isConnected || signal.aborted) return;
              for (const feature of info.features) rows.push({ feature, pkg: info.package });
              if (info.diagnostic && !['No host feature manifest.', 'No declared features.'].includes(info.diagnostic))
                errors.push(item.id + ' · ' + info.diagnostic);
            } catch (e) {
              if (!signal.aborted) errors.push(item.id + ' · ' + e.message);
            }
            if (!signal.aborted) status.textContent = ++inspected + ' packages checked · ' + rows.length + ' features found…';
          }
        }
        await Promise.all([inspect(), inspect(), inspect()]);
        if (!form.isConnected || signal.aborted || batch.nextOffset == null) break;
        limited = n === 24 || batch.nextOffset <= cursor;
        if (limited) break;
        cursor = batch.nextOffset;
      }
    } catch (e) {
      if (!signal.aborted) errors.push(e.message);
    } finally {
      stop.hidden = true;
      start.hidden = source.disabled = previews.disabled = query.disabled = false;
    }
    if (!form.isConnected) return;
    status.textContent = (signal.aborted ? 'Stopped. ' : errors.length || limited ? 'Partial results. ' : '') +
      inspected + ' packages checked · ' + rows.length + ' features found.' +
      (limited ? ' Narrow the package filter to see more.' : '');
    if (errors.length) warnings.append(node('details', {}, node('summary', {}, errors.length + ' inspection issues'),
      errors.map(text => p(text, 'hint'))));
    rows.sort((a, b) => a.feature.manifestId.localeCompare(b.feature.manifestId));
    search.value = missing;
    runtime.replaceChildren(new Option('All runtimes', ''));
    const kinds = new Set(rows.flatMap(r => r.feature.runtimeKinds.length ? r.feature.runtimeKinds : ['?']));
    for (const kind of [...kinds].sort()) runtime.add(new Option(kind === '?' ? 'Runtime unspecified' : kind, kind));
    results.hidden = !rows.length;
    render();
  }
}
