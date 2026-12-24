import { journey } from './journey.js';
import { protectChanges } from './unsaved.js';

function imageChanges({ node, p }, before, after) {
  const details = (label, items) => items.length ? node('details', { class: 'bundle-hosts' },
    node('summary', {}, label + ' · ' + items.length),
    node('div', { class: 'catalog-rows', tabindex: 0 }, items.map(item => p(item)))) : null;
  const index = host => new Map(host.packages.map(pkg => [pkg.id.toLowerCase(), pkg]));
  const a = index(before), b = index(after);
  const changes = [], repacked = [];
  for (const id of [...new Set([...a.keys(), ...b.keys()])].sort()) {
    const old = a.get(id), next = b.get(id);
    if (!old) changes.push('Added ' + next.id + ' ' + next.version);
    else if (!next) changes.push('Removed ' + old.id + ' ' + old.version);
    else if (old.version !== next.version) changes.push(old.id + ' · ' + old.version + ' → ' + next.version);
    else if (old.sha512 !== next.sha512) repacked.push(old.id + ' ' + old.version);
  }
  const state = (host, id) => host.enabled.includes(id) ? 'Selected' : host.disabled.includes(id) ? 'Disabled' : host.closure.includes(id) ? 'Required' : 'Absent';
  const features = [...new Set([...before.closure, ...after.closure, ...before.enabled, ...after.enabled, ...before.disabled, ...after.disabled])].sort()
    .filter(id => state(before, id) !== state(after, id))
    .map(id => id + ' · ' + state(before, id) + ' → ' + state(after, id));
  const diff = (from, to) => [...from.filter(v => !to.includes(v)).map(v => 'Removed ' + v),
    ...to.filter(v => !from.includes(v)).map(v => 'Added ' + v)];
  const same = before.image === after.image && before.platform === after.platform;
  return node('section', { class: 'catalog-host' },
    node('h3', {}, before.label === after.label ? after.label : before.label + ' → ' + after.label),
    p([same ? 'Same base image' : 'Base image changed', changes.length + repacked.length + ' package changes',
      features.length + ' feature changes', before.context === after.context ? 'Same context' : 'Build context changed'].join(' · ')),
    repacked.length ? p('Package bytes changed at the same version. Check with the publisher before saving. ' + repacked.join(', '), 'form-error') : null,
    details('Package changes', changes), details('Feature changes', features),
    details('Setting changes', diff(before.settings, after.settings)),
    details('Asset changes', diff(before.assets, after.assets)),
    details('Image inputs', [before, after].map((h, i) => (i ? 'Proposed · ' : 'Current · ') + h.platform + ' · ' + h.image + ' · Context ' + h.context)));
}

export function upgradeRecipe(ui, recipe, current) {
  const { node, label, link, p, button, panel, api, directions, openApplication, state } = ui;
  const choices = state.settings.recipeUpgrades;
  const destination = node('select', {}, choices.map(item => new Option('v' + item.version, item.key)));
  const name = node('input', { value: recipe.name, required: true, maxlength: 60 });
  const result = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = node('p', { role: 'alert', class: 'form-error' });
  const cancel = link('Cancel', directions('recipes', recipe.id), 'button');
  const save = button('Save upgraded copy', saveCopy, 'primary');
  const compare = button('Compare again', preview);
  let saving = false;
  const protectName = () => protectChanges(() => name.value !== recipe.name, 'Discard the new recipe name?');
  let release = protectName();
  let review;
  const path = () => '/editions/' + recipe.id + '/upgrades/' + destination.value;
  async function preview() {
    if (saving) return;
    review = null;
    compare.hidden = true;
    save.disabled = compare.disabled = destination.disabled = true;
    error.textContent = '';
    result.replaceChildren(p('Checking both versions and comparing the image plans…', 'hint'));
    try {
      const started = performance.now();
      const data = await api(path());
      if (!current()) return;
      ui.timing?.record('request', started);
      const rendering = performance.now();
      const { before, after } = data;
      if (data.name !== recipe.name) throw new Error('The recipe was renamed. Reopen it before comparing.');
      const selections = plan => [plan.preset, ...plan.capabilities, plan.mapping].filter(Boolean).join(', ') || 'Base preset';
      result.replaceChildren(panel('v' + before.version + ' → v' + after.version,
        node('details', { class: 'bundle-hosts' }, node('summary', {}, 'Preset, capabilities and mapping'),
          p('Current · ' + selections(before)), p('Proposed · ' + selections(after))),
        ...after.hosts.map(host => imageChanges(ui, before.hosts.find(old => old.id === host.id), host))),
        label('New recipe name', name, 'The copy will be a draft in v' + after.version + '. Review and build it there to generate a new lock.'));
      review = data.review;
      save.disabled = false;
      ui.timing?.record('render', rendering);
      ui.timing?.finish('ready');
    } catch (e) {
      if (!current()) return;
      ui.timing?.finish('failed');
      result.replaceChildren();
      compare.hidden = false;
      error.textContent = e.message;
    } finally { compare.disabled = destination.disabled = false; }
  }
  async function saveCopy() {
    if (!review || save.disabled || !name.reportValidity()) return;
    saving = true;
    release = protectChanges(() => true, 'Leave while saving? The copy may still be created.');
    save.disabled = compare.disabled = destination.disabled = name.disabled = true;
    error.textContent = '';
    save.textContent = 'Rechecking and saving…';
    try {
      const saved = await api(path(), { name: name.value, review });
      if (!current()) return;
      release();
      location.assign(openApplication(destination.value, directions('recipes', saved.id)));
    } catch (e) {
      if (!current()) return;
      saving = false;
      release = protectName();
      compare.hidden = false;
      error.textContent = e.status ? e.message : 'Connection interrupted. Check the destination for your copy before retrying.';
      save.textContent = 'Save upgraded copy';
      compare.disabled = destination.disabled = name.disabled = false;
      save.disabled = true;
      compare.focus();
    }
  }
  destination.onchange = preview;
  journey(ui, 0, 'Upgrade ' + recipe.name, state.settings.applicationLabel,
    panel(choices.length === 1 ? 'Upgrade to v' + choices[0].version : 'Choose a newer catalog', p('Your original recipe, its approvals, locks and build history stay in the current version.'),
      choices.length > 1 ? label('Destination version', destination) : null),
    result, error, compare,
    node('div', { class: 'journey-actions' }, cancel, save));
  ui.timing?.record('overview');
  return preview();
}
