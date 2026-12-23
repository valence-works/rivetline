import { replaceHostPackages } from './custom-hosts.js';
// The feed check is advisory. Only the worker's verified bundle comparison describes an install.
const path = '/application-bundles/';
const byId = items => new Map((items ?? []).map(item => [item.id, item]));
const union = (a, b) => [...new Set([...a, ...b])].sort();
const display = value => Array.isArray(value) ? value.map(display).join(', ') || 'None'
  : typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value ?? 'None');
const equal = (a, b) => JSON.stringify(a) === JSON.stringify(b);

export function catalogComparison(ui, { before, after }) {
  const { node, p, panel } = ui;
  const details = (name, rows) => rows.length ? node('details', { class: 'bundle-hosts' },
    node('summary', {}, name + ' · ' + rows.length), node('div', { class: 'catalog-rows', tabindex: 0 }, rows)) : null;
  const row = (name, text) => node('div', { class: 'catalog-row' }, node('span', {}, name), p(text, 'hint'));
  function changes(left, right, fields) {
    // Designer revisions change every versioned key. Only pair unique logical IDs.
    const ambiguous = new Set();
    function index(items = []) {
      const seen = new Set();
      for (const item of items) {
        const id = item.logicalId ?? item.id;
        if (seen.has(id)) ambiguous.add(id);
        seen.add(id);
      }
    }
    index(left);
    index(right);
    const keyed = (items = []) => new Map(items.map(item =>
      [item.logicalId && !ambiguous.has(item.logicalId) ? item.logicalId : item.id, item]));
    const a = keyed(left), b = keyed(right);
    return union(a.keys(), b.keys()).flatMap(id => {
      const was = a.get(id), now = b.get(id);
      const title = now?.title || was?.title;
      const name = title && title !== id ? title + ' · ' + id : id;
      if (!was || !now) {
        const item = now || was;
        const values = Object.entries(fields).filter(([field]) => item[field] != null && display(item[field]) !== 'None')
          .map(([field, label]) => label + ' ' + display(item[field]));
        return [row(name, [now ? 'Added' : 'Removed', ...values].join(' · '))];
      }
      const lines = Object.entries(fields).filter(([field]) => !equal(was[field], now[field]))
        .map(([field, label]) => label + ' ' + display(was[field]) + ' → ' + display(now[field]));
      if (was.sha512 !== now.sha512 && was.version === now.version) lines.unshift('Package bytes changed at the same version');
      return lines.length ? [row(name, lines.join(' · '))] : [];
    });
  }
  const left = byId(before.hosts), right = byId(after.hosts);
  const hosts = union(left.keys(), right.keys()).map(id => {
    const a = left.get(id), b = right.get(id);
    const packages = changes(a?.packages, b?.packages, { version: 'Version', dependencies: 'Dependencies', baseline: 'Baseline' });
    const features = changes(a?.features, b?.features, { package: 'Provider', requires: 'Requires', settings: 'Settings' });
    const groups = changes(a?.features.filter(f => f.group), b?.features.filter(f => f.group), { group: 'Group' });
    const mappings = [
      ...changes(a?.mappings, b?.mappings, { packages: 'Packages', features: 'Features', settings: 'Settings', assets: 'Assets' }),
      ...changes(a?.bindings, b?.bindings, { version: 'Version', title: 'Name', requires: 'Requires', packages: 'Packages',
        features: 'Features', settings: 'Settings', assemblyPackages: 'Assembly packages' }),
      ...changes(a?.rules, b?.rules, { version: 'Version', title: 'Name', rules: 'Rules' })
    ];
    const base = a && b ? changes([a], [b], { fixedTarget: 'Fixed target', label: 'Host', image: 'Image', platform: 'Platform', enabled: 'Enabled', disabled: 'Disabled' })
      : [row((a || b).platform, (a || b).image)];
    const pins = byId(a?.packages);
    const repacked = b?.packages.filter(pkg => pins.get(pkg.id)?.version === pkg.version && pins.get(pkg.id).sha512 !== pkg.sha512);
    return node('section', { class: 'catalog-host' },
      node('h3', {}, (b || a).label + (!a ? ' · Added' : !b ? ' · Removed' : '')),
      p(packages.length + ' package changes · ' + features.length + ' feature changes · ' + mappings.length + ' mapping changes', 'hint'),
      (a?.fixedTarget || b?.fixedTarget) ? p('Fixed host. Package hashes are checked. Manifest grouping hints are unavailable for fixed versions.', 'hint') : null,
      repacked?.length ? p('Check with the publisher. Package bytes changed without a version change for ' +
        repacked.map(x => x.id).join(', ') + '.', 'form-error') : null,
      details('Base and startup', base), details('Packages', packages), details('Features', features),
      details('Capability grouping hints', groups),
      details('Contribution mappings', mappings));
  });
  const library = [];
  for (const [label, read] of [['Template', s => s.templates], ['Preset', s => s.presets],
    ['Capability', s => [s.capability, ...(s.additionalCapabilities || [])]], ['Contribution', s => s.contributions]]) {
    const a = new Set(read(before.summary)), b = new Set(read(after.summary));
    for (const name of union(a, b)) if (a.has(name) !== b.has(name)) library.push(row(name, label + (b.has(name) ? ' added' : ' removed')));
  }
  return panel('v' + before.summary.version + ' → v' + after.summary.version,
    p('Existing recipes, approvals and locks stay with v' + before.summary.version + '.'),
    details('Library names', library),
    details('Capability definitions', changes(before.capabilities, after.capabilities, { version: 'Version', title: 'Name', contributions: 'Contributions' })),
    details('Preset selections', changes(before.presets, after.presets, {
      version: 'Version', title: 'Name', parent: 'Parent', includeReference: 'Reference', features: 'Features', hostPair: 'Host pair',
      package: 'Package', settingOverride: 'Setting', capabilities: 'Capabilities', mapping: 'Mapping', resetHostMapping: 'Reset mapping'
    })), ...hosts,
    p('Review the package sources and ZIP digest before trusting a new version. Plan checks do not run the images.', 'hint'));
}

export async function catalogUpgrades(ui, current, page, info, edit, review, describe) {
  const { node, api, heading, panel, state, button, label, link, p, from } = ui;
  const cloud = state.settings.applicationLibrary;
  const key = cloud ? '?key=' + encodeURIComponent(from) : '';
  const item = cloud ? (await api('/applications')).applications.find(a => a.key === from && !a.archived)
    : { summary: info.installed };
  if (!item?.summary || info.pending) throw Error('Open Applications and finish any pending review first.');
  const hosts = await api(path + 'catalog' + key);
  if (!current()) return;
  const { summary, editable } = item;
  const actions = (...items) => node('div', { class: 'actions' }, items);
  const sources = state.sources.filter(s => !s.archived && !s.builtIn);
  const picks = new Map(), selections = node('div', { class: 'stack' });
  const error = p('', 'form-error');
  error.setAttribute('role', 'alert');
  const next = button('Review selected updates', async () => {
    next.disabled = true;
    try {
      const design = await api('/applications/' + from + '/design');
      const changes = [];
      for (const h of design.selection.custom.hosts) {
        const updates = picks.get(h.id);
        if (!updates?.size) continue;
        const pins = new Map(h.packages.map(pin => {
          const id = pin.id.toLowerCase();
          const version = updates.get(id) ?? pin.version;
          if (version !== pin.version) changes.push(h.label + ' · ' + pin.id + ' ' + pin.version + ' → ' + version);
          return [id, { id: pin.id, version }];
        }));
        replaceHostPackages(h, pins);
      }
      if (current()) await edit(design, changes);
    } catch (e) { error.textContent = e.message; next.disabled = false; }
  }, 'primary');
  function chosen() {
    const count = [...picks.values()].reduce((sum, map) => sum + map.size, 0);
    selections.replaceChildren(p(count + ' updates selected. Studio will resolve dependencies again in a new draft.', 'hint'), actions(next), error);
    next.disabled = !count || page.querySelector('.catalog-check[aria-busy=true]') !== null;
  }
  function hostCheck(host) {
    if (!host.packages.length) return panel(host.label, p('No package inputs to check on this host.'));
    const selected = new Map();
    picks.set(host.id, selected);
    const allowed = sources.filter(s => !editable || s.id === host.sourceId);
    if (!allowed.length) return panel(host.label, p(editable ? 'Restore the original package source or choose a replacement in Create new version.'
      : 'Connect a source to check package versions.'), link('Manage package sources', '#/sources'));
    const feed = node('select', {}, editable ? null : new Option('Choose a trusted source', ''), allowed.map(s => new Option(s.name, s.id)));
    const prefix = node('input', { type: 'search', placeholder: 'All packages on this host', maxlength: 100 });
    const pre = node('input', { type: 'checkbox' });
    const report = node('div', { class: 'stack' });
    const progress = node('p', { class: 'hint', role: 'status' });
    const preview = node('details', { class: 'bundle-hosts' });
    const submit = button('Check versions', async () => {
      const params = new URLSearchParams({ target: host.id, sourceId: feed.value, prerelease: pre.checked, prefix: prefix.value.trim() });
      selected.clear();
      report.replaceChildren();
      progress.textContent = 'Checking package versions…';
      container.setAttribute('aria-busy', 'true');
      submit.disabled = feed.disabled = pre.disabled = prefix.disabled = true;
      chosen();
      try {
        const results = await api(path + 'updates' + (key ? key + '&' : '?') + params);
        if (!current()) return;
        const newer = results.filter(r => r.latest), issues = results.filter(r => r.issue);
        progress.textContent = newer.length + ' newer · ' + issues.length + ' unchecked · ' +
          (results.length - newer.length - issues.length) + ' with no newer match';
        if (newer.length) {
          const toggles = [];
          const rows = newer.map(r => {
            const text = node('span', {}, r.id, p(r.current + ' → ' + r.latest, 'hint'));
            if (!editable) return node('div', { class: 'catalog-row' }, text);
            const toggle = node('input', { type: 'checkbox', onchange: () => {
              if (toggle.checked) selected.set(r.id.toLowerCase(), r.latest); else selected.delete(r.id.toLowerCase());
              chosen();
            } });
            toggles.push(toggle);
            return node('label', { class: 'check' }, toggle, text);
          });
          if (editable) report.append(actions(...[true, false].map(value => button(value ? 'Select all updates' : 'Clear selection',
            () => { for (const toggle of toggles) if (toggle.checked !== value) toggle.click(); }))));
          report.append(node('div', { class: 'catalog-rows', tabindex: 0 }, rows));
        }
        if (issues.length) report.append(node('details', { class: 'bundle-hosts' }, node('summary', {}, 'Unchecked packages'),
          node('div', { class: 'catalog-rows', tabindex: 0 }, issues.map(r => p(r.id + ' · ' + r.issue, 'hint')))));
      } catch (e) { progress.textContent = e.message; }
      finally {
        container.removeAttribute('aria-busy');
        submit.disabled = feed.disabled = pre.disabled = prefix.disabled = false;
        chosen();
      }
    });
    function reset() {
      const pins = host.packages.filter(pin => pin.id.toLowerCase().startsWith(prefix.value.trim().toLowerCase()));
      preview.replaceChildren(node('summary', {}, pins.length + (pins.length === 1 ? ' package ID to check' : ' package IDs to check')),
        node('div', { class: 'catalog-rows', tabindex: 0 }, pins.map(pin => p(pin.id + ' · ' + pin.version, 'hint'))));
      progress.textContent = pins.length > 200 ? 'Narrow the prefix to 200 packages or fewer.' : '';
      report.replaceChildren();
      selected.clear();
      chosen();
      submit.disabled = !feed.value || !pins.length || pins.length > 200;
    }
    feed.onchange = pre.onchange = prefix.oninput = reset;
    const container = node('div', { class: 'catalog-check stack' },
      node('div', { class: 'bundle-columns' }, label('Package source', feed), label('Package ID prefix', prefix)),
      node('label', { class: 'check' }, pre, 'Include prereleases'), preview, actions(submit), progress, report);
    reset();
    return panel(host.label, container);
  }
  function compare() {
    const file = node('input', { type: 'file', accept: '.zip', 'aria-label': 'New catalog bundle' });
    const message = node('p', { role: 'status', class: 'hint' });
    const output = node('div');
    const check = button('Compare bundle', async () => {
      check.disabled = file.disabled = true;
      message.textContent = 'Verifying package hashes and host plans…';
      output.replaceChildren();
      try {
        const result = await api(path + (cloud ? 'review?from=' + encodeURIComponent(from) : 'compare'), file.files[0]);
        if (!current()) return;
        if (cloud) return review(result);
        output.replaceChildren(catalogComparison(ui, result), node('details', { class: 'bundle-hosts' },
          node('summary', {}, 'New catalog details and ZIP digest'), describe(result.after.summary, false)),
          p('Install this ZIP on a separate clean worker to try it. This worker keeps its installed version.'));
        message.textContent = 'Comparison complete. Nothing was installed.';
      } catch (e) { message.textContent = e.message; }
      finally { file.disabled = check.disabled = false; }
    }, 'primary');
    check.disabled = true;
    file.onchange = () => {
      output.replaceChildren();
      const limit = cloud ? 256 : 2048;
      const tooBig = file.files[0]?.size > limit * 1024 ** 2;
      message.textContent = tooBig ? 'Choose a ZIP up to ' + limit + ' MiB.' : '';
      check.disabled = !file.files.length || tooBig;
    };
    return panel('Compare a publisher bundle', p('Choose a newer ZIP for ' + summary.id + '. ' +
      (cloud ? 'Review the differences before installing it alongside this version.' : 'Local workers support one installed version. Comparison is read-only.'), 'hint'),
      node('div', { class: 'stack' }, file, actions(check), message, output));
  }
  page.replaceChildren(heading('Catalog upgrades', summary.name + ' · v' + summary.version,
    [link(cloud ? 'Back to applications' : 'Back to application', '#/applications', 'button')]),
    ...(editable ? [] : [compare()]),
    node('section', { class: 'stack' }, node('h2', {}, 'Check package versions'),
      p(editable ? 'Choose direct package updates to try in a new version. Existing recipes and locks stay unchanged.'
        : 'Imported catalogs keep their exact pins. Check feature packages here, then get a newer bundle from the publisher.'),
      p('Checking sends the listed package IDs to the selected source.' + (editable ? ' Changing a filter clears that host’s selection.' : ''), 'hint'),
      ...hosts.map(hostCheck), editable ? selections : null), ...(editable ? [compare()] : []));
}
