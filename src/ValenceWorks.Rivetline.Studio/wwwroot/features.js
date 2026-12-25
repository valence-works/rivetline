import { suggestCapabilities } from './capability-suggestions.js';
import { catalogCheck } from './feature-dependencies.js';
import { protectChanges } from './unsaved.js';
import { app, featureKey, targetName } from './application.js';
import { contributionList } from './contributions.js';
import { suggestContributions } from './manifest-suggestions.js';
import { featureReview } from './feature-review.js';
import { feedFeatures } from './feed-features.js';

const display = feature => feature.displayName || feature.id;
const quantity = (n, term) => n + ' ' + term + (n === 1 ? '' : 's');
const searchable = value => value.toLowerCase().replace(/[\s._-]/g, '');

export async function features(ui, page, params) {
  const { node, p, api, panel, link, button, definitions } = ui;
  if (!app || ui.cloud && !ui.state.settings.customApplication) {
    const canImport = ui.state.settings.applicationLibrary || !ui.cloud && ui.state.settings.applicationBundles;
    return page.replaceChildren(panel('Application profile required',
      p(canImport ? 'Import an application to discover its features and review how they map to each host.'
        : 'Use a local worker with an application profile to discover features and review their host mappings.'),
      node('div', { class: 'actions action-foot' },
        canImport ? ui.primaryLink('Import application', '#/applications') : null,
        link('Explore packages', '#/explore/packages', 'button'))));
  }
  const [base, snapshot] = await Promise.all([api('/discovery'), api('/composition-inspection')]);
  const contributions = await contributionList(api, snapshot);
  if (!page.isConnected) return;
  const targets = [app.primary, ...Object.keys(app.additionalTargets ?? {})];
  const inventories = new Map(await Promise.all(targets.map(async id => [id, id === app.primary
    ? base : await api('/discovery?target=' + encodeURIComponent(id))])));
  if (!page.isConnected) return;
  const included = new Set(snapshot.baseline.targets.flatMap(t => t.closure.map(f => featureKey(t.id, f.id))));
  const selected = new Map();
  const identity = {};
  const hasIdentity = () => Object.keys(identity).length > 0;
  const hasDraft = () => selected.size > 0 || hasIdentity();
  const release = protectChanges(hasDraft, 'Discard the feature selection and unsaved capability changes?');
  const hostTitle = targets.length > 1 ? app.name : app.name + ' · ' + targetName(app.primary);
  let inventory = base, reviewed = null, offset = 0;
  const hosts = node('select', { 'aria-label': 'Filter by host' }, new Option('All hosts', ''),
    targets.map(id => new Option(targetName(id), id)));
  const allFeatures = () => [...inventories].flatMap(([target, data]) =>
    data.features.map(f => ({ ...f, target, key: featureKey(target, f.id) })));
  const search = node('input', { type: 'search', placeholder: 'Search features, packages or settings', 'aria-label': 'Search features' });
  const filter = node('select', { 'aria-label': 'Feature status' }, new Option('All features', ''),
    new Option('Available to add', 'available'), new Option('Already enabled', 'enabled'),
    new Option('Selected only', 'selected'));
  const count = node('p', { class: 'hint', role: 'status' });
  const results = node('div', { class: 'feature-results' });
  const footer = node('div', { class: 'explore-bar feature-pages' });
  const chosen = node('div', { class: 'feature-chosen' });
  const selectionTitle = node('h2', { 'aria-live': 'polite' });
  function reset() {
    selected.clear();
    for (const key of Object.keys(identity)) delete identity[key];
  }
  const clear = button('Clear selection', () => {
    if (hasIdentity() && !window.confirm('Discard this capability draft and its feature selection?')) return;
    reset();
    update();
  }, 'text-action');
  function reviewSelection() {
    featureReview(ui, page, { selected, inventory, reviewed, snapshot, contributions, mappings, hostTitle, identity, packageList, release,
      back: show,
      discard: () => { reset(); show(); openGroups(); },
      inventories, findProvider: name => scanFeed(name) });
  }
  const review = button('Review selection →', reviewSelection, 'primary');
  const suggest = button('Suggest contributions', suggestFromManifests);
  const groups = button('Suggest capabilities', openGroups);
  async function openGroups() {
    if (groups.disabled || hasDraft()) return;
    groups.disabled = true;
    try {
      const library = (await api('/capabilities')).map(c => ({ ...c,
        href: '#/inspect/authored?key=' + encodeURIComponent(c.id + '@' + c.version) }));
      for (const c of JSON.parse(snapshot.catalog).capabilities ?? [])
        library.push({ ...c, href: c.id === snapshot.reference?.intent?.capabilities?.[0] ? '#/inspect/' + app.reference : null });
      if (!layout.isConnected || hasDraft()) return;
      const entries = allFeatures().filter(f => owner(f) && !included.has(f.key)).map(feature => ({
        feature, host: targetName(feature.target), version: owner(feature).package.version, existing: mappings(feature)
      }));
      suggestCapabilities(ui, page, entries, library, group => {
        reset();
        identity.suggestion = 'Original suggestion · ' + group.confidence + ' confidence · ' + group.reason;
        identity.title = group.existing ? group.title.slice(0, 51).trim() + ' (custom)' : group.title.slice(0, 60).trim();
        for (const part of group.parts)
          for (const { feature } of part.members)
            selected.set(feature.key, { feature, pkg: owner(feature), preferred: part.mapping?.key });
        update();
        if (selected.size <= 128) reviewSelection();
      });
    } catch (e) {
      note.append(p(e.message, 'form-error'));
    } finally { groups.disabled = false; }
  }
  const canSuggest = f => f.manifestVerified && owner(f) && !included.has(f.key) && !selected.has(f.key);
  function suggestFromManifests() {
    const entries = allFeatures().filter(canSuggest).map(feature => ({
      feature, host: targetName(feature.target), version: owner(feature).package.version,
      existing: mappings(feature)
    }));
    suggestContributions(ui, page, entries, picks => {
      for (const { feature } of picks) selected.set(feature.key, { feature, pkg: owner(feature) });
      update();
      if (selected.size <= 128) reviewSelection();
    }, 'Review contributions', search.value);
  }
  const note = node('div');
  const add = button('Add packages', () => browse());
  const catalog = button('Browse feed', () => scanFeed());
  const controls = node('div', { class: 'feature-tools' }, search, targets.length > 1 ? hosts : null, filter);
  const list = node('section', { class: 'explore-surface feature-browser' },
    node('div', { class: 'explore-bar' }, node('div', {}, node('h2', {}, hostTitle),
      p(targets.length > 1 ? 'Combine features from several hosts in one capability.' : 'Choose features from one or more packages.', 'hint')), node('div', { class: 'actions' },
        groups, suggest, app.runtimeKind ? catalog : null, add)), note, controls, count, results, footer);
  const sidebar = node('aside', { class: 'explore-surface feature-basket' }, selectionTitle,
    p('Review the contributions and host mappings before saving a capability.', 'hint'),
    chosen, node('div', { class: 'actions' }, review, clear));
  const layout = node('div', { class: 'feature-layout' }, list, sidebar);
  const owner = feature => inventories.get(feature.target).packages.find(p => p.package.id === feature.packageId);

  function show() {
    const returning = !!page.querySelector('section, .feature-review');
    page.replaceChildren(layout);
    if (returning) page.scrollIntoView({ block: 'start' });
    note.replaceChildren(catalogCheck(ui, [...inventories.values()].flatMap(i => i.issues ?? [])));
    if (reviewed) note.append(node('details', { class: 'feature-note' },
      node('summary', {}, quantity(reviewed.packages.length, 'package') + ' in the reviewed graph'),
      packageList(ui, reviewed)));
    update();
  }

  function update() {
    groups.hidden = hasDraft();
    suggest.hidden = !allFeatures().some(canSuggest);
    selectionTitle.textContent = quantity(selected.size, 'feature') + ' selected';
    if (!selected.size && hasIdentity()) selectionTitle.textContent = 'Choose features for ' + (identity.title?.trim() || 'your draft');
    clear.hidden = !hasDraft();
    clear.textContent = hasIdentity() ? 'Discard draft' : 'Clear selection';
    review.disabled = !selected.size || selected.size > 128;
    review.textContent = selected.size > 128 ? 'Choose up to 128 features' : 'Review selection →';
    chosen.replaceChildren(...[...selected.values()].map(({ feature }) => {
      const remove = button('×', () => { selected.delete(feature.key); update(); }, 'text-action');
      remove.setAttribute('aria-label', 'Remove ' + display(feature));
      return node('div', { class: 'feature-picked' }, node('div', {}, display(feature), p(targetName(feature.target) + ' · ' + feature.packageId, 'hint')), remove);
    }));
    render();
  }

  function mappings(feature) {
    const host = inventories.get(feature.target).host;
    return contributions.filter(c => c.mapping?.host === host && c.mapping.features.includes(feature.id) &&
      (!c.mapping.reviewId || c.mapping.graphSha256 === inventory.graphSha256))
      .sort((a, b) => a.mapping.features.length - b.mapping.features.length);
  }

  function render() {
    const term = searchable(search.value);
    const matches = allFeatures().filter(f => {
      if (hosts.value && f.target !== hosts.value) return false;
      if (filter.value === 'enabled' && !included.has(f.key) ||
          filter.value === 'available' && included.has(f.key) ||
          filter.value === 'selected' && !selected.has(f.key) ||
          filter.value === 'review' && (f.target !== app.primary || !reviewed?.packages.some(pkg => pkg.id === f.packageId))) return false;
      return !term || [f.displayName, f.id, f.packageId, f.description, ...(f.categories ?? []), ...f.publicBooleanSettings,
        ...mappings(f).map(c => c.title)]
        .some(value => value && searchable(value).includes(term));
    }).sort((a, b) => Number(included.has(a.key)) - Number(included.has(b.key)) || display(a).localeCompare(display(b)));
    count.textContent = quantity(matches.length, 'feature') + ' · ' + quantity(new Set(matches.map(f => f.packageId)).size, 'package');
    const size = 10;
    if (offset >= matches.length) offset = 0;
    results.replaceChildren(...matches.slice(offset, offset + size).map(feature => {
      const pkg = owner(feature);
      const toggle = node('input', { type: 'checkbox', checked: selected.has(feature.key),
        disabled: !pkg, 'aria-label': display(feature) });
      toggle.onchange = () => {
        if (toggle.checked) selected.set(feature.key, { feature, pkg });
        else selected.delete(feature.key);
        update();
        results.querySelectorAll('input')[matches.indexOf(feature) - offset]?.focus({ preventScroll: true });
      };
      return node('article', { class: 'feature-row' },
        node('label', {}, toggle, node('span', {}, node('span', { class: 'feature-title' }, display(feature)),
          targets.length > 1 ? node('span', { class: 'feature-tag' }, targetName(feature.target)) : null,
          included.has(feature.key) ? node('span', { class: 'feature-tag' }, 'Enabled') :
            !pkg?.staged ? node('span', { class: 'feature-tag' }, 'Reviewed package') : null,
          feature.description ? p(feature.description, 'hint') : null)),
        node('details', {}, node('summary', {}, feature.packageId + ' · ' + (pkg?.package.version ?? 'Unavailable')),
          definitions([['Host feature', feature.id],
            ['Mapped contributions', mappings(feature).map(c => c.title).join(', ') || 'Suggest a new contribution'],
            ['Required features', feature.requires.join(', ') || 'None declared'],
            ['Boolean settings', feature.publicBooleanSettings.join(', ') || 'None declared'],
            ['Package SHA-512', node('code', {}, pkg?.package.sha512)]])));
    }));
    if (!matches.length) results.append(p('No matching features. Clear the filters or add packages from a trusted source.', 'hint'),
      button('Clear filters', () => { search.value = hosts.value = filter.value = ''; render(); }));
    function move(delta) {
      offset += delta;
      render();
      controls.scrollIntoView({ block: 'start' });
      results.querySelector('input')?.focus({ preventScroll: true });
    }
    const previous = button('Previous', () => move(-size));
    const next = button('Next', () => move(size));
    previous.disabled = !offset;
    next.disabled = offset + size >= matches.length;
    footer.hidden = matches.length <= size;
    footer.replaceChildren(p('Page ' + (offset / size + 1) + ' of ' + Math.ceil(matches.length / size), 'hint'),
      node('div', { class: 'actions' }, previous, next));
  }
  search.oninput = hosts.onchange = filter.onchange = () => { offset = 0; render(); };

  function browse(initial) {
    packagePicker(ui, page, initial ?? reviewed?.request, show, (graph, next) => {
      for (const { feature, pkg } of selected.values()) {
        if (feature.target !== app.primary) continue;
        const match = next.packages.find(p => p.package.id === pkg.package.id);
        if (match?.package.sha512 !== pkg.package.sha512 || !next.features.some(f => f.id === feature.id && f.packageId === feature.packageId))
          throw new Error('Include ' + pkg.package.id + ' at its selected version, or remove ' + display(feature) + ' from your selection first.');
      }
      inventory = next;
      inventories.set(app.primary, next);
      hosts.value = app.primary;
      reviewed = graph;
      search.value = '';
      if (!filter.querySelector('[value=review]')) filter.add(new Option('From package review', 'review'));
      filter.value = 'review';
      offset = 0;
      show();
      if (initial?.suggest) openSuggestions(initial.packages[0]);
    });
  }
  function scanFeed(missing = '') {
    // A feed declaration is selectable only when the host trusts these exact bytes.
    const candidates = allFeatures().filter(f => owner(f)?.staged);
    function reviewProvider(initial) {
      const previous = reviewed?.request;
      if (missing && previous?.sourceId === initial.sourceId)
        initial.packages = [...previous.packages, ...initial.packages];
      browse(initial);
    }
    const scanParams = new URLSearchParams(params);
    if (missing && reviewed) scanParams.set('source', reviewed.request.sourceId);
    return feedFeatures(ui, page, show, reviewProvider, scanParams, (remote, pkg) => candidates
      .filter(f => (!remote.runtimeKinds?.length ||
          remote.runtimeKinds.includes(f.target === app.primary ? app.runtimeKind : app.additionalTargets[f.target].runtimeKind)) &&
        f.manifestId === remote.manifestId && f.id === remote.id && f.packageId === pkg.id &&
        owner(f).package.version === pkg.version && owner(f).package.sha512 === pkg.sha512)
      .map(feature => ({
        name: targetName(feature.target), selected: selected.has(feature.key),
        toggle: checked => {
          if (checked) selected.set(feature.key, { feature, pkg: owner(feature) });
          else selected.delete(feature.key);
          return selected.size;
        }
      })), selected.size, missing);
  }
  function openSuggestions(pkg) {
    if (pkg && !allFeatures().some(f => canSuggest(f) && f.packageId === pkg.id &&
      owner(f).package.version === pkg.version && owner(f).package.sha512 === pkg.sha512)) {
      note.append(p('This package has no remaining optional features on these hosts. Check the version and enabled features below.', 'hint'));
      return;
    }
    if (suggest.hidden) {
      note.append(p('No optional manifest features yet. Review additional packages or choose features manually.', 'hint'));
      return;
    }
    if (pkg) { search.value = pkg.id; render(); }
    suggestFromManifests();
  }
  const id = params.get('package'), version = params.get('version');
  const requested = params.get('suggest') === 'true';
  if (app.runtimeKind && params.get('scope') === 'feed') return scanFeed();
  if (id && version && params.get('source')) {
    if ([...inventories.values()].some(i => i.packages.some(p => p.package.id === id &&
      p.package.version === version && p.package.sha512 === params.get('sha512'))))
      search.value = id;
    else if (params.get('pinnedOnly') === 'true') {
      show();
      note.append(p('This host needs the exact package version and hash pinned in the application. Review its inputs in Applications.', 'hint'));
      return;
    } else return browse({ sourceId: params.get('source'), packages: [{ id, version, sha512: params.get('sha512') }], suggest: requested });
  }
  show();
  if (params.get('suggest') === 'capabilities') return openGroups();
  if (requested) openSuggestions(id ? { id, version, sha512: params.get('sha512') } : null);
}

function packageList({ node, p }, graph) {
  return node('div', { class: 'pilot-list' }, graph.packages.map(pkg => node('details', {},
    node('summary', {}, pkg.id + ' · ' + pkg.version + ' · ' + pkg.sourceName),
    p(pkg.direct ? 'Selected package' : 'Dependency', 'hint'), node('code', {}, pkg.sha512))));
}

function packagePicker(ui, page, initial, back, accept) {
  const { node, state, p, button, link, api, browsePackages } = ui;
  const sources = state.sources.filter(s => !s.archived && !s.builtIn);
  const cancel = button('Back to features', back);
  if (!sources.length) return page.replaceChildren(ui.panel('Connect a package source',
    p('Add a feed, folder or uploaded packages to explore beyond the application profile.'),
    node('div', { class: 'actions action-foot' }, cancel, link('Package sources', '#/sources', 'button primary'))));
  const source = node('select', { 'aria-label': 'Package source' }, sources.map(s => new Option(s.name, s.id)));
  const picks = new Map();
  if (initial && sources.some(s => s.id === initial.sourceId)) {
    source.value = initial.sourceId;
    for (const pkg of initial.packages) picks.set(pkg.id.toLowerCase(), pkg);
  }
  const browser = node('div'), detail = node('div', { class: 'stack', 'aria-live': 'polite' });
  const resolve = button('Resolve packages', async () => {
    editor.inert = true;
    detail.replaceChildren(p('Resolving packages using your trusted source rules…', 'hint'));
    try {
      const graph = await api('/dependency-reviews', { forApplication: true, platform: app.platform, targetFramework: app.targetFramework,
        sourceId: source.value, packages: [...picks.values()].map(({ id, version }) => ({ id, version })) });
      for (const pkg of picks.values()) {
        if (pkg.sha512 && !graph.packages.some(p => p.id.toLowerCase() === pkg.id.toLowerCase() &&
            p.version === pkg.version && p.sha512 === pkg.sha512))
          throw new Error('The bytes for ' + pkg.id + ' changed. Inspect that version again before continuing.');
      }
      const next = await api('/discovery?reviewId=' + graph.id);
      if (!detail.isConnected) return;
      const error = p('', 'form-error');
      const available = next.features.filter(f => graph.packages.some(pkg => pkg.id === f.packageId));
      const diagnostics = next.packages.filter(p => p.diagnostic && graph.packages.some(q => q.direct && q.id === p.package.id));
      detail.replaceChildren(node('h3', {}, quantity(available.length, 'compatible feature') + ' in this graph'),
        p('Review the exact versions and sources. A mapping from a new package includes this entire resolved graph.', 'hint'),
        ...diagnostics.map(pkg => p(pkg.package.id + ' · ' + pkg.diagnostic, 'hint')),
        catalogCheck(ui, next.issues), packageList(ui, graph), error, available.length ? button('Use reviewed packages', () => {
          try { accept(graph, next); } catch (e) { error.textContent = e.message; }
        }, 'primary') : p('Choose packages that declare features for ' + targetName(app.primary) + '.', 'hint'));
    } catch (e) { detail.replaceChildren(p(e.message, 'form-error')); }
    finally { editor.inert = false; }
  }, 'primary');
  const editor = node('div', { class: 'stack' }, node('div', { class: 'explore-bar' }, source, resolve), detail, browser);
  const reset = () => { detail.replaceChildren(); resolve.disabled = !picks.size; };
  function load() {
    reset();
    browser.replaceChildren(browsePackages(sources.find(s => s.id === source.value), picks, reset));
  }
  source.onchange = () => { picks.clear(); load(); };
  page.replaceChildren(node('section', { class: 'explore-surface' },
    node('div', { class: 'explore-bar' }, node('h2', {}, 'Add packages'), cancel),
    p('Select exact versions from one source. Studio resolves dependencies across your trusted feeds.', 'hint'), editor));
  load();
}
