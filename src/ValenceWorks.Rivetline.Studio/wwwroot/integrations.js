import { app, targetName } from './application.js';
import { contributionName } from './contributions.js';

const sameSlot = (a, b) => a.target === b.target && a.consumer === b.consumer && a.slot === b.slot;

export function integrations(ui, draft, review, refresh) {
  const { node, label, panel, button, p, definitions } = ui;
  const profile = app.integration;
  if (!profile) return null;
  const choices = draft.integrations ?? { connections: [profile.default], default: profile.default, overrides: [] };
  const consumer = r => contributionName(r.consumer) + ' · ' + targetName(r.target) + ' / ' + r.slot;
  const rows = review?.plan.requirements ?? [];
  const content = panel('Integrations');
  if (review) {
    const ready = review.build === 'ready' ? 'Build ready' : 'Build ' + review.build;
    content.append(p(ready + ' · Deployment ' + review.deployment, 'hint'),
      definitions(rows.map(r => [consumer(r), r.connection + (r.source === 'default' ? ' (default)' : ' (override)')])),
      p('Bind ' + review.pendingBindings.join(', ') + ' to ' + (profile.providerName || profile.provider) +
        ' at deployment. Credentials stay outside the recipe and image.', 'hint'));
  }
  if (!refresh) return content;

  function commit() {
    draft.integrations = choices;
    refresh();
  }
  function select(title, value, options, apply) {
    const field = node('select', { 'aria-label': title }, options.map(([key, text]) => new Option(text, key)));
    field.value = value;
    field.onchange = () => { apply(field.value); commit(); };
    return label(title, field);
  }
  const names = choices.connections.map(name => [name, name]);
  const editor = node('details', { class: 'action-foot' }, node('summary', {}, 'Customize connections'));
  const name = node('input', { placeholder: 'reporting', maxlength: 64, pattern: '[a-z][a-z0-9_\\-]*',
    'aria-label': 'New logical connection', autocomplete: 'off' });
  name.oninput = () => name.setCustomValidity('');
  const add = button('Add connection', () => {
    if (!name.value || choices.connections.includes(name.value))
      name.setCustomValidity('Enter a new, unique logical name.');
    else if (name.validity.patternMismatch)
      name.setCustomValidity('Use lowercase letters, digits, _ or - and start with a letter.');
    if (!name.reportValidity()) return;
    choices.connections.push(name.value);
    commit();
  });
  const fields = node('div', { class: 'stack action-foot' },
    select('Shared default', choices.default, names, value => choices.default = value),
    node('div', { class: 'actions' }, name, add));
  add.disabled = names.length >= 32;
  for (const id of choices.connections) {
    if (id !== choices.default && !choices.overrides.some(o => o.connection === id))
      fields.append(button('Remove ' + id, () => {
        choices.connections = choices.connections.filter(c => c !== id);
        commit();
      }, 'text-action'));
  }
  for (const slot of rows) {
    const explicit = choices.overrides.find(o => sameSlot(o, slot));
    fields.append(select(consumer(slot), explicit?.connection ?? '',
      [['', 'Use default (' + choices.default + ')'], ...names], connection => {
        choices.overrides = choices.overrides.filter(o => !sameSlot(o, slot));
        const { target, consumer, slot: key } = slot;
        if (connection) choices.overrides.push({ target, consumer, slot: key, connection });
      }));
  }
  // An inactive explicit assignment must be recoverable without silently discarding it.
  if (!review) for (const item of choices.overrides)
    fields.append(button('Reset ' + consumer(item) + ' (' + item.connection + ')', () => {
      choices.overrides = choices.overrides.filter(o => o !== item);
      commit();
    }));
  editor.append(fields);
  content.append(editor);
  return content;
}
