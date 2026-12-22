import { suggestedName } from './manifest-suggestions.js';
import { app, featureKey, reviewHosts, targetName } from './application.js';

const endpoint = '/capabilities/from-features';
const slug = value => value.replace(/([a-z0-9])([A-Z])/g, '$1-$2').toLowerCase()
  .replace(/[^a-z0-9]+/g, '-').slice(0, 64).replace(/^-|-$/g, '');
const names = values => values.join(', ') || 'None';

export function featureReview(ui, page, { selected, inventory, reviewed, snapshot, contributions, mappings, hostTitle,
  back, discard, identity, packageList, release, inventories, findProvider }) {
  const { node, label, api, panel, p, definitions, button, link, primaryLink } = ui;
  const items = [...selected.values()];
  for (const item of items) {
    const { feature } = item;
    item.matches = mappings(feature);
    const complete = c => c.mapping.features.every(id => selected.has(featureKey(feature.target, id)));
    if (!item.edit) {
      const match = item.matches.find(c => (!item.preferred || item.preferred === c.key) && complete(c));
      const sharedId = items.some(i => i !== item && i.feature.id === feature.id);
      item.edit = { reuse: match?.key ?? '', title: suggestedName(feature), id: slug(sharedId ? feature.target + '-' + feature.id : feature.id),
        description: (feature.description ?? '').slice(0, 500), settings: {}, includeAssembly: false };
    }
    // Dropping a feature during adjustment must also drop its wider automatic mapping.
    const reuse = item.matches.find(c => c.key === item.edit.reuse);
    if (!reuse || identity.suggestion && !complete(reuse)) item.edit.reuse = '';
  }
  const suggested = [...new Set(items.map(i => i.matches.find(c => c.key === i.edit.reuse)?.title || i.edit.title))];
  const combined = suggested.join(' + ');
  const name = node('input', { maxlength: 60, required: true, placeholder: 'What should people be able to do?',
    value: identity.title ?? (combined.length <= 60 ? combined : app.name.slice(0, 36) + ' · ' + items.length + ' features') });
  const id = node('input', { maxlength: 64, required: true, value: identity.id ?? slug(name.value) });
  const version = node('input', { maxlength: 32, required: true, value: identity.version ?? '1.0.0' });
  name.oninput = () => {
    identity.title = name.value;
    if (!identity.id) id.value = slug(name.value);
  };
  id.oninput = () => { identity.id = id.value || null; };
  version.oninput = () => { identity.version = version.value; };

  function proposal({ feature, pkg, edit, matches }) {
    const choice = node('select', { 'aria-label': 'Contribution for ' + feature.id },
      matches.map(c => new Option('Reuse · ' + c.title + (c.builtin ? ' · Catalog' : ' · ' + c.version), c.key)),
      new Option('New contribution', ''));
    choice.value = edit.reuse;
    const body = node('div', { class: 'stack' });
    function update() {
      const selectedMatch = matches.find(c => c.key === edit.reuse);
      if (selectedMatch) {
        const { mapping, requires, key, description } = selectedMatch;
        const extra = mapping.features.filter(featureId => !selected.has(featureKey(feature.target, featureId)));
        body.replaceChildren(p(description || key, 'hint'),
          ...(extra.length ? [p('Also enables ' + names(extra), 'hint')] : []),
          node('details', {}, node('summary', {}, 'View existing mapping'),
            definitions([['Contribution', key], ['Host', mapping.host], ['Features', names(mapping.features)],
              ['Required contributions', names(requires.map(k => contributions.find(c => c.key === k)?.title ?? k))],
              ['Settings', names(mapping.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value))],
              ['Package files', names(mapping.assemblyPackages ?? mapping.assets.map(a => a.destination))]])));
        return;
      }
      const title = node('input', { maxlength: 60, value: edit.title });
      title.oninput = () => { edit.title = title.value; };
      const key = node('input', { maxlength: 64, value: edit.id });
      key.oninput = () => { edit.id = key.value; };
      const description = node('textarea', { rows: 2, maxlength: 500 }, edit.description);
      description.oninput = () => { edit.description = description.value; };
      const settings = feature.publicBooleanSettings.map(setting => {
        const field = node('select', {}, new Option('Host default', ''), new Option('True', 'true'), new Option('False', 'false'));
        field.value = String(edit.settings[setting] ?? '');
        field.onchange = () => {
          if (!field.value) delete edit.settings[setting];
          else edit.settings[setting] = field.value === 'true';
        };
        return label(setting, field);
      });
      const assembly = node('input', { type: 'checkbox', checked: edit.includeAssembly });
      assembly.onchange = () => { edit.includeAssembly = assembly.checked; };
      body.replaceChildren(label('Contribution name', title),
        node('details', {}, node('summary', {}, 'Edit declaration and mapping'),
          node('div', { class: 'stack' }, label('Contribution identifier', key), label('Description', description),
            p('New contributions use the capability version. The planner includes required features automatically.', 'hint'),
            settings, pkg.hasAssembly && !pkg.included
              ? node('label', { class: 'check' }, assembly, 'Stage ' + feature.packageId + '.dll as a separate host asset') : null)));
    }
    choice.onchange = () => { edit.reuse = choice.value; update(); };
    update();
    return node('article', { class: 'feature-proposal' },
      node('h3', {}, feature.displayName || feature.id),
      p(feature.packageId + ' · ' + pkg.package.version, 'hint'),
      node('div', { class: 'feature-route' }, targetName(feature.target), ' → ', node('code', {}, feature.id)),
      feature.requires.length ? p('Required features · ' + names(feature.requires), 'hint') : null,
      choice, body);
  }

  // A reused contribution is one decision, even if it enables many features.
  const excluded = new Set();
  const activeItems = () => items.filter(i => !excluded.has(i));
  function groupedProposals() {
    const rows = [];
    const shown = new Set();
    for (const item of items) {
      const reuse = item.matches.find(c => c.key === item.edit.reuse);
      if (reuse && shown.has(reuse.key)) continue;
      const members = reuse ? items.filter(i => i.edit.reuse === reuse.key) : [item];
      if (reuse) shown.add(reuse.key);
      const host = targetName(item.feature.target);
      const title = reuse?.title ?? suggestedName(item.feature);
      const include = node('input', { type: 'checkbox', checked: true, 'aria-label': 'Include ' + title + ' on ' + host });
      const body = node('div', {}, reuse ? node('details', {}, node('summary', {}, 'View mapping'),
        definitions([['Contribution', reuse.key], ['Features', names(reuse.mapping.features)],
          ['Packages', names([...new Set(members.map(m => m.feature.packageId + ' ' + m.pkg.package.version))])],
          ['Required contributions', names(reuse.requires ?? [])],
          ['Package files', names(reuse.mapping.assemblyPackages ?? reuse.mapping.assets?.map(a => a.destination) ?? [])],
          ['Settings', names((reuse.mapping.settings ?? []).map(s => s.feature + '.' + s.name + ' = ' + s.value))]]))
        : proposal(item));
      include.onchange = () => {
        for (const member of members) {
          if (include.checked) excluded.delete(member);
          else excluded.add(member);
        }
        body.hidden = !include.checked;
      };
      rows.push(node('section', { class: 'feature-proposal' },
        node('label', { class: 'check' }, include, reuse ? title : host + ' · New contribution'),
        reuse ? p(host + ' · Reuse ' + reuse.mapping.features.length + (reuse.mapping.features.length === 1 ? ' feature' : ' features'), 'hint') : null, body));
    }
    return rows;
  }

  const editor = node('div', {}, panel('Name your capability', node('div', { class: 'stack' },
    label('Capability name', name), node('div', { class: 'fields' }, label('Identifier', id), label('Version', version)))),
    panel('Suggested contributions', identity.suggestion
      ? p(identity.suggestion + '. Uncheck a contribution to leave it out, or adjust the individual features.', 'hint')
      : p('Reuse a matching contribution or name a new behavior. Shared contributions are included once.', 'hint'),
      ...(identity.suggestion ? groupedProposals() : items.map(proposal))));
  const plan = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const saveLabel = identity.suggestion ? 'Approve and save' : 'Create capability';
  const submit = button(saveLabel, save, 'primary');
  function applyExclusions() {
    for (const item of excluded) selected.delete(item.feature.key);
  }
  function adjust() {
    applyExclusions();
    back();
  }
  const previous = button(identity.suggestion ? 'Adjust features' : 'Back to features', adjust);
  const cancel = identity.suggestion ? button('Discard suggestion', () => {
    if (window.confirm('Discard this suggestion and your edits?')) discard();
  }, 'text-action') : null;
  const container = node('div', { class: 'feature-layout feature-review' }, editor,
    node('aside', { class: 'explore-surface feature-basket' }, node('h2', {}, 'Review host plan'),
      p(hostTitle, 'hint'), plan, error, node('div', { class: 'actions action-foot' }, submit, previous, cancel)));
  page.replaceChildren(container);
  name.focus({ preventScroll: true });
  page.scrollIntoView({ block: 'start' });
  let revision = 0, timer, validated;

  function request() {
    const existing = new Set(), drafts = [];
    for (const { feature, edit } of activeItems()) {
      if (edit.reuse) existing.add(edit.reuse);
      else drafts.push({ target: feature.target, feature: feature.id, id: edit.id.trim(), title: edit.title.trim(),
        description: edit.description.trim(), includeAssembly: edit.includeAssembly, settings: { ...edit.settings } });
    }
    return { title: name.value.trim(), id: id.value.trim(), version: version.value.trim(),
      existing: [...existing], drafts, reviewId: inventory.reviewId, graphSha256: inventory.graphSha256 };
  }

  function renderPlan(result, input) {
    const inherited = (result.definition.definitions ?? []).filter(c => !result.definition.contributions.includes(c.id + '@' + c.version));
    const graphUsed = reviewed && result.definition.definitions?.some(c => c.mapping.graphSha256 === inventory.graphSha256);
    plan.replaceChildren(p('Plan validated', 'notice'),
      definitions([['Contributions', input.drafts.length + ' new · ' + input.existing.length + ' reused'],
        ...(inherited.length ? [['Required contributions', names(inherited.map(c => c.title))]] : []),
      ]),
      ...reviewHosts(ui, result.plan, snapshot.baseline),
      node('details', {}, node('summary', {}, 'Feature details'),
        ...result.plan.targets.map(t => definitions([['Host', t.host], ['Platform', t.platform],
          ['Selected', names(activeItems().filter(i => i.feature.target === t.id).map(i => i.feature.id))]]))),
      ...(graphUsed ? [node('details', {}, node('summary', {}, 'Included package graph'), packageList(ui, reviewed))] : []),
      p('Saving adds these definitions to your library. Recipes stay unchanged.', 'hint'));
  }

  function recovery() {
    // Match the selection to catalog findings without interpreting planner error text.
    for (const { feature, edit, matches } of activeItems()) {
      const host = inventories.get(feature.target);
      const features = new Map(host.features.map(f => [f.id, f]));
      const contribution = matches.find(c => c.key === edit.reuse);
      const roots = contribution?.mapping.features ?? [feature.id];
      const related = new Set(roots);
      for (const id of related)
        for (const dep of features.get(id)?.requires ?? []) related.add(dep);
      const issue = host.issues?.find(i => i.kind !== 'conflict' && related.has(i.chain[0]));
      if (!issue) continue;
      const missing = issue.chain.at(-1);
      const actions = node('div', { class: 'actions' });
      if (issue.kind === 'missing' && feature.target === app.primary && app.runtimeKind)
        actions.append(button('Find package', () => {
          applyExclusions();
          findProvider(missing);
        }));
      const remove = roots.length > 1
        ? 'Remove contribution “' + contribution.title + '” (' + roots.length + ' features)'
        : 'Remove requesting feature';
      actions.append(button(remove, () => {
        for (const item of items)
          if (item.feature.key === feature.key || edit.reuse && item.edit.reuse === edit.reuse) excluded.add(item);
        adjust();
      }));
      const advice = feature.target !== app.primary && issue.kind === 'missing'
        ? 'This host uses pinned packages. Add the provider in Application Designer and review the updated bundle.'
        : null;
      return [p('Check ' + targetName(feature.target) + ' · ' + (feature.displayName || feature.id), 'hint'),
        ...(advice ? [p(advice, 'hint')] : []), actions];
    }
    return [p('Check the mapping or return to your selection. Your edits are preserved.', 'hint')];
  }

  function refresh() {
    const turn = ++revision;
    clearTimeout(timer);
    submit.disabled = true;
    validated = null;
    error.textContent = '';
    if (!activeItems().length) {
      plan.replaceChildren(p('Include at least one contribution to review this capability.', 'hint'));
      return;
    }
    plan.replaceChildren(p('Checking the selected features together…', 'hint'));
    timer = setTimeout(async () => {
      if (!container.isConnected) return;
      const input = request();
      try {
        const result = await api(endpoint + '/preview', input);
        if (turn !== revision || !container.isConnected) return;
        renderPlan(result, input);
        validated = { ...input, digest: result.digest };
        submit.disabled = false;
      } catch (e) {
        if (turn !== revision || !container.isConnected) return;
        plan.replaceChildren(...recovery());
        error.textContent = e.message;
      }
    }, 250);
  }
  editor.addEventListener('input', refresh);
  editor.addEventListener('change', e => {
    if (e.target.matches('select, input[type=checkbox]')) refresh();
  });
  async function save() {
    if (!validated || submit.disabled) return;
    editor.inert = submit.disabled = previous.disabled = true;
    if (cancel) cancel.disabled = true;
    submit.textContent = 'Saving…';
    try {
      const { definition } = await api(endpoint, validated);
      if (!container.isConnected) return;
      release();
      const key = encodeURIComponent(definition.id + '@' + definition.version);
      page.replaceChildren(panel('Capability created', p(definition.title + ' · ' + definition.version),
        p('Use it in a recipe or select it when creating a preset.', 'hint'),
        node('div', { class: 'actions action-foot' },
          primaryLink('Create recipe', '#/recipes/new?preset=' + encodeURIComponent(app.preset) + '&capability=' + key),
          link('Inspect capability', '#/inspect/authored?key=' + key, 'button'),
          link('Create preset', '#/presets/new?capability=' + key, 'button'), link('Open capabilities', '#/capabilities'),
          identity.suggestion ? button('Review another suggestion', () => ui.navigate('#/explore/features?suggest=capabilities')) : null)));
      page.scrollIntoView({ block: 'nearest' });
    } catch (e) {
      editor.inert = previous.disabled = false;
      error.textContent = e.message;
      if (cancel) cancel.disabled = false;
      submit.textContent = saveLabel;
      plan.replaceChildren(button('Review again', refresh));
    }
  }
  refresh();
}
