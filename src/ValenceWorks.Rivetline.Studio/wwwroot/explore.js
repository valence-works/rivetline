import { illustration } from './journey.js';
import { app, targetName, foundationFor } from './application.js';
import { pilotEntries } from './catalog.js';
import { capabilityKey, provides } from './capabilities.js';
import { contributionList } from './contributions.js';
import { features } from './features.js';
import { providers, register } from './registries.js';

const root = '#/explore/';
const sections = { images: 'Images', packages: 'Packages', features: 'Features', capabilities: 'Capabilities' };

export async function explorePage(ui, tab, params) {
  const { node, view, heading, link, p, button } = ui;
  const tabs = app?.images ? { foundations: 'Foundations', ...sections } : sections;
  if (!Object.hasOwn(tabs, tab)) tab = app?.images && ui.cloud ? 'foundations' : 'images';
  const page = node('div', { class: 'explore stack' });
  view.replaceChildren(heading('Explore', tab === 'foundations'
    ? 'Choose an application to start with its pinned images and packages.'
    : tab === 'features' && !ui.cloud ? 'Combine features from several packages into a reusable capability.'
    : 'Find a starting point for your recipe.'),
    node('nav', { class: 'explore-tabs', 'aria-label': 'Explore' },
      Object.entries(tabs).map(([id, title]) => node('a', { href: root + id,
        'aria-current': tab === id ? 'page' : null }, title))), page);
  async function load() {
    page.replaceChildren(p('Loading ' + tabs[tab].toLowerCase() + '…', 'hint'));
    try {
      if (app && ui.cloud && !(ui.state.settings.customApplication && ui.state.settings.applicationOwner) && ['features', 'capabilities'].includes(tab))
        return await hostedCatalog(ui, page, tab);
      await ({ foundations, images, packages, features, capabilities })[tab](ui, page, params);
    } catch (e) {
      page.replaceChildren(p(e.message, 'form-error'), button('Try again', load), link('Recipes', '#/recipes'));
    }
  }
  await load();
}

function foundations(ui, page) {
  const { node, p, link, primaryLink, state, zero } = ui;
  const stock = state.bases.find(b => b.id === zero && !b.archived);
  function card(name, description, outputs, actions) {
    const art = node('div', { class: 'art' });
    art.innerHTML = illustration(outputs.length > 1);
    return node('article', { class: 'explore-surface foundation' }, art,
      node('div', {}, node('h2', {}, name), p(description, 'hint'),
        node('div', { class: 'pills' }, outputs.map(([label]) => node('span', { class: 'status' }, label))),
        node('details', {}, node('summary', {}, 'Pinned images'),
          outputs.map(([label, ref]) => node('div', {}, label, node('code', {}, ref))))),
      node('div', { class: 'actions' }, actions));
  }
  const query = '#/recipes/new?preset=' + encodeURIComponent(app.preset);
  const outputs = Object.entries(app.images).map(([id, ref]) => [targetName(id) + ' · ' + app.platform, ref]);
  page.replaceChildren(card(app.name, app.description, outputs, [
    primaryLink('Create recipe', query), link('Inspect preset', '#/inspect/' + app.baseline, 'button')]));
  if (stock && state.settings.templates.manual)
    page.append(card(stock.name, 'Choose packages and startup settings for a single application.',
      [['One image', stock.reference]], link('Choose packages', '#/recipes/new?base=' + zero, 'button')));
}

// Hosted users can inspect both plans and start a recipe without access to local authoring endpoints.
async function hostedCatalog(ui, page, tab) {
  const { node, p, link, primaryLink, api } = ui;
  const snapshot = await api('/composition-inspection');
  const query = '#/recipes/new?preset=' + encodeURIComponent(app.preset);
  if (tab === 'capabilities') {
    const capability = pilotEntries(snapshot).capabilities;
    return page.replaceChildren(node('article', { class: 'explore-surface stack' },
      node('h2', {}, capability.name), p(capability.description), p(app.name + ' · ' + capability.facts[0][1], 'hint'),
      node('div', { class: 'actions' }, primaryLink('Create recipe', query + '&add=' + app.reference),
        link('Inspect capability', '#/inspect/' + app.reference, 'button'))));
  }
  const filter = node('input', { type: 'search', placeholder: 'Find a feature or host', 'aria-label': 'Search features' });
  const targets = snapshot.baseline.targets;
  const results = node('div', { class: 'explore-surface' });
  function render() {
    const term = filter.value.trim().toLowerCase();
    const matches = targets.flatMap(t => {
      const base = new Set(t.closure.map(f => f.id));
      const all = new Set([...base, ...snapshot.reference.targets.find(r => r.id === t.id).closure.map(f => f.id)]);
      return [...all].sort().filter(id => (id + ' ' + targetName(t.id)).toLowerCase().includes(term)).map(id => {
        const extra = !base.has(id);
        return node('div', { class: 'explore-row' }, node('div', {}, node('code', {}, id), p(targetName(t.id), 'hint')),
          link(extra ? app.title : app.name, '#/inspect/' + (extra ? app.reference : app.baseline)));
      });
    });
    results.replaceChildren(...(matches.length ? matches : [p('No matching features. Try a host name.', 'hint')]));
  }
  filter.oninput = render;
  render();
  page.replaceChildren(node('div', { class: 'explore-bar' }, filter, primaryLink('Create recipe', query)), results);
}

async function images(ui, page, params) {
  const { node, p, link, primaryLink, button, state, api, registerBase, navigate, zero } = ui;
  const bases = state.bases.filter(b => !b.archived);
  const cloudBases = state.settings.registryBases;
  const registry = node('div', { class: 'explore-surface stack' });
  const saved = node('div', { class: 'explore-surface' },
    node('div', { class: 'explore-bar' }, node('h2', {}, 'Saved base images'),
      cloudBases && !state.settings.approvedImages?.length ? null :
        button(cloudBases ? 'Choose approved image' : 'Register by digest', () => registerBase(), 'text-action')),
    ...bases.map(b => node('div', { class: 'explore-row' },
      node('div', {}, link(b.name, '#/bases/' + b.id), p(b.reference.split('@')[0], 'hint')),
      node('div', { class: 'pills' }, b.platforms.map(t => node('span', { class: 'status' }, t))),
      ui.cloud && foundationFor(b.reference) ? link('Use foundation', foundationFor(b.reference), 'button')
        : state.settings.templates.manual ? link('Create recipe', '#/recipes/new?base=' + b.id, 'button') : null)),
    !bases.length ? p('No saved images. Register a digest to start a recipe.', 'hint') : null);
  if (!state.settings.registryPublishing && !cloudBases) return page.replaceChildren(saved);
  page.replaceChildren(registry, saved);
  const registries = await api('/registries');
  const publicHub = { id: zero, name: 'Docker Hub · Public', host: 'docker.io', namespace: '' };
  const options = [publicHub, ...registries];
  const selected = options.find(r => r.id === params.get('registry')) ?? publicHub;
  const choose = node('select', { 'aria-label': 'Registry' }, options.map(r => new Option(r.name, r.id)));
  choose.value = selected.id;
  choose.onchange = () => navigate(root + 'images?registry=' + choose.value);
  const connect = button('Connect registry', () => {
    const provider = node('select', {}, providers(ui).map(s => new Option(s, s)));
    ui.task('Connect a registry', [ui.label('Provider', provider),
      p('Use read access to browse private images. Publishing requires write access.', 'hint')], 'Continue', () => {
      setTimeout(() => register(ui, null, r => navigate(root + 'images?registry=' + r.id), provider.value), 0);
    });
  });
  const hub = selected.host === 'docker.io';
  const namespace = node('input', { value: selected.namespace, placeholder: 'Organization or username', spellcheck: false,
    'aria-label': 'Docker Hub namespace', maxlength: 128 });
  const repository = node('input', { type: 'text', placeholder: 'team/my-host', 'aria-label': 'Repository path', spellcheck: false });
  const tag = node('input', { type: 'text', placeholder: 'Tag or digest', 'aria-label': 'Image tag or digest', spellcheck: false });
  const results = node('div', { class: 'stack', 'aria-live': 'polite' });
  const lookup = node('form', { class: 'explore-bar' },
    node('h3', {}, 'Open a repository'), repository, tag, node('button', { type: 'submit' }, 'Look up'));
  const search = node('form', { class: 'explore-bar' }, choose,
    hub && !selected.namespace ? namespace : p([selected.host, selected.namespace].filter(Boolean).join('/'), 'hint'),
    node('button', { class: 'primary', type: 'submit' }, 'Browse repositories'));
  registry.replaceChildren(node('div', { class: 'explore-bar' }, node('h2', {}, 'Find an image'), connect), search,
    cloudBases ? p('Select a tag or paste a sha256 digest. Studio pins the Linux AMD64 version for hosted builds.', 'hint') : null,
    p(hub ? 'Browse public repositories by namespace, or open a repository directly for private access.'
      : 'If your account cannot list repositories, enter the path directly.', 'hint'), lookup, results);
  let generation = 0;
  function clear() { generation++; results.replaceChildren(); }
  for (const field of [namespace, repository, tag]) field.oninput = clear;
  namespace.oninput = () => { repository.value = tag.value = ''; clear(); };
  search.onsubmit = e => {
    e.preventDefault();
    repository.value = tag.value = '';
    if (hub && !namespace.value.trim()) { namespace.focus(); results.replaceChildren(p('Enter a Docker Hub namespace.', 'hint')); return; }
    browse({});
  };
  lookup.onsubmit = e => {
    e.preventDefault();
    let path = repository.value.trim();
    if (!path) { repository.focus(); return; }
    const prefix = namespace.value.trim();
    if (prefix && !path.startsWith(prefix + '/')) path = prefix + '/' + path;
    if (hub && !path.includes('/')) path = 'library/' + path;
    repository.value = path;
    browse({ repository: path, tag: tag.value.trim() || null });
  };
  async function browse(query, history = []) {
    const turn = ++generation;
    results.replaceChildren(p('Reading registry…', 'hint'));
    try {
      const data = await api('/registries/' + selected.id + '/browse', { ...query, hubNamespace: namespace.value.trim() });
      if (turn !== generation || !page.isConnected) return;
      if (data.reference) {
        const platforms = Object.keys(data.platforms);
        const linux = data.platforms['linux/amd64'];
        const reference = cloudBases && linux ? data.reference.split('@')[0] + '@' + linux : data.reference;
        const savedBase = bases.find(b => b.reference === reference);
        const approved = state.settings.approvedImages?.includes(reference);
        const usable = cloudBases ? !!linux : platforms.length > 0 && (!ui.cloud || approved);
        const pin = { name: savedBase?.name || (query.repository.split('/').pop() + ' ' + (query.tag.startsWith('sha256:') ? query.tag.slice(7, 19) : query.tag)).slice(0, 60),
          reference, platforms: cloudBases ? ['linux/amd64'] : platforms,
          registry: cloudBases && !approved ? selected : null, saved: savedBase };
        const hint = !usable ? cloudBases || !platforms.length ? 'This image has no compatible Linux platform for this build.'
          : 'This image is outside the approved catalog. Ask the workspace owner about registry bases.'
          : cloudBases ? 'Use a trusted Nuplane and CShells host. Studio checks the image metadata now and verifies all layers at build time.'
          : 'Confirm the host layout before building. Private bases also require pull access on the build worker.';
        results.replaceChildren(node('h3', {}, query.repository + (query.tag.startsWith('sha256:') ? '' : ':' + query.tag)),
          ...(cloudBases && linux ? [node('div', { class: 'explore-row' },
            node('span', { class: 'status' }, 'linux/amd64'), node('code', {}, reference))]
            : [node('code', {}, data.reference), ...platforms.map(platform => node('div', { class: 'explore-row' },
              node('span', { class: 'status' }, platform), node('code', {}, data.platforms[platform])))]),
          p(hint, usable ? 'hint' : 'form-error'),
          node('div', { class: 'actions' }, button('See tags', () => { tag.value = ''; browse({ repository: query.repository }); }),
            savedBase && pin.registry ? button('Reconnect pull access', () => registerBase(pin)) : null,
            savedBase ? (cloudBases ? primaryLink('View base image', '#/bases/' + savedBase.id) :
              state.settings.templates.manual ? primaryLink('Create recipe', '#/recipes/new?base=' + savedBase.id) : null) :
              usable ? button('Register base image', () => registerBase(pin), 'primary') : null));
        return;
      }
      const tags = !!query.repository;
      results.replaceChildren(node('h3', {}, tags ? 'Tags in ' + query.repository : 'Repositories'),
        data.items.length ? node('div', { class: 'explore-options' }, data.items.map(item => button(item, () => {
          if (tags) { tag.value = item; browse({ repository: query.repository, tag: item }); }
          else { repository.value = item; tag.value = ''; browse({ repository: item }); }
        }))) : p(data.next ? 'No matches on this page.' : 'No results. Try an exact repository or tag.', 'hint'),
        node('div', { class: 'actions' },
          history.length ? button('Previous page', () => browse(history.at(-1), history.slice(0, -1))) : null,
          data.next ? button('Next page', () => browse({ ...query, after: data.next }, [...history, query])) : null));
    } catch (e) {
      if (turn === generation) results.replaceChildren(p(e.message, 'form-error'), button('Retry', () => browse(query, history)));
    }
  }
}

function packages(ui, page, params, drafts = new Map()) {
  const { node, p, state, link, button, navigate, connectFeed, browsePackages, sourceType } = ui;
  const sources = state.sources.filter(s => !s.archived && !s.builtIn);
  const source = sources.find(s => s.id === params.get('source')) ?? sources[0];
  const choose = node('select', { 'aria-label': 'Package source' }, sources.map(s => new Option(s.name, s.id)));
  choose.onchange = () => {
    generation++;
    const next = new URLSearchParams({ source: choose.value });
    history.replaceState(history.state, '', root + 'packages?' + next);
    packages(ui, page, next, drafts);
    page.querySelector('select')?.focus({ preventScroll: true });
  };
  const details = node('div', { class: 'explore-surface stack', hidden: true, 'aria-live': 'polite' });
  const actions = node('div', { class: 'actions' }, button('Connect feed', connectFeed),
    ui.cloud ? null : button('Connect folder', ui.connectFolder), link('Manage sources', '#/sources'));
  if (!source) return page.replaceChildren(ui.panel('Connect a package source',
    p(ui.cloud ? 'Search a NuGet feed or upload package archives.'
      : 'Search a NuGet feed, browse a mounted folder or upload package archives.', 'hint'), actions));
  choose.value = source.id;
  let generation = 0;
  const selection = state.settings.templates.manual ? drafts.get(source.id) ?? new Map() : null;
  if (selection) drafts.set(source.id, selection);
  const create = selection && button('Create recipe from selection', () => {
    const query = new URLSearchParams({ source: source.id });
    for (const { id, version } of selection.values()) {
      query.append('package', id);
      query.append('version', version);
    }
    navigate('#/recipes/new?' + query);
  }, 'primary');
  if (create) create.hidden = !selection.size;
  const catalog = browsePackages(source, selection, () => {
    generation++;
    details.hidden = true;
    create.hidden = !selection.size;
  }, async item => {
    const turn = ++generation;
    details.hidden = false;
    details.replaceChildren(p('Inspecting ' + item.id + '…', 'hint'));
    details.scrollIntoView({ block: 'nearest' });
    const close = button('Close details', () => { generation++; details.hidden = true; });
    const query = new URLSearchParams({ source: source.id, package: item.id, version: item.version });
    const start = ui.state.settings.templates.manual ? ui.primaryLink('Create recipe', '#/recipes/new?' + query) : null;
    details.replaceChildren(node('div', { class: 'explore-bar' }, node('h2', {}, item.id), node('code', {}, item.version), close),
      node('div', { class: 'actions' }, start));
    if (ui.cloud && !(state.settings.customApplication && state.settings.applicationOwner)) return;
    const loading = p('Reading package metadata…', 'hint');
    const body = node('div', { class: 'stack' }, loading);
    details.append(body);
    try {
      const data = await ui.api('/discovery/inspect', { sourceId: source.id, package: item, allRuntimes: true });
      if (turn !== generation || !page.isConnected) return;
      body.replaceChildren(node('details', {}, node('summary', {}, 'SHA-512 · ' + source.name), node('code', {}, data.package.sha512)),
        ...(data.diagnostic ? [p(data.diagnostic, 'hint')] : []),
        ...data.features.map(f => node('div', {}, node('h3', {}, f.displayName || f.id), p(f.description || f.id, 'hint'),
          f.runtimeKinds.length ? p('Runtime · ' + f.runtimeKinds.join(', '), 'hint') : null,
          f.requires.length ? p('Requires ' + f.requires.join(', '), 'hint') : null)),
        ...data.contributions.map(c => node('div', {}, node('h3', {}, c.title + ' · ' + c.version), p(c.description ?? '', 'hint'))),
        ...(!data.contributions.length && data.features.length
          ? [p('Studio can suggest contributions from compatible features. Review new package versions before using them.', 'hint')] : []));
      if (!app) return;
      const primary = data.features.some(f => !f.runtimeKinds.length || f.runtimeKinds.includes(app.runtimeKind));
      if (data.features.length) {
        const selection = new URLSearchParams(query);
        selection.set('sha512', data.package.sha512);
        const secondary = data.features.some(f => Object.values(app.additionalTargets ?? {}).some(t => f.runtimeKinds.includes(t.runtimeKind)));
        if (primary || secondary) {
          if (!primary) selection.set('pinnedOnly', 'true');
          body.append(node('div', { class: 'actions' }, link('Explore features', root + 'features?' + selection, 'button'),
            ui.primaryLink('Suggest contributions', root + 'features?' + selection + '&suggest=true')));
        } else body.append(p('No host in this application uses the declared runtimes.', 'hint'));
      }
      if (data.contributions.length || primary)
        body.append(link('Open in contribution editor', '#/contributions/new?bind=1&' + query, 'button'));
      const profiles = await profilesFor(ui);
      if (turn !== generation || !page.isConnected) return;
      for (const profile of profiles) {
        const rules = JSON.parse(profile.snapshot.mappings).rules;
        const matching = rules.filter(rule => rule.packages?.some(pkg => pkg.id.toLowerCase() === item.id.toLowerCase()
          && pkg.version === item.version && pkg.sha512 === data.package.sha512));
        if (!matching.length) {
          if (rules.some(rule => rule.packages?.some(pkg => pkg.id.toLowerCase() === item.id.toLowerCase()
            && pkg.version === item.version && pkg.sha512 && pkg.sha512 !== data.package.sha512)))
            body.append(p(profile.name + ' pins different bytes for this package version. Its mapping does not apply.', 'hint'));
          continue;
        }
        const capability = pilotEntries(profile.snapshot).capabilities;
        const catalog = JSON.parse(profile.snapshot.catalog);
        const required = catalog.capabilities.find(c => c.id === capability.id).contributions;
        if (!matching.some(r => required.includes(r.contribution))) continue;
        body.append(node('div', { class: 'explore-row' },
          node('div', {}, node('h3', {}, profile.name + ' · ' + capability.name),
            p('Exact package match · ' + [...new Set(matching.map(r => targetName(r.target)))].join(', '), 'hint')),
          link('Review mapping', '#/inspect/' + app.reference + '?' + profile.query, 'button'),
          ui.primaryLink('Use capability', '#/recipes/new?' + profile.query + '&add=' + app.reference)));
      }
    } catch (e) {
      if (turn === generation) {
        loading.remove();
        body.append(p(e.message, 'form-error'));
      }
    }
  }, create);
  page.replaceChildren(node('div', { class: 'explore-bar' }, choose, p(sourceType(source), 'hint'), actions), details,
    node('div', { class: 'explore-surface' },
      selection ? p('Choose packages from one source. Switch back to see your selections. Dependencies can come from other trusted sources.', 'hint') : null,
      catalog));
}

async function profilesFor({ api, cloud }) {
  const pairs = cloud ? [] : (await api('/host-pairs')).filter(pair => pair.registered);
  return Promise.all([null, ...pairs].map(async pair => ({
    name: pair?.name ?? app.name, query: new URLSearchParams(pair ? { pair: pair.id } : { preset: app.preset }),
    snapshot: await api('/composition-inspection' + (pair ? '?hostPair=' + encodeURIComponent(pair.id) : ''))
  })));
}

async function capabilities(ui, page) {
  const { node, p, link, primaryLink, api, panel } = ui;
  if (!app) return page.replaceChildren(panel('Application profile required',
    p(ui.state.settings.applicationLibrary ? 'Choose an application to explore its capabilities.' : ui.cloud ? 'Use a local Studio worker with an application profile to explore capabilities.'
      : 'Install an application to discover capabilities, contributions and host mappings.', 'hint'),
    ui.state.settings.applicationLibrary ? primaryLink('Choose application', '#/applications') : ui.state.settings.applicationBundles ? primaryLink('Import application', '#/applications')
      : link('Set up a profile ↗', 'https://github.com/valence-works/rivetline/blob/main/docs/studio.md#application-profiles')));
  const [profiles, local] = await Promise.all([profilesFor(ui), api('/capabilities')]);
  const contributions = await contributionList(api, profiles[0].snapshot);
  const search = node('input', { type: 'search', placeholder: 'Search by capability, host, contribution or package', 'aria-label': 'Search capabilities' });
  const rows = [];
  function row(title, description, kind, actions, terms = []) {
    const element = node('article', { class: 'explore-row' }, node('div', {}, node('h3', {}, title), p(description, 'hint')),
      node('span', { class: 'status' }, kind), node('div', { class: 'actions' }, actions));
    rows.push({ element, text: [title, description, kind, ...terms].join(' ').toLowerCase() });
    return element;
  }
  const cards = profiles.map(profile => {
    const item = pilotEntries(profile.snapshot).capabilities;
    return row(item.name, profile.name + ' · ' + item.facts[0][1], 'Catalog',
      [link('Inspect', '#/inspect/' + app.reference + '?' + profile.query, 'button'),
        primaryLink('Create recipe', '#/recipes/new?' + profile.query + '&add=' + app.reference)], item.terms);
  });
  for (const c of local) {
    const key = encodeURIComponent(capabilityKey(c));
    cards.push(row(c.title, app.name + ' · ' + provides(c), c.version, [link('Inspect', '#/inspect/authored?key=' + key, 'button'),
      primaryLink('Create recipe', '#/recipes/new?preset=' + encodeURIComponent(app.preset) + '&capability=' + key)], c.contributions));
  }
  const parts = contributions.map(c => row(c.title, c.description || c.key, c.mapping ? 'Mapped' : 'Unmapped',
    [c.mapping ? link('Use in capability', '#/capabilities/new?use=' + encodeURIComponent(c.key), 'button') :
      link('Map to host', '#/contributions/new?map=' + encodeURIComponent(c.key), 'button')],
    [c.key, ...c.mapping?.features ?? [], ...(c.mapping?.packages ?? []).map(pkg => pkg.id ?? pkg)]));
  const empty = p('No results. Try a package ID or feature name.', 'hint');
  empty.hidden = true;
  search.oninput = () => {
    for (const row of rows) row.element.hidden = !row.text.includes(search.value.trim().toLowerCase());
    empty.hidden = rows.some(row => !row.element.hidden);
    features.hidden = parts.every(part => part.hidden);
    list.hidden = cards.every(card => card.hidden);
  };
  const list = node('section', { class: 'explore-surface' }, node('h2', {}, 'Capabilities'), cards);
  const features = node('section', { class: 'explore-surface' }, node('h2', {}, 'Contributions'), parts);
  page.replaceChildren(node('div', { class: 'explore-bar' }, search, ui.cloud ? null : link('Shared catalogs', '#/catalogs', 'button'),
    link('Host pairs', '#/pairs', 'button'), link('Create capability', '#/capabilities/new', 'button'),
    link('Suggest contributions', '#/explore/features?suggest=true', 'button'),
    primaryLink('Suggest capabilities', '#/explore/features?suggest=capabilities')), empty, list, features);
}
