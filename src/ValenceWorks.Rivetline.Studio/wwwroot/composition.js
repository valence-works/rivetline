import { canLeave, protectChanges } from './unsaved.js';
import { integrations } from './integrations.js';
import { journey, historyPanel, recipeActions } from './journey.js';
import { app, targetName, primary } from './application.js';
import { buildControl, choosePush } from './registries.js';
import { inspectComposition } from './inspection.js';
import { savePreset } from './presets.js';
import { capabilityKey, provides } from './capabilities.js';

export function selectedCapabilities(draft) {
  return [draft.includeReference ? app.title : null, ...(draft.capabilities ?? []).map(item => item.title)]
    .filter(Boolean).join(', ') || 'Preset defaults';
}

// The pilot edits a single intent. A review is valid only for the exact response the user sees.
export function compositionEditor(ui, recipe, current, { addReference, local, presetAction, capabilities, add, mappings, mapping, pair }) {
  const { node, label, link, p, button, panel, definitions, heading, view, api, navigate, directions,
    startBuild, status, notice } = ui;
  const draft = structuredClone(recipe?.composition ?? local?.composition ?? { preset: app.preset, includeReference: false });
  if (pair) draft.hostPair = pair.id;
  if (mapping) draft.hostMapping = mapping;
  const baseName = local ? local.definition.name + ' · ' + local.definition.version : pair?.name ?? app.name;
  if (add && !draft.capabilities?.some(c => capabilityKey(c) === add)) {
    const item = capabilities.find(c => capabilityKey(c) === add);
    draft.capabilities = [...(draft.capabilities ?? []), item];
    if (recipe) notice(item.title + ' is selected for review. Your saved recipe is unchanged.');
  }
  if (addReference && !draft.includeReference) {
    draft.includeReference = true;
    if (recipe) notice(`${app.capability} is selected for review. Your saved recipe is unchanged.`);
  }
  draft.features ??= {};
  const count = (n, term) => n + ' ' + term + (n === 1 ? '' : 's');
  const previous = draft.approval;
  delete draft.approval;
  let revision = 0, review = null, busy = false;
  const name = node('input', { required: true, maxlength: 60, value: recipe?.name ?? '', placeholder: 'For example, Order processing' });
  const nameField = label('Recipe name', name);
  nameField.classList.add('recipe-name');
  const referenceChoice = node('input', { type: 'checkbox', checked: draft.includeReference });
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const retry = button('Retry validation', refresh);
  retry.hidden = true;
  const advanced = node('details', { class: 'panel pilot-advanced' },
    node('summary', {}, 'Advanced', node('span', { class: 'hint' }, 'Packages, features and settings')));
  const controls = node('div', { class: 'stack' });
  advanced.append(controls);
  const save = button(recipe ? 'Save changes' : 'Save recipe', () => persist(false, null, returnButton), 'primary');
  let returnButton;
  const draftSave = button('Save draft', () => persist(false, null, returnButton));
  const author = button(presetAction ? 'Save preset' : 'Save as preset', () => savePreset(ui, draft, local, presetAction, release),
    presetAction ? 'primary' : '');
  author.disabled = true;
  author.hidden = !!ui.hosted || ui.state.settings.applicationLibrary && !ui.state.settings.applicationOwner;
  advanced.hidden = !!ui.hosted;
  const next = button('Review build', showReview, 'primary');
  next.disabled = true;
  function inspect(scope, authored) {
    const base = scope === app.baseline && local;
    const action = button('Inspect', () => inspectComposition(ui, base ? 'local' : scope,
      base ? { local } : { draft, review, authored }), 'text-action inspect-action');
    action.setAttribute('aria-label', 'Inspect ' + (authored ? capabilityKey(authored) : scope === app.baseline ? baseName : app.title));
    action.setAttribute('aria-haspopup', 'dialog');
    return action;
  }
  const capability = node('div', { class: 'pilot-choice' }, node('label', {}, referenceChoice,
    node('span', {}, node('strong', {}, app.title),
      p(app.descriptionOfCapability, 'hint'))), inspect(app.reference));
  const preset = node('div', { class: 'pilot-preset' },
    node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' }, baseName.slice(0, 1).toUpperCase()),
    node('div', {}, node('strong', {}, baseName),
      p(local ? local.definition.description || `Local preset based on ${app.name}.` :
        pair ? 'Review and build both pinned hosts together.' : app.description, 'hint')),
    status('Selected'), inspect(app.baseline));
  const options = node('div', { class: 'stack' });
  const choicesPanel = panel('Optional capabilities', options);
  function showChoices(capabilities, mappings) {
    if (mappings.length) {
      const select = node('select', {}, node('option', { value: '' }, `Built-in ${app.capability}`),
        mappings.map(m => node('option', { value: m.id + '@' + m.version }, m.name + ' · ' + m.id + '@' + m.version)));
      select.value = draft.hostMapping ? draft.hostMapping.id + '@' + draft.hostMapping.version : '';
      select.onchange = () => {
        draft.hostMapping = mappings.find(m => m.id + '@' + m.version === select.value);
        refresh();
      };
      advanced.prepend(label('Host mapping', select, `Applies to built-in and local ${app.capability} contributions.`));
    }
    const localChoices = capabilities.map(item => {
      const key = capabilityKey(item);
      const chosen = node('input', { type: 'checkbox',
        checked: draft.capabilities?.some(c => capabilityKey(c) === key) });
      chosen.onchange = () => {
        const selected = (draft.capabilities ?? []).filter(c => capabilityKey(c) !== key);
        if (chosen.checked) selected.push(item);
        draft.capabilities = selected.length ? selected : undefined;
        refresh();
      };
      return node('div', { class: 'pilot-choice' }, node('label', {}, chosen, node('span', {},
        node('strong', {}, item.title + ' · ' + item.version), p(provides(item), 'hint'), p(key, 'hint'))),
        inspect('authored', item));
    });
    const choices = [capability, ...localChoices];
    options.replaceChildren(...choices);
    if (choices.length > 4) {
      const search = node('input', { type: 'search', class: 'capability-filter', placeholder: 'Filter capabilities', 'aria-label': 'Filter capabilities' });
      const empty = p('No matching capabilities. Try a different name or clear the search.', 'hint');
      empty.hidden = true;
      search.oninput = () => {
        const term = search.value.trim().toLowerCase();
        for (const row of choices) row.hidden = !row.querySelector('label').textContent.toLowerCase().includes(term);
        empty.hidden = choices.some(row => !row.hidden);
      };
      capability.before(search, empty);
    }
  }

  async function loadChoices() {
    save.disabled = true;
    advanced.hidden = true;
    options.replaceChildren(node('p', { role: 'status' },
      'Loading capabilities and mappings… You can rename the recipe while you wait.'));
    try {
      const [items, hosts] = await ui.loadChoices();
      if (!current()) return;
      showChoices(items, hosts);
      advanced.hidden = false;
      save.disabled = false;
    } catch (failure) {
      if (!current()) return;
      options.replaceChildren(node('p', { role: 'alert' }, failure.message),
        button('Retry loading choices', loadChoices));
    }
  }

  if (!ui.loadChoices) showChoices(capabilities, mappings);
  const connections = node('div', { class: 'integration-fields', hidden: true });
  function renderConnections(data) {
    const open = connections.querySelector('details')?.open;
    const block = integrations(ui, draft, data?.requirements, refresh);
    if (!block) return;
    connections.inert = false;
    connections.hidden = false;
    connections.replaceChildren(block);
    block.querySelector('details').open = open || !data;
  }
  let editing = false;
  const snapshot = () => JSON.stringify([name.value, draft]);
  const initial = snapshot();
  const release = protectChanges(() => (editing || presetAction) && snapshot() !== initial,
    presetAction ? 'Discard unsaved preset changes?' : undefined);

  function overview() {
    editing = false;
    error.textContent = '';
    next.textContent = 'Review build';
    journey(ui, 0, recipe.name, baseName,
      node('div', { class: 'actions overview-actions' }, button('Edit recipe', edit), author,
        ui.state.settings.recipeUpgrades?.length ? link('Upgrade recipe', directions('recipes', recipe.id) + '?upgrade', 'button') : null, next),
      panel('Capabilities', p(selectedCapabilities(draft), 'hint')),
      node('aside', {}, panel('Images', summary, error, retry), historyPanel(ui, recipe)),
      recipeActions(ui, recipe));
  }

  function edit() {
    if (presetAction) {
      const creating = presetAction === 'new';
      view.replaceChildren(heading(creating ? 'Create preset' : 'Derive preset', creating
        ? 'Choose the capabilities your recipes should start with. Review the plan, then name and save the preset.'
        : 'Change the inherited selections and save a new version. The base stays unchanged.'),
        node('div', { class: 'detail-grid pilot' }, node('div', {}, panel('Base preset', preset), choicesPanel, connections, advanced),
          node('aside', {}, panel(creating ? 'Preset preview' : 'Derived preset', summary, error, retry,
            node('div', { class: 'actions action-foot' }, author, link('Cancel', '#/presets', 'button'))))));
      return;
    }
    // The pending result can still populate this editor, but the overview's
    // Review build action is no longer reachable.
    ui.timing?.finish('superseded');
    editing = true;
    if (ui.loadChoices) loadChoices();
    returnButton = recipe ? button('Cancel', () => canLeave() && navigate(directions('recipes', recipe.id)), 'text-action')
      : button('Back', () => ui.chooseStart(edit), 'text-action');
    next.textContent = 'Review recipe';
    journey(ui, recipe ? 0 : 2, recipe ? 'Edit recipe' : 'Customize ' + baseName,
      recipe ? 'Changes apply to this recipe only. Review the saved plan before building.'
        : 'Give your recipe a name and choose the capabilities to include.',
      nameField, choicesPanel, connections, advanced,
      node('details', { class: 'plan-summary' }, node('summary', {}, 'Preview images and packages'), preset, summary, author),
      p('Packages are baked into the images. No runtime feed is required.', 'hint'),
      error, retry, node('div', { class: 'journey-actions' },
        returnButton, recipe ? save : [draftSave, next]));
  }

  function override(value, options, update) {
    const field = node('select', {}, ...options.map(([caption, key]) => new Option(caption, key)));
    field.value = value == null ? 'auto' : String(value);
    field.onchange = () => {
      update(field.value === 'auto' ? null : field.value === 'true');
      refresh();
    };
    return field;
  }

  function advancedFields(data) {
    const list = node('div', { class: 'pilot-list' });
    const search = node('input', { type: 'search', placeholder: `Filter ${targetName(app.primary)} features`, 'aria-label': `Filter ${targetName(app.primary)} features` });
    const features = new Set([...(data?.availableFeatures ?? []), ...Object.keys(draft.features)]);
    for (const id of features) {
      const field = override(draft.features[id], [['Automatic', 'auto'], ['Enable', 'true'], ['Disable', 'false']], value => {
        if (value === null) delete draft.features[id];
        else draft.features[id] = value;
      });
      field.setAttribute('aria-label', id);
      list.append(node('label', { class: 'pilot-feature' }, node('span', {}, node('code', {}, id),
        node('small', { class: 'hint', 'data-feature': id })), field));
    }
    search.oninput = () => {
      for (const row of list.children) row.hidden = !row.firstChild.textContent.toLowerCase().includes(search.value.toLowerCase());
    };
    const archive = override(draft.package, [['Automatic', 'auto'], ['Always include', 'true'], ['Exclude', 'false']],
      value => draft.package = value);
    const prepared = override(draft.settingOverride, [['Automatic', 'auto'], ['Enabled', 'true'], ['Disabled', 'false']],
      value => draft.settingOverride = value);
    controls.replaceChildren(p('Automatic follows the plan. Overrides stay in place when you change capabilities.', 'hint'),
      !ui.state.settings.applicationLibrary && (data?.addOn || draft.package != null) ? label(data?.addOn ? data.addOn.id + ' ' + data.addOn.version : 'Package override', archive,
        `${app.name} packages are pinned. Including the archive alone does not enable its features.`) : '',
      app.setting ? label(app.setting, prepared) : '', search, list,
      button('Reset overrides', () => {
        draft.package = draft.settingOverride = null;
        draft.features = {};
        advancedFields(data);
        refresh();
      }));
  }

  function installation(data) {
    const target = primary(data.plan);
    const settings = data.plan.targets.flatMap(t => t.settings.map(s =>
      targetName(t.id) + ' · ' + s.name + ' = ' + s.value));
    const packages = data.plan.targets.flatMap(t => t.packages
      .filter(pkg => data.changes[t.id].addedPackages.includes(pkg.id))
      .map(pkg => targetName(t.id) + ' · ' + pkg.id + ' ' + pkg.version));
    const selections = [draft.includeReference ? app.title : null, ...(draft.capabilities ?? []).map(c => c.title)].filter(Boolean);
    return definitions([
      ...(presetAction ? [['Selected capabilities', selections.join(' · ') || 'Base only']] : []),
      ...(draft.hostMapping ? [['Host mapping', draft.hostMapping.id + '@' + draft.hostMapping.version]] : []),
      ...data.plan.targets.map(t => [targetName(t.id), (t.packageSource === 'baked' ? 'Packages in base image' : count(t.packages.length, 'package')) + ' · ' +
        count(t.closure.length, 'feature') + (Object.values(data.changes[t.id]).some(list => list.length) ||
          t.settings.length || t.assets.length ? ' including dependencies' : ' · Unchanged')]),
      ['Platform', target.platform],
      [`Added to ${app.name}`, packages.length > 1 ? node('details', {},
        node('summary', {}, packages.length + ' packages'),
        node('div', { class: 'pilot-list' }, packages.map(item => p(item)))) : packages[0] ?? 'No additional packages'],
      ['Configuration', settings.length
        ? settings.join(' · ')
        : draft.includeReference ? app.configuration : 'No additional configuration declared.']
    ]);
  }

  let initialized = false;
  async function refresh() {
    const turn = ++revision;
    if (turn > 1) ui.timing?.finish('superseded');
    review = null;
    connections.inert = true;
    error.textContent = '';
    author.disabled = next.disabled = true;
    retry.hidden = draftSave.hidden = true;
    if (editing) next.textContent = 'Checking recipe…';
    for (const badge of controls.querySelectorAll('[data-feature]')) badge.textContent = '';
    summary.replaceChildren(p(recipe && !editing
      ? 'Checking packages and dependencies. You can open the editor now.' : 'Checking the composition…', 'hint'));
    const started = performance.now();
    try {
      const data = await api('/composition-reviews', draft);
      if (turn !== revision || !current()) return;
      ui.timing?.record('request', started);
      const rendering = performance.now();
      if (!ui.hosted && !initialized) { advancedFields(data); initialized = true; }
      renderConnections(data);
      const target = primary(data.plan);
      const closure = new Set(target.closure.map(f => f.id));
      for (const badge of controls.querySelectorAll('[data-feature]')) {
        const id = badge.dataset.feature;
        badge.textContent = target.enabled.includes(id) ? 'Enabled' : closure.has(id) ? 'Required dependency' : 'Off';
      }
      summary.replaceChildren(installation(data),
        data.requirements && recipe && !editing
          ? p('Deployment pending · ' + data.requirements.pendingBindings.join(', '), 'hint') : null,
        local && local.composition.includeReference !== draft.includeReference
        ? p(draft.includeReference ? `Adds ${app.capability} to the base preset.` : `Removes inherited ${app.capability}.`, 'hint') : '',
        previous && previous !== data.digest ? p('This plan needs a new review.', 'hint')
          : previous ? status('Approved') : recipe ? status('Draft') : '');
      review = data;
      author.disabled = next.disabled = busy;
      ui.timing?.record('render', rendering);
      ui.timing?.finish('ready');
      if (editing) next.textContent = 'Review recipe';
    } catch (failure) {
      if (turn !== revision || !current()) return;
      ui.timing?.finish('failed');
      summary.replaceChildren(p(presetAction ? 'Resolve the conflict before saving this preset.' :
        recipe && !editing ? 'Unable to verify these images. Retry or edit the recipe before building.'
          : 'Resolve the conflict before building. You can still save this draft.', 'hint'));
      renderConnections(null);
      error.textContent = failure.message;
      retry.hidden = draftSave.hidden = false;
      if (editing) next.textContent = 'Review recipe';
      if (!ui.hosted && !initialized) {
        advancedFields(null);
        advanced.open = true;
      }
    }
  }

  function details(data) {
    const { plan } = data;
    const names = items => items.length ? items.join(', ') : 'None';
    const technical = node('details', { class: 'panel pilot-advanced' }, node('summary', {}, 'Technical details'),
      definitions([['Review digest', node('code', {}, data.digest)]]));
    for (const target of plan.targets) {
      const changes = data.changes[target.id];
      technical.append(node('details', { class: 'action-foot' },
        node('summary', {}, targetName(target.id) + ' inventory and features'),
        definitions([['Enabled directly', names(changes.addedFeatures)], ['Required by dependencies', names(changes.addedDependencies)],
          ['Removed', names(changes.removedFeatures)],
          ['Settings', names(target.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value))],
          ['Package files', names(target.assets.map(a => a.destination))],
          ['Base', target.baseImage], ['Package source', target.packageSource], ['Context', data.contexts[target.id]]]),
        node('div', { class: 'pilot-list' }, target.packages.map(a => node('details', {},
          node('summary', {}, a.id + ' ' + a.version), node('code', {}, 'SHA-512 ' + a.sha512))),
        target.closure.map(f => node('div', {}, node('code', {}, f.id), p(f.requires.length
          ? 'Requires ' + f.requires.join(', ') : 'No declared dependencies', 'hint'))))));
    }
    technical.append(node('details', { class: 'action-foot' }, node('summary', {}, 'Plan, input pins and reasons'),
      node('pre', {}, JSON.stringify(plan, null, 2))));
    return technical;
  }

  function showReview() {
    if (!review || !name.reportValidity()) return;
    const customized = Object.keys(draft.features).length || draft.package != null || draft.settingOverride != null;
    const back = button('Back', editing ? edit : overview, 'text-action');
    returnButton = back;
    const approve = button('Approve and build', () => persist(true, null, approve, back), 'primary');
    const control = buildControl(ui, approve, () => choosePush(ui, name.value, Object.keys(review.contexts),
      push => persist(true, push, approve, back)));
    const targets = review.plan.targets;
    const hosts = node('section', { class: 'host-list', 'aria-label': 'Output images' }, targets.map(t =>
      node('div', { class: 'host-row' }, node('span', { class: 'nav-icon base-icon', 'aria-hidden': 'true' }),
        node('div', {}, node('strong', {}, targetName(t.id)),
          p(count(t.closure.length, 'feature') + ' · ' + t.platform, 'hint'),
          review.changes[t.id].addedPackages.length ? p('Adds ' + review.changes[t.id].addedPackages.join(', '), 'hint') : null),
        node('span', {}, (t.packageSource === 'baked' ? 'Packages in base image' : count(t.packages.length, 'package'))))));
    const technical = details(review);
    technical.querySelector('summary').after(preset, installation(review));
    const total = field => Object.values(review.changes).reduce((sum, item) => sum + item[field].length, 0);
    const changes = panel('Capabilities', node('div', { class: 'stack' },
      draft.includeReference ? [node('div', { class: 'actions' }, node('strong', {}, app.title), inspect(app.reference)),
        p(app.descriptionOfCapability), p(app.configuration, 'hint')]
        : draft.capabilities?.length ? null : p(app.title + ' is off.'),
      ...(draft.capabilities ?? []).map(item => node('div', {}, node('div', { class: 'actions' },
        node('strong', {}, item.title + ' · ' + item.version), inspect('authored', item)), p(provides(item), 'hint'))),
      p(count(total('addedFeatures'), 'feature') + ' enabled directly · ' + total('addedDependencies') +
        ' required by dependencies · ' + total('removedFeatures') + ' removed', 'hint'),
      customized ? p('Check your overrides in Technical details before approving.', 'hint') : null));
    journey(ui, recipe ? 0 : 3, editing ? 'Review ' + name.value : 'Review build',
      editing ? 'One build will produce ' + count(targets.length, 'image') + ' with a single lock and receipt.' : name.value,
      hosts, changes, integrations(ui, draft, review.requirements), technical, error,
      p(editing ? 'Saving creates the recipe. You can review and start a build from its overview.'
        : (ui.hosted ? 'Approving starts one Preview build for all images with one lock and receipt.' : 'Approving saves this exact plan and starts a build.') +
          (ui.state.settings.registryPublishing ? ' Publishing requires a separate choice.' : ''), 'hint'),
      node('div', { class: 'journey-actions' }, back, editing ? save : control));
  }

  async function persist(build, push, ...buttons) {
    if (busy || (!build && !name.reportValidity()) || (build && !review)) return;
    busy = true;
    error.textContent = '';
    for (const b of [author, save, draftSave, next, ...buttons]) b.disabled = true;
    const intent = { ...draft, approval: build ? review.digest : null };
    let saved;
    try {
      saved = await api('/editions' + (recipe ? '/' + recipe.id : ''), {
        name: name.value, platform: pair?.platform ?? app.platform, composition: intent
      });
      release();
      if (build) await startBuild(saved, push);
      else {
        await navigate(directions('recipes', saved.id), 'Recipe saved.');
      }
    } catch (failure) {
      if (saved) {
        await navigate(directions('recipes', saved.id), failure.message, true);
      } else error.textContent = failure.message;
    } finally {
      busy = false;
      for (const b of [save, draftSave, next, ...buttons]) b.disabled = false;
      author.disabled = next.disabled = !review;
    }
  }

  referenceChoice.onchange = () => { draft.includeReference = referenceChoice.checked; refresh(); };
  if (recipe && !addReference && !add && !mapping) {
    overview();
    ui.timing?.record('overview');
  }
  else edit();
  refresh();
}
