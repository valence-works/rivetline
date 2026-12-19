import { app, targetName, primary } from './application.js';
export const contributionName = id => app.labels[id]?.title ?? id;
const key = c => c.id + '@' + c.version;
const home = '#/contributions';

export async function contributionList(api, snapshot) {
  const locals = await api('/contributions');
  const builtin = JSON.parse(snapshot.catalog).contributions;
  const rules = JSON.parse(snapshot.mappings).rules;
  return [...builtin.map(c => ({ ...c, key: c.id, title: contributionName(c.id), description: app.labels[c.id]?.description,
    builtin: true, mapping: rules.find(r => r.contribution === c.id) })),
    ...locals.map(c => ({ ...c, key: key(c) }))];
}

export async function contributionsPage(ui, create, query) {
  const { node, view, api, heading, panel, definitions, label, link, primaryLink, p, button, navigate } = ui;
  const page = node('div', { class: create ? 'detail-grid pilot capability-editor' : 'catalog' }, p('Reading catalog…', 'hint'));
  const existing = query.get('map');
  view.replaceChildren(heading(create ? existing ? 'Map contribution' : 'Create contribution' : 'Contributions',
    create ? `Describe one reusable behavior and choose how ${app.name} provides it.` :
      'Combine these behaviors in capabilities. Each host supplies its own implementation.',
    create ? [] : [primaryLink('Create contribution', home + '/new')]), page);
  const snapshot = await api('/composition-inspection');
  const items = await contributionList(api, snapshot);
  if (!page.isConnected) return;
  if (!create) {
    const search = node('input', { type: 'search', placeholder: 'Search contributions, features or packages', 'aria-label': 'Search contributions' });
    const cards = items.map(c => {
      const m = c.mapping;
      const packages = m?.packages.map(p => p.id ?? p) ?? [];
      const map = home + '/new?map=' + encodeURIComponent(c.key);
      const copy = home + '/new?from=' + encodeURIComponent(c.key);
      const card = node('article', { class: 'catalog-entry panel' },
        node('div', { class: 'actions' }, node('h2', {}, c.title), node('span', { class: 'status' }, c.builtin ? 'Catalog' : 'Local')),
        p(c.key, 'hint'), c.description ? p(c.description) : null,
        c.requires.length ? p('Requires ' + c.requires.map(contributionName).join(', '), 'hint') : null,
        m ? node('details', {}, node('summary', {}, `${app.name} · ` + m.features.length + ' direct features'),
          definitions([['Packages', packages.join(', ') || `Included in ${app.name}`], ['Features', m.features.join(', ') || 'None'],
            ['Settings', m.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value).join(', ') || 'None'],
            ['Package files', (m.assemblyPackages ?? m.assets.map(a => a.destination)).join(', ') || 'None']]))
          : p(`No ${app.name} mapping yet.`, 'hint'),
        node('div', { class: 'actions' }, m ? primaryLink('Use in capability', '#/capabilities/new?use=' + encodeURIComponent(c.key))
          : primaryLink('Create host mapping', map), link('Make a copy', copy, 'button'),
          !c.builtin ? node('a', { class: 'button', download: c.key + '.json', href: 'data:application/json;charset=utf-8,' +
            encodeURIComponent(JSON.stringify({ id: c.id, version: c.version, title: c.title, description: c.description, requires: c.requires }, null, 2)) },
          'Export declaration') : null));
      return card;
    });
    const empty = p('No matching contributions.', 'hint');
    empty.hidden = true;
    search.oninput = () => {
      for (const card of cards) card.hidden = !card.textContent.toLowerCase().includes(search.value.trim().toLowerCase());
      empty.hidden = cards.some(card => !card.hidden);
    };
    page.replaceChildren(search, ...cards, empty);
    return;
  }

  const source = items.find(c => c.key === (existing || query.get('from')));
  if (existing && (!source || source.mapping)) throw new Error('Choose an unmapped contribution.');
  const original = source?.mapping;
  let inventory = await api('/discovery' + (original?.reviewId ? '?reviewId=' + original.reviewId : ''));
  if (!page.isConnected) return;
  const name = node('input', { value: source?.title ?? '', maxlength: 60, disabled: !!existing });
  const slug = s => s.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  const id = node('input', { value: existing ? source.id : source ? slug(source.title) + '-copy' : '', maxlength: 64, disabled: !!existing });
  const version = node('input', { value: existing ? source.version : '1.0.0', maxlength: 32, disabled: !!existing });
  const description = node('textarea', { rows: 2, maxlength: 500, disabled: !!existing }, source?.description ?? '');
  let custom = false;
  name.oninput = () => { if (!custom) id.value = slug(name.value); };
  id.oninput = () => { custom = !!id.value; };
  const needs = items.filter(c => c.key !== existing).map(c => node('label', { class: 'mapping-feature' },
    node('input', { type: 'checkbox', value: c.key, disabled: !!existing, checked: !!source?.requires.includes(c.key) }),
    node('span', {}, c.title, node('small', { class: 'hint' }, c.key))));
  const checked = rows => rows.filter(r => r.firstChild.checked).map(r => r.firstChild.value);
  const enabled = node('input', { type: 'checkbox', checked: !!existing || !!original || query.has('bind'), disabled: !!existing });
  const controls = node('div');
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = p('', 'form-error');
  const save = button(existing ? 'Save mapping' : 'Save contribution', persist, 'primary');
  const file = node('input', { type: 'file', accept: '.json' });
  function populate(c) {
    if (!c?.title || !c.id || !c.version || !Array.isArray(c.requires) || c.requires.some(k => !items.some(i => i.key === k)))
      throw new Error('Choose a declaration with known contribution requirements.');
    name.value = c.title;
    id.value = c.id;
    custom = true;
    version.value = c.version;
    description.value = c.description ?? '';
    for (const row of needs) row.firstChild.checked = c.requires.includes(row.firstChild.value);
    refresh();
  }
  file.onchange = async () => {
    try { if (file.files.length) populate(JSON.parse(await file.files[0].text())); }
    catch (e) { error.textContent = e.message; }
  };
  const discover = sourceBrowser(ui, async review => {
    const next = await api('/discovery' + (review ? '?reviewId=' + review.id : ''));
    inventory = next;
    renderMapping();
    refresh();
  }, existing ? null : populate, query);
  const form = node('div', {}, panel('Declaration', label('Contribution name', name),
    node('div', { class: 'fields' }, label('Identifier', id), label('Version', version)),
    label('Description', description), node('details', {}, node('summary', {}, 'Required contributions'),
      node('div', { class: 'pilot-list' }, needs)),
    existing ? null : node('details', {}, node('summary', {}, 'Import declaration'), file)),
    panel('Host mapping', node('label', { class: 'mapping-feature' }, enabled, `Map to ${app.name} ${targetName(app.primary)}`), controls));
  page.replaceChildren(form, node('aside', {}, panel('Preview', summary, error,
    node('div', { class: 'actions action-foot' }, save, link('Cancel', home, 'button')))));
  let readMapping;
  function renderMapping() {
    const { features, packages, host, reviewId, graphSha256 } = inventory;
    function row(value, title, detail, selected) {
      return node('label', { class: 'mapping-feature' }, node('input', { type: 'checkbox', value, checked: !!selected }),
        node('span', {}, node('code', {}, title), node('small', { class: 'hint' }, detail)));
    }
    const rows = features.map(f => row(f.id, f.id, (f.packageId ?? 'Host') + (f.description ? ' · ' + f.description : ''), original?.features.includes(f.id)));
    const extra = packages.filter(p => !p.included && p.staged).map(({ package: pkg }) =>
      row(pkg.id, pkg.id, pkg.version, original?.packages.some(p => (p.id ?? p) === pkg.id)));
    const assemblyPackages = packages.filter(p => !p.included && p.hasAssembly).map(({ package: pkg }) =>
      row(pkg.id, pkg.id + '.dll', `Stage in the ${targetName(app.primary)} asset directory`,
        original?.assemblyPackages?.includes(pkg.id) || original?.assets?.some(a => a.packageId === pkg.id)));
    const settings = features.flatMap(f => f.publicBooleanSettings.map(setting => {
      const field = node('select', { 'aria-label': f.id + '.' + setting }, node('option', { value: '' }, 'Default'),
        node('option', { value: 'true' }, 'True'), node('option', { value: 'false' }, 'False'));
      const prior = original?.settings.find(s => s.feature === f.id && s.name === setting);
      if (prior) field.value = String(prior.value);
      return { field, feature: f.id, name: setting, row: node('label', { class: 'pilot-feature' },
        node('span', {}, setting, node('small', { class: 'hint' }, f.id)), field) };
    }));
    function filter(list, text) {
      const search = node('input', { type: 'search', placeholder: text, 'aria-label': text });
      search.oninput = e => {
        e.stopPropagation();
        for (const row of list) row.hidden = !row.textContent.toLowerCase().includes(search.value.trim().toLowerCase());
      };
      return node('div', {}, search, node('div', { class: 'pilot-list' }, list));
    }
    controls.replaceChildren(p('Features come from pinned packages. Selecting a feature includes its package.', 'hint'),
      discover, reviewId ? node('details', {}, node('summary', {}, 'Reviewed packages'),
        packages.filter(p => !p.staged).map(p => node('div', {}, p.package.id + ' ' + p.package.version))) : '',
      node('h3', {}, `${targetName(app.primary)} features`), filter(rows, 'Filter by feature or package'),
      node('details', {}, node('summary', {}, 'Additional packages'), ...extra),
      node('details', {}, node('summary', {}, 'Boolean settings'), filter(settings.map(s => s.row), 'Filter settings')),
      node('details', {}, node('summary', {}, 'Package assemblies'), ...assemblyPackages));
    readMapping = () => {
      const selected = checked(rows);
      const files = checked(assemblyPackages);
      const owners = features.filter(f => selected.includes(f.id)).map(f => f.packageId);
      const additions = extra.map(r => r.firstChild.value).filter(k => owners.includes(k) || files.includes(k));
      return { host, features: selected, packages: [...new Set([...checked(extra), ...additions])],
        settings: settings.filter(s => s.field.value).map(s => ({ feature: s.feature, name: s.name, value: s.field.value === 'true' })),
        assemblyPackages: files, reviewId, graphSha256 };
    };
  }
  let timer, turn = 0, reviewed;
  function refresh() {
    clearTimeout(timer);
    const current = ++turn;
    controls.hidden = !enabled.checked;
    reviewed = null;
    save.disabled = true;
    error.textContent = '';
    const draft = { id: id.value.trim(), version: version.value.trim(), title: name.value.trim(),
      description: existing ? source.description : description.value.trim(), requires: existing ? source.requires : checked(needs), mapping: enabled.checked ? readMapping() : null };
    if (!draft.title || !draft.id || !draft.version) {
      summary.replaceChildren(p('Give the contribution a name and a version.', 'hint'));
      return;
    }
    summary.replaceChildren(p('Checking declaration…', 'hint'));
    timer = setTimeout(async () => {
      if (!page.isConnected) return;
      try {
        const result = await api('/contributions/preview', draft);
        if (turn !== current || !page.isConnected) return;
        const target = primary(result.plan), base = primary(snapshot.baseline);
        const added = target?.packages.filter(pkg => !base.packages.some(p => p.id === pkg.id));
        summary.replaceChildren(p(target ? `Keelchart validated the ${targetName(app.primary)} plan.` : 'Save the declaration now and map it to a host later.', 'notice'),
          target ? definitions([['Features', draft.mapping.features.join(', ') || 'None'],
            ['Added packages', added.map(p => p.id + ' ' + p.version).join(', ') || 'None'],
            ['Settings', target.settings.map(s => s.name + ' = ' + s.value).join(', ') || 'None'],
            ['Package files', target.assets.map(a => a.destination).join(', ') || 'None']]) : '',
          node('details', {}, node('summary', {}, 'View declaration'), node('pre', {}, JSON.stringify(result.definition, null, 2))));
        reviewed = result.definition;
        save.disabled = false;
      } catch (e) {
        if (turn === current) { summary.replaceChildren(); error.textContent = e.message; }
      }
    }, 200);
  }
  async function persist() {
    if (!reviewed || save.disabled) return;
    save.disabled = true;
    form.inert = true;
    try {
      await api('/contributions', reviewed);
      if (page.isConnected) await navigate(home, 'Saved ' + key(reviewed) + '.');
    } catch (e) {
      form.inert = false;
      error.textContent = e.message;
      save.disabled = false;
    }
  }
  renderMapping();
  form.addEventListener('input', e => { if (e.target !== file) refresh(); });
  refresh();
}

function sourceBrowser(ui, apply, populate, params) {
  const { node, api, state, p, label, link, button } = ui;
  const sources = state.sources.filter(s => !s.archived && !s.builtIn);
  const box = node('details', {}, node('summary', {}, 'Discover from package sources'));
  if (!sources.length) {
    box.append(p('Connect a NuGet feed, a mounted folder or an upload source to inspect additional packages.', 'hint'),
      link('Package sources', '#/sources'));
    return box;
  }
  const source = node('select', {}, sources.map(s => new Option(s.name, s.id)));
  const query = node('input', { type: 'search', placeholder: 'Package ID or pattern' });
  const prerelease = node('input', { type: 'checkbox' });
  const results = node('div', { class: 'stack', 'aria-live': 'polite' });
  const status = p('', 'form-error');
  let turn = 0;
  box.oninput = e => { e.stopPropagation(); turn++; results.replaceChildren(); status.textContent = ''; };
  async function run(action) {
    const current = ++turn;
    status.textContent = '';
    box.inert = true;
    try { await action(); }
    catch (e) { if (turn === current) status.textContent = e.message; }
    finally { box.inert = false; }
  }
  async function inspect(pkg) {
    const sourceId = source.value;
    const metadata = await api('/discovery/inspect', { sourceId, package: pkg });
    const details = [p(pkg.id + ' ' + pkg.version), ...metadata.features.map(f => p(f.id + ' · ' + (f.description || f.displayName || f.packageId), 'hint'))];
    if (metadata.diagnostic) details.push(p(metadata.diagnostic, 'hint'));
    if (populate) for (const c of metadata.contributions) details.push(button('Use declaration · ' + c.title, () => run(() => populate(c))));
    if (metadata.features.length) details.push(button('Resolve dependencies', () => run(async () => {
      const review = await api('/dependency-reviews', { platform: app.platform, sourceId, packages: [pkg], targetFramework: app.targetFramework });
      results.replaceChildren(p('Review ' + review.packages.length + ` packages for ${app.name}.`),
        node('div', { class: 'pilot-list' }, review.packages.map(p => node('div', {}, p.id + ' ' + p.version + ' · ' + p.sourceName))),
        p('Applying the graph resets the native selections below.', 'hint'),
        button('Use reviewed packages', () => run(async () => {
          await apply(review);
          results.replaceChildren(p(pkg.id + ' ' + pkg.version + ' selected.'));
          box.open = false;
        })));
    })));
    results.replaceChildren(...details);
  }
  async function search(offset = 0) {
    const root = '/package-sources/' + source.value;
    const args = new URLSearchParams({ query: query.value.trim(), offset, prerelease: prerelease.checked });
    const page = await api(root + '/browse?' + args);
    results.replaceChildren(...page.packages.map(pkg => button(pkg.id + ' · ' + pkg.version, () => run(async () => {
      const versions = await api(root + '/versions?' + new URLSearchParams({ package: pkg.id, prerelease: prerelease.checked }));
      const version = node('select', {}, versions.map(v => new Option(v.version, v.version)));
      results.replaceChildren(label(pkg.id, version), button('Inspect package', () => run(() => inspect({ id: pkg.id, version: version.value }))));
    }))));
    if (!page.packages.length) results.append(p('No packages found.', 'hint'));
    if (page.nextOffset != null) results.append(button('Next page', () => run(() => search(page.nextOffset))));
  }
  box.append(label('Package source', source), query, node('label', { class: 'mapping-feature' }, prerelease, 'Include prereleases'),
    node('div', { class: 'actions' }, button('Find packages', () => run(() => search())),
      button(`Reset to ${app.name}`, () => run(async () => { await apply(null); results.replaceChildren(); }))), results, status);
  if (params.get('source') && params.get('package') && params.get('version') && sources.some(s => s.id === params.get('source'))) {
    source.value = params.get('source');
    box.open = true;
    query.value = params.get('package');
    prerelease.checked = params.get('version').includes('-');
    run(() => inspect({ id: query.value, version: params.get('version') }));
  }
  return box;
}
