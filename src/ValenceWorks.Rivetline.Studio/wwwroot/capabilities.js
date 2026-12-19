import { app, targetName, primary, matchesReference } from './application.js';
import { inspectComposition } from './inspection.js';
import { contributionName, contributionList } from './contributions.js';

export const capabilityKey = c => c.id + '@' + c.version;
export const provides = c => c.contributions.map(id => c.definitions?.find(d => capabilityKey(d) === id)?.title ?? contributionName(id)).join(' · ');

export async function capabilityEditor(ui, recreate, use) {
  const { node, view, api, heading, panel, definitions, label, link, p, button, navigate } = ui;
  const page = node('div', { class: 'detail-grid pilot capability-editor' }, p('Loading contributions…', 'hint'));
  view.replaceChildren(heading('Create capability', `Combine contributions and preview their implementation on ${app.name}.`), page);
  let snapshot;
  try { snapshot = await api('/composition-inspection'); }
  catch (error) { page.replaceChildren(p(error.message, 'form-error')); return; }
  if (!page.isConnected) return;
  const items = await contributionList(api, snapshot);
  if (!page.isConnected) return;
  const title = node('input', { required: true, maxlength: 60, placeholder: 'For example, Order processing',
    value: recreate ? app.capability : '' });
  const id = node('input', { required: true, maxlength: 64, placeholder: 'order-processing', value: recreate ? app.reference : '' });
  const version = node('input', { required: true, maxlength: 32, value: '1.0.0' });
  let customId = false;
  title.oninput = () => {
    if (!customId) id.value = title.value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  };
  id.oninput = () => { customId = !!id.value; };
  const choices = items.map(c => node('input', { type: 'checkbox', value: c.key, disabled: !c.mapping,
    checked: !!c.mapping && (c.key === use || recreate && snapshot.reference.contributions.includes(c.key)) }));
  const search = node('input', { type: 'search', placeholder: 'Search contributions', 'aria-label': 'Search contributions' });
  const rows = items.map((c, i) => node('div', { class: 'pilot-choice' }, node('label', {}, choices[i],
    node('span', {}, node('strong', {}, c.title), c.description ? p(c.description, 'hint') : null, p(c.key, 'hint'))),
    c.mapping ? null : link(`Map to ${app.name}`, '#/contributions/new?map=' + encodeURIComponent(c.key))));
  search.oninput = e => {
    e.stopPropagation();
    for (const row of rows) row.hidden = !row.textContent.toLowerCase().includes(search.value.trim().toLowerCase());
  };
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = p('', 'form-error');
  const save = button('Save capability', persist, 'primary');
  const form = node('div', {}, panel('Identity', node('div', { class: 'stack' }, label('Capability name', title),
    node('div', { class: 'fields' }, label('Identifier', id), label('Version', version)))),
    panel('Contributions', link('Create contribution', '#/contributions/new'), search, ...rows));
  page.replaceChildren(form, node('aside', {}, panel(`${app.name} preview`, summary, error,
    node('div', { class: 'actions action-foot' }, save, link('Cancel', '#/capabilities', 'button')))));
  let timer, turn = 0, reviewed;
  function refresh() {
    clearTimeout(timer);
    const token = ++turn;
    save.disabled = true;
    reviewed = null;
    error.textContent = '';
    const contributions = choices.filter(c => c.checked).map(c => c.value);
    const draft = { title: title.value.trim(), id: id.value.trim(), version: version.value.trim(), contributions };
    if (!draft.title || !draft.id || !draft.version || !contributions.length) {
      summary.replaceChildren(p('Enter a name, identifier and version, then select at least one contribution.', 'hint'));
      return;
    }
    summary.replaceChildren(p('Checking the plan…', 'hint'));
    timer = setTimeout(async () => {
      if (!page.isConnected) return;
      try {
        const result = await api('/capabilities/preview', draft);
        if (token !== turn || !page.isConnected) return;
        const target = primary(result.plan), baseline = primary(snapshot.baseline);
        const packages = target.packages.filter(pkg => !baseline.packages.some(p => p.id === pkg.id));
        const direct = target.enabled.filter(f => !baseline.enabled.includes(f));
        const required = target.closure.filter(f => !direct.includes(f.id) && !baseline.closure.some(b => b.id === f.id));
        summary.replaceChildren(p(result.matchesReference ? matchesReference()
          : 'Keelchart validated the ' + targetName(app.primary) + ' plan.', 'notice'),
          definitions([[`Added to ${targetName(app.primary)}`, packages.map(p => p.id + ' ' + p.version).join(', ') || 'No new packages'],
            ['Features', direct.length + ' direct · ' + required.length + ' dependencies'],
            ['Settings', target.settings.map(s => s.name + ' = ' + s.value).join(', ') || 'None'],
            ['Package files', target.assets.map(a => a.destination.split('/').pop()).join(', ') || 'None']]),
          node('details', {}, node('summary', {}, 'Feature details'),
            [...direct, ...required.map(f => f.id)].map(f => p(f, 'hint'))),
          node('details', {}, node('summary', {}, 'Capability declaration'),
            node('pre', {}, JSON.stringify(JSON.parse(result.catalog).capabilities.find(c => c.id === capabilityKey(result.definition)), null, 2))));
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
      await api('/capabilities', reviewed);
      if (page.isConnected) await navigate('#/capabilities', 'Saved ' + capabilityKey(reviewed) + ' in the local catalog.');
    } catch (failure) {
      error.textContent = failure.message;
      form.inert = false;
      save.disabled = false;
    }
  }
  form.addEventListener('input', refresh);
  refresh();
}

export function capabilityCard(ui, entry, snapshot, add) {
  const { node, button, p, link, primaryLink } = ui;
  const key = capabilityKey(entry), encoded = encodeURIComponent(key);
  const inspect = button('Inspect', () => inspectComposition(ui, 'authored', { authored: entry, snapshot }));
  inspect.setAttribute('aria-haspopup', 'dialog');
  return node('article', { class: 'catalog-entry panel' },
    node('div', { class: 'catalog-identity' }, node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' },
      entry.title.slice(0, 1).toUpperCase()),
      node('div', {}, node('h2', {}, link(entry.title, '#/inspect/authored?key=' + encoded, 'catalog-name')),
        p(key, 'hint')), node('span', { class: 'status' }, 'Local')),
    p(provides(entry)), p(`Works with ${app.name} · ` + primary(snapshot.baseline).platform, 'hint'),
    node('div', { class: 'actions' }, primaryLink('Create recipe', '#/recipes/new?capability=' + encoded),
      add, inspect, ui.canPublish ? link('Publish', '#/catalogs/publish?kind=capability&key=' + encoded, 'button') : null,
      link('Export plan', '/api/capabilities/' + encoded + '/export', 'button')));
}
