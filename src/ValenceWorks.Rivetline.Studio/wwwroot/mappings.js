import { contributionName } from './inspection.js';

const home = '#/capabilities/mappings';
const key = m => m.id + '@' + m.version;

export async function hostMappings(ui, query) {
  const { node, view, api, heading, panel, definitions, label, link, primaryLink, p, button, navigate } = ui;
  const create = query.has('new'), copy = query.get('from') === 'scheduling';
  const page = node('div', { class: create ? 'detail-grid pilot capability-editor' : 'catalog' }, p('Loading host mappings…', 'hint'));
  view.replaceChildren(heading(create ? 'Create host mapping' : 'Host mappings',
    create ? 'Map the reference contributions to Elsa Core Server.' : 'Manage the Server implementations of your contributions.',
    create ? [] : [link('Create mapping', '#/contributions/new?bind', 'button'), primaryLink('Recreate Scheduling', home + '?new&from=scheduling')]), page);
  if (!create) {
    const [saved, entries] = await Promise.all([api('/host-mappings'), api('/contributions')]);
    if (!page.isConnected) return;
    page.replaceChildren(panel('Scheduling', p('Built into Elsa Core’s catalog. Recipes use this mapping by default.'),
      link('Inspect Scheduling', '#/inspect/scheduling')));
    for (const entry of entries) {
      const encoded = encodeURIComponent(key(entry));
      page.append(panel(entry.title, p(key(entry), 'hint'), entry.mapping
        ? node('div', {}, p(entry.mapping.features.join(', ') || 'Mapped to Core'), link('Use in capability', '#/capabilities/new?use=' + encoded))
        : link('Create host mapping', '#/contributions/new?map=' + encoded)));
    }
    for (const item of saved) {
      page.append(node('article', { class: 'catalog-entry panel' },
        node('h2', {}, item.name), p(key(item) + ' · Elsa Core Server', 'hint'),
        ...item.rules.map(r => node('details', {}, node('summary', {}, contributionName(r.contribution)),
          p(r.packageId), ...r.features.map(f => p(f, 'hint')),
          p(r.includeActivity ? 'Include activity assembly' : 'PreparedStandaloneStarts = true'))),
        node('div', { class: 'actions' }, primaryLink('Create recipe', '#/recipes/new?add=scheduling&mapping=' + encodeURIComponent(key(item))))));
    }
    return;
  }
  const snapshot = await api('/composition-inspection');
  if (!page.isConnected) return;
  const core = snapshot.core.targets[0];
  const name = node('input', { maxlength: 60, placeholder: 'Team scheduling', value: copy ? 'Scheduling for Core' : '' });
  const id = node('input', { maxlength: 64, placeholder: 'team-scheduling', value: copy ? 'scheduling-core' : '' });
  const version = node('input', { maxlength: 32, value: '1.0.0' });
  let customId = false;
  name.oninput = () => {
    if (!customId) id.value = name.value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  };
  id.oninput = () => { customId = !!id.value; };
  const form = node('div', {}, panel('Elsa Core · Server', p(core.host, 'hint'),
    label('Mapping name', name), node('div', { class: 'fields' }, label('Identifier', id), label('Version', version))));
  const readRules = JSON.parse(snapshot.mappings).rules.map(rule => {
    const archive = node('select', {}, node('option', { value: '' }, 'Choose a package'),
      snapshot.packages.map(pkg => node('option', { value: pkg.id }, pkg.id + ' ' + pkg.version)));
    if (copy) archive.value = rule.packages[0].id;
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
    const effect = node('input', { type: 'checkbox', checked: copy });
    const setting = rule.settings[0], asset = rule.assets[0];
    const extras = node('summary', {}, 'Other Server features');
    const more = node('details', {}, extras, search, node('div', { class: 'pilot-list' }, other));
    more.onchange = () => {
      const count = other.filter(row => row.firstChild.checked).length;
      extras.textContent = 'Other Server features' + (count ? ' · ' + count + ' selected' : '');
    };
    form.append(panel(contributionName(rule.contribution), label('Package', archive),
      node('h3', {}, 'Required features'), ...suggested, more,
      node('label', { class: 'mapping-feature' }, effect, node('span', {},
        setting ? 'Enable ' + setting.name : 'Include the Timer assembly',
        node('small', { class: 'hint' }, setting ? setting.feature : asset.destination)))));
    return () => ({ contribution: rule.contribution, packageId: archive.value,
      features: [...checks].filter(([, field]) => field.checked).map(([id]) => id),
      preparedStarts: !!setting && effect.checked, includeActivity: !!asset && effect.checked });
  });
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = p('', 'form-error');
  const save = button('Save mapping', persist, 'primary');
  page.replaceChildren(form, node('aside', {}, panel('Scheduling preview', summary, error,
    node('div', { class: 'actions action-foot' }, save, link('Cancel', home, 'button')))));
  let timer, turn = 0, reviewed;
  function refresh() {
    clearTimeout(timer);
    const token = ++turn;
    save.disabled = true;
    reviewed = null;
    error.textContent = '';
    const draft = { name: name.value.trim(), id: id.value.trim(), version: version.value.trim(),
      host: core.host, rules: readRules.map(read => read()) };
    if (!draft.name || !draft.id || !draft.version || draft.rules.some(r => !r.packageId || !r.features.length)) {
      summary.replaceChildren(p('Enter a name and select a package and features for every contribution.', 'hint'));
      return;
    }
    summary.replaceChildren(p('Checking the plan…', 'hint'));
    timer = setTimeout(async () => {
      if (!page.isConnected) return;
      try {
        const result = await api('/host-mappings/preview', draft);
        if (!page.isConnected || token !== turn) return;
        const server = result.plan.targets[0];
        const direct = server.enabled.filter(f => !core.enabled.includes(f));
        const required = server.closure.filter(f => !direct.includes(f.id) && !core.closure.some(b => b.id === f.id));
        summary.replaceChildren(p(result.matchesScheduling ? 'Matches built-in Scheduling on both targets.'
          : 'This mapping differs from built-in Scheduling. Review the selected features.', 'notice'),
          definitions([['Shared package', draft.rules[0].packageId],
            ['Added features', direct.length + ' direct · ' + required.length + ' dependencies'],
            ['Settings', server.settings.map(s => s.name + ' = ' + s.value).join(', ')],
            ['Activity files', server.assets.map(a => a.destination.split('/').pop()).join(', ')]]),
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
