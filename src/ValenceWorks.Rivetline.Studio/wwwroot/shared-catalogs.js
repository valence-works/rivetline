import { app } from './application.js';
const keyOf = item => item.id + '@' + item.version;
const titleOf = kind => kind === 'preset' ? 'Preset' : 'Capability';
const target = (path, params) => '#/catalogs' + path + '?' + new URLSearchParams(params);

export async function sharedCatalogs(ui, mode, query) {
  const { node, view, heading, api, panel, button, link, p, label, definitions, navigate } = ui;
  const page = node('div', { class: 'catalog shared' }, p('Opening catalogs…', 'hint'));
  const publishing = mode === 'publish', reviewing = mode === 'review';
  const title = publishing ? 'Publish a version' : reviewing ? 'Review import' : 'Shared catalogs';
  view.replaceChildren(heading(title, publishing ? 'Share a saved preset or capability with other workspaces.'
    : reviewing ? 'Check the exact version and its dependencies before adding it locally.'
      : 'Browse published presets and capabilities. You choose which versions to bring into this workspace.'), page);
  try {
    const [sources, presets, capabilities] = await Promise.all([api('/catalogs'), api('/presets'), api('/capabilities')]);
    if (!page.isConnected) return;
    const available = sources.filter(s => !publishing || s.canPublish);
    if (!available.length) {
      page.replaceChildren(panel(sources.length ? 'Read-only connections' : 'No shared catalogs',
        p('Configure a catalog on the worker or start the local catalog service. See Shared catalogs in docs/studio.md.', 'hint'),
        link('Application presets', '#/presets')));
      return;
    }
    const local = [...presets.map(e => ({ kind: 'preset', key: e.key, name: e.definition.name })),
      ...capabilities.map(c => ({ kind: 'capability', key: keyOf(c), name: c.title }))];
    const source = available.find(s => s.id === query.get('source')) ?? (!query.has('source') ? available[0] : null);
    if (!source) throw new Error('This catalog connection is unavailable.');
    const base = '/catalogs/' + source.id;
    const endpoint = source.url.startsWith('http://catalog:8080/') ? 'Local catalog service' : source.url;
    const back = target('', { source: source.id });
    const change = hash => { page.inert = true; navigate(hash); };
    const picker = node('select', {}, available.map(s => new Option(s.name + ' · ' + s.access, s.id)));
    picker.value = source.id;
    picker.onchange = () => change(target(publishing ? '/publish' : '', { ...Object.fromEntries(query), source: picker.value }));
    const connection = label(publishing ? 'Publish to' : 'Catalog', picker, endpoint);
    const cancel = link('Cancel', back, 'button');
    if (!publishing && !reviewing) {
      const search = node('input', { type: 'search', placeholder: 'Search by name, ID or version', 'aria-label': 'Search shared catalog' });
      const results = node('div', {}, p('Loading published versions…', 'hint'));
      const actions = node('div', { class: 'actions' }, button('Refresh', () => navigate(back)),
        source.canPublish ? link('Publish a version', target('/publish', { source: source.id }), 'button primary') : p('Read only', 'hint'));
      page.replaceChildren(node('section', { class: 'panel stack' }, connection, actions, search), results);
      let items;
      try { items = await api(base); }
      catch (error) { results.replaceChildren(p(error.message, 'form-error')); return; }
      function display() {
        const matches = items.filter(i => [i.name, i.key, i.kind].join(' ').toLowerCase().includes(search.value.trim().toLowerCase()));
        results.replaceChildren(...matches.map(item => {
          const present = local.some(e => e.key === item.key && e.kind === item.kind);
          return node('article', { class: 'panel catalog-entry' },
            node('div', { class: 'catalog-identity' }, node('div', {}, node('h2', {}, item.name), p(item.key, 'hint')),
              node('span', { class: 'status' }, titleOf(item.kind))),
            node('div', { class: 'actions' }, link('Review import', target('/review', { source: source.id,
              kind: item.kind, key: item.key, digest: item.digest }), 'button'), present ? p('Version exists locally', 'hint') : null));
        }));
        if (!matches.length) results.append(node('div', { class: 'empty' }, items.length ? 'No matching versions.' : 'No versions published yet.'));
      }
      search.oninput = display;
      display();
      return;
    }
    const selection = { kind: query.get('kind'), key: query.get('key'), digest: query.get('digest') };
    if (publishing) {
      const choose = node('select', {}, new Option('Choose a local version', ''), local.map((i, index) =>
        new Option(titleOf(i.kind) + ' · ' + i.name + ' · ' + i.key, index)));
      const selected = local.findIndex(i => i.kind === selection.kind && i.key === selection.key);
      choose.value = selected === -1 ? '' : String(selected);
      choose.onchange = () => change(target('/publish', { source: source.id,
        ...(choose.value ? { kind: local[choose.value].kind, key: local[choose.value].key } : {}) }));
      page.replaceChildren(node('section', { class: 'panel stack' }, connection, label('Local version', choose),
        p(source.access === 'public' ? 'Anyone with access to this catalog can read everything you publish here.'
          : 'Only readers with access to this private catalog can see this version.', 'hint')));
      if (selected === -1) {
        page.append(p(local.length ? 'Select a saved version to review its contents.' : 'Save a preset or capability first.', 'hint'),
          node('div', { class: 'actions action-foot' }, link('Application presets', '#/presets'), link('Capabilities', '#/capabilities'), cancel));
        return;
      }
    } else page.replaceChildren(panel(source.name + ' · ' + source.access, p(endpoint, 'hint')));
    const review = node('div', {}, p(`Checking compatibility with ${app.name}…`, 'hint'));
    page.append(review);
    let response;
    try { response = await api(base + (publishing ? '/prepare' : '/review'), selection); }
    catch (error) { review.replaceChildren(p(error.message, 'form-error'), cancel); return; }
    if (!page.isConnected) return;
    const { entry, item, missing } = response;
    const packages = graph => graph.roots.map(r => r.id + ' ' + r.version).join(', ');
    if (missing) {
      const options = ui.state.sources.filter(source => !source.archived && !source.builtIn);
      const sourceId = node('select', {}, new Option('Choose a trusted package source', ''), options.map(s => new Option(s.name, s.id)));
      const error = node('p', { class: 'form-error', role: 'alert' });
      const resolve = button('Review packages', async () => {
        if (!sourceId.value) return;
        resolve.disabled = true;
        error.textContent = '';
        try {
          for (const graph of missing) {
            const review = await api('/dependency-reviews', { forApplication: true, platform: app.platform,
              targetFramework: app.targetFramework, sourceId: sourceId.value, packages: graph.roots });
            const pinned = await api('/discovery?reviewId=' + review.id);
            if (pinned.graphSha256 !== graph.sha256) throw new Error('Package versions or contents differ from the published graph.');
          }
          if (page.isConnected) await navigate(location.hash);
        } catch (failure) { error.textContent = failure.message; resolve.disabled = false; }
      }, 'primary');
      resolve.disabled = true;
      sourceId.onchange = () => { resolve.disabled = !sourceId.value; };
      review.replaceChildren(panel(item.name, p('Resolve these packages locally before importing. Studio will verify each dependency graph against the published fingerprint.', 'hint'),
        ...missing.map(graph => node('details', { class: 'action-foot' }, node('summary', {}, packages(graph)), node('code', {}, graph.sha256))),
        node('div', { class: 'stack' }, label('Package source', sourceId), link('Manage package sources', '#/sources'), error,
          node('div', { class: 'actions' }, resolve, cancel))));
      return;
    }
    const caps = entry.capability ? [entry.capability] : entry.presets.flatMap(e => e.capabilities ?? []);
    const selectedPlan = entry.presets.filter(e => e.includeReference != null).at(-1)?.includeReference;
    const versions = local.filter(i => i.kind === item.kind && i.key.split('@')[0] === item.key.split('@')[0]);
    const names = values => [...new Set(values)].join(', ');
    const rows = [[titleOf(item.kind), item.key], ['Target', app.name]];
    if (entry.presets.length > 1) rows.push(['Base presets', names(entry.presets.slice(0, -1).map(keyOf))]);
    if (selectedPlan) rows.push(['Built-in capability', app.title]);
    if (entry.presets.length && caps.length) rows.push(['Bundled capabilities', names(caps.map(keyOf))]);
    if (caps.length) rows.push(['Contributions', names(caps.flatMap(c => c.contributions))]);
    if (entry.graphs?.length) rows.push(['Package roots', names(entry.graphs.map(packages))]);
    if (!publishing && versions.length) rows.push(['Already local', names(versions.map(v => v.key))]);
    const error = node('p', { class: 'form-error', role: 'alert' });
    const submit = button(publishing ? (source.access === 'public' ? 'Publish publicly' : 'Publish privately') : 'Import version', async () => {
      submit.disabled = true;
      try {
        await api(base + (publishing ? '/publish' : '/import'), item);
        if (page.isConnected) await navigate(publishing ? back : item.kind === 'preset' ? '#/presets' : '#/capabilities',
          publishing ? 'Published ' + item.key + ' to ' + source.name + '.' : 'Imported ' + item.key + ' from ' + source.name + '.');
      } catch (failure) { error.textContent = failure.message; submit.disabled = false; }
    }, 'primary');
    review.replaceChildren(panel(item.name, definitions(rows),
      node('details', { class: 'action-foot' }, node('summary', {}, 'Full declaration and SHA-256'),
        node('code', {}, item.digest), node('pre', {}, JSON.stringify(response.document, null, 2))),
      p(publishing ? 'Published versions cannot be overwritten. Check names, descriptions and mappings for sensitive information.'
        : 'Existing recipes and versions stay unchanged. No packages are installed or builds started.', 'hint'),
      error, node('div', { class: 'actions action-foot' }, submit, cancel)));
  } catch (error) { page.replaceChildren(p(error.message, 'form-error'), link('Shared catalogs', '#/catalogs')); }
}
