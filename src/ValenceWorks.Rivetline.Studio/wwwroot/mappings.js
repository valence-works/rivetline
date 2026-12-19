import { app, targetName, primary, matchesReference } from './application.js';
import { contributionName } from './inspection.js';

const home = '#/capabilities/mappings';
const key = m => m.id + '@' + m.version;

export async function hostMappings(ui, query) {
  const { node, view, api, heading, panel, definitions, label, link, primaryLink, p, button, navigate } = ui;
  const create = query.has('new'), copy = query.get('from') === app.reference;
  const page = node('div', { class: create ? 'detail-grid pilot capability-editor' : 'catalog' }, p('Loading host mappings…', 'hint'));
  view.replaceChildren(heading(create ? 'Create host mapping' : 'Host mappings',
    create ? `Map the reference contributions to ${app.name} ${targetName(app.primary)}.` : `Manage the ${targetName(app.primary)} implementations of your contributions.`,
    create ? [] : [link('Create mapping', '#/contributions/new?bind', 'button'), primaryLink(`Recreate ${app.capability}`, home + '?new&from=' + app.reference)]), page);
  if (!create) {
    const [saved, entries] = await Promise.all([api('/host-mappings'), api('/contributions')]);
    if (!page.isConnected) return;
    page.replaceChildren(panel(app.capability, p(`Built into ${app.name}’s catalog. Recipes use this mapping by default.`),
      link(`Inspect ${app.capability}`, '#/inspect/' + app.reference)));
    for (const entry of entries) {
      const encoded = encodeURIComponent(key(entry));
      page.append(panel(entry.title, p(key(entry), 'hint'), entry.mapping
        ? node('div', {}, p(entry.mapping.features.join(', ') || `Mapped to ${app.name}`), link('Use in capability', '#/capabilities/new?use=' + encoded))
        : link('Create host mapping', '#/contributions/new?map=' + encoded)));
    }
    for (const item of saved) {
      page.append(node('article', { class: 'catalog-entry panel' },
        node('h2', {}, item.name), p(key(item) + ` · ${app.name} ${targetName(app.primary)}`, 'hint'),
        ...item.rules.map(r => node('details', {}, node('summary', {}, contributionName(r.contribution)),
          p(r.packageId), ...r.features.map(f => p(f, 'hint')),
          p([r.includeSettings && 'Include settings', r.includeAssets && 'Include files'].filter(Boolean).join(' · ')))),
        node('div', { class: 'actions' }, primaryLink('Create recipe', '#/recipes/new?add=' + app.reference + '&mapping=' + encodeURIComponent(key(item))))));
    }
    return;
  }
  const snapshot = await api('/composition-inspection');
  if (!page.isConnected) return;
  const baseline = primary(snapshot.baseline);
  const name = node('input', { maxlength: 60, placeholder: 'Team mapping', value: copy ? app.capability + ' for ' + app.name : '' });
  const id = node('input', { maxlength: 64, placeholder: 'team-mapping', value: copy ? app.reference + '-' + app.baseline : '' });
  const version = node('input', { maxlength: 32, value: '1.0.0' });
  let customId = false;
  name.oninput = () => {
    if (!customId) id.value = name.value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  };
  id.oninput = () => { customId = !!id.value; };
  const form = node('div', {}, panel(`${app.name} · ${targetName(app.primary)}`, p(baseline.host, 'hint'),
    label('Mapping name', name), node('div', { class: 'fields' }, label('Identifier', id), label('Version', version))));
  const readRules = JSON.parse(snapshot.mappings).rules.map(rule => {
    const archive = node('select', {}, node('option', { value: '' }, 'Choose a package'),
      snapshot.packages.map(pkg => node('option', { value: pkg.id }, pkg.id + ' ' + pkg.version)));
    if (copy && rule.packages.length === 1) archive.value = rule.packages[0].id;
    const checks = new Map();
    function feature(f) {
      const field = node('input', { type: 'checkbox', checked: copy && rule.features.includes(f.id) });
      checks.set(f.id, field);
      return node('label', { class: 'mapping-feature' }, field,
        node('span', {}, node('code', {}, f.id), node('small', { class: 'hint' }, f.packageId)));
    }
    const suggested = rule.features.map(id => feature(snapshot.features.find(f => f.id === id)));
    const other = snapshot.features.filter(f => !checks.has(f.id)).map(feature);
    const search = node('input', { type: 'search', placeholder: 'Filter features by name or package' });
    search.oninput = e => {
      e.stopPropagation();
      for (const row of other) row.hidden = !row.textContent.toLowerCase().includes(search.value.trim().toLowerCase());
    };
    const settings = node('input', { type: 'checkbox', checked: copy && !!rule.settings.length });
    const assets = node('input', { type: 'checkbox', checked: copy && !!rule.assets.length });
    const extras = node('summary', {}, `Other ${targetName(app.primary)} features`);
    const more = node('details', {}, extras, search, node('div', { class: 'pilot-list' }, other));
    more.onchange = () => {
      const count = other.filter(row => row.firstChild.checked).length;
      extras.textContent = `Other ${targetName(app.primary)} features` + (count ? ' · ' + count + ' selected' : '');
    };
    form.append(panel(contributionName(rule.contribution), rule.packages.length === 1 ? label('Package', archive) : p(rule.packages.map(p => p.id).join(', ') || 'Provided by the host'),
      node('h3', {}, 'Required features'), ...suggested, more,
      rule.settings.length ? node('label', { class: 'mapping-feature' }, settings,
        rule.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value).join(', ')) : null,
      rule.assets.length ? node('label', { class: 'mapping-feature' }, assets,
        'Include ' + rule.assets.map(a => a.destination).join(', ')) : null));
    return () => ({ contribution: rule.contribution, packageId: archive.value,
      features: [...checks].filter(([, field]) => field.checked).map(([id]) => id),
      includeSettings: settings.checked, includeAssets: assets.checked });
  });
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = p('', 'form-error');
  const save = button('Save mapping', persist, 'primary');
  page.replaceChildren(form, node('aside', {}, panel(`${app.capability} preview`, summary, error,
    node('div', { class: 'actions action-foot' }, save, link('Cancel', home, 'button')))));
  let timer, turn = 0, reviewed;
  function refresh() {
    clearTimeout(timer);
    const token = ++turn;
    save.disabled = true;
    reviewed = null;
    error.textContent = '';
    const draft = { name: name.value.trim(), id: id.value.trim(), version: version.value.trim(),
      host: baseline.host, rules: readRules.map(read => read()) };
    if (!draft.name || !draft.id || !draft.version) {
      summary.replaceChildren(p('Enter a mapping name, identifier and version.', 'hint'));
      return;
    }
    summary.replaceChildren(p('Checking the plan…', 'hint'));
    timer = setTimeout(async () => {
      if (!page.isConnected) return;
      try {
        const result = await api('/host-mappings/preview', draft);
        if (!page.isConnected || token !== turn) return;
        const target = primary(result.plan);
        const direct = target.enabled.filter(f => !baseline.enabled.includes(f));
        const required = target.closure.filter(f => !direct.includes(f.id) && !baseline.closure.some(b => b.id === f.id));
        summary.replaceChildren(p(result.matchesReference ? matchesReference()
          : `This mapping differs from built-in ${app.capability}. Review the selected features.`, 'notice'),
          definitions([['Packages', [...new Set(result.mappings.rules.flatMap(r => r.packages.map(p => p.id)))].join(', ') || 'Provided by the host'],
            ['Added features', direct.length + ' direct · ' + required.length + ' dependencies'],
            ['Settings', target.settings.map(s => s.name + ' = ' + s.value).join(', ')],
            ['Package files', target.assets.map(a => a.destination.split('/').pop()).join(', ')]]),
          node('details', {}, node('summary', {}, 'Feature dependencies'), required.map(f => p(f.id, 'hint'))),
          node('details', {}, node('summary', {}, 'Generated host mapping'), node('pre', {}, JSON.stringify(result.mappings, null, 2))));
        reviewed = result.definition;
        save.disabled = false;
      } catch (failure) {
        if (token === turn) { summary.replaceChildren(); error.textContent = failure.message; }
      }
    }, 250);
  }
  async function persist() {
    if (!reviewed || save.disabled) return;
    save.disabled = true;
    form.inert = true;
    try {
      await api('/host-mappings', reviewed);
      if (page.isConnected) await navigate(home, 'Saved ' + key(reviewed) + ' in the local catalog.');
    } catch (failure) {
      error.textContent = failure.message;
      form.inert = false;
      save.disabled = false;
    }
  }
  form.addEventListener('input', refresh);
  refresh();
}
