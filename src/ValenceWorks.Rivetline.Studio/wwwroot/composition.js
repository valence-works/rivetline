import { app, targetName, primary } from './application.js';
import { buildControl, choosePush } from './registries.js';
import { inspectComposition } from './inspection.js';
import { savePreset } from './presets.js';
import { capabilityKey, provides } from './capabilities.js';

// The pilot edits a single intent. A review is valid only for the exact response the user sees.
export function compositionEditor(ui, recipe, current, { addReference, local, deriving, capabilities, add, mappings, mapping, pair }) {
  const { node, label, link, p, button, panel, definitions, heading, state, view, api, navigate, directions,
    duplicate, archiveTask, startBuild, formatTime, status, notice } = ui;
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
  const referenceChoice = node('input', { type: 'checkbox', checked: draft.includeReference });
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const advanced = node('details', { class: 'panel pilot-advanced' },
    node('summary', {}, 'Advanced', node('span', { class: 'hint' }, 'Packages, features and settings')));
  const controls = node('div', { class: 'stack' });
  if (mappings.length) {
    const select = node('select', {}, node('option', { value: '' }, `Built-in ${app.capability}`),
      mappings.map(m => node('option', { value: m.id + '@' + m.version }, m.name + ' · ' + m.id + '@' + m.version)));
    select.value = draft.hostMapping ? draft.hostMapping.id + '@' + draft.hostMapping.version : '';
    select.onchange = () => {
      draft.hostMapping = mappings.find(m => m.id + '@' + m.version === select.value);
      refresh();
    };
    advanced.append(label('Host mapping', select, `Applies to built-in and local ${app.capability} contributions.`));
  }
  advanced.append(controls);
  if (!recipe && !deriving) advanced.append(link('Start a manual recipe with your own inputs', '#/recipes/new?advanced=1'));
  const save = button('Save draft', () => persist(false));
  const author = button(deriving ? 'Save preset' : 'Save as preset', () => savePreset(ui, draft, local, deriving),
    deriving ? 'primary' : '');
  author.disabled = true;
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
  const preset = node('div', { class: 'pilot-preset' },
    node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' }, baseName.slice(0, 1).toUpperCase()),
    node('div', {}, node('strong', {}, baseName),
      p(local ? local.definition.description || `Local preset based on ${app.name}.` :
        pair ? 'Review and build both pinned hosts together.' : app.description, 'hint')),
    status('Selected'), inspect(app.baseline));
  const choices = panel(deriving ? 'Base preset' : 'Application preset', preset,
    !recipe && !deriving ? link('Browse application presets', '#/presets') : null,
    !recipe && !deriving ? link('Browse host pairs', '#/pairs') : null,
    !recipe && !deriving && !local && !state.settings.sampleSource.archived && state.bases.some(b => b.builtIn && !b.archived)
      ? link('Use the Hello sample instead', '#/recipes/new?preset=hello') : null);
  const recent = state.builds.filter(b => b.edition.id === recipe?.id && !b.archived).slice(0, 5);
  const content = node('div', { class: 'detail-grid pilot' }, node('div', {}, choices,
    panel('Capabilities', capability, ...localChoices),
    advanced, deriving ? null : panel('Recipe', label('Recipe name', name))),
    node('aside', {}, panel(deriving ? 'Derived preset' : 'Your application', summary, error,
      node('div', { class: 'actions action-foot' }, deriving ? [author, link('Cancel', '#/presets', 'button')] : [next, save])),
      recent.length ? panel('Build history', ...recent.map(b => node('div', { class: 'pills action-foot' },
        link(formatTime(b.createdAt), directions('builds', b.id)), status(b.status),
        b.runtimeValidation ? node('small', { class: 'hint' }, 'Runtime · ' + b.runtimeValidation.status) : null))) : null));
  function edit() {
    if (deriving) {
      view.replaceChildren(heading('Derive preset', 'Change the inherited selections and save a new version. The base stays unchanged.'), content);
      return;
    }
    view.replaceChildren(heading(recipe?.name ?? 'Create a recipe', 'Start with a preset, then choose what your application can do.',
      recipe ? [author, button('Create variant', () => duplicate(recipe)),
        button('Delete recipe', () => archiveTask('recipes', recipe.id, recipe.name, false))] : [author]), content);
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
    controls.replaceChildren(p('Overrides stay with this recipe when you change capabilities. Automatic follows the plan.', 'hint'),
      data?.addOn || draft.package != null ? label(data?.addOn ? data.addOn.id + ' ' + data.addOn.version : 'Package override', archive,
        `${app.name} packages are pinned. Including the archive alone does not enable its features.`) : null,
      app.setting ? label(app.setting, prepared) : null, search, list,
      button('Reset overrides', () => {
        draft.package = draft.settingOverride = null;
        draft.features = {};
        advancedFields(data);
        refresh();
      }));
  }

  function installation(data) {
    const target = primary(data.plan);
    const contributed = new Set(data.plan.reasons
      .filter(r => r.kind === 'package' && r.sourceKind === 'contribution').map(r => r.id));
    const packages = target.packages.filter(pkg => contributed.has(pkg.id) || pkg.id === data.addOn?.id)
      .map(pkg => pkg.id + ' ' + pkg.version);
    return definitions([
      ...(draft.hostMapping ? [['Host mapping', draft.hostMapping.id + '@' + draft.hostMapping.version]] : []),
      ...data.plan.targets.map(t => [targetName(t.id), count(t.packages.length, 'package') + ' · ' +
        count(t.closure.length, 'feature') + (t.id === app.primary ? ' including dependencies' : ' · Unchanged')]),
      ['Platform', target.platform],
      [`Added to ${app.name}`, packages.length > 1 ? node('details', {},
        node('summary', {}, packages.length + ' packages'),
        node('div', { class: 'pilot-list' }, packages.map(item => p(item)))) : packages[0] ?? 'No additional packages'],
      ['Configuration', draft.includeReference ? app.configuration : 'No additional configuration declared.']
    ]);
  }

  let initialized = false;
  async function refresh() {
    const turn = ++revision;
    review = null;
    error.textContent = '';
    author.disabled = next.disabled = true;
    for (const badge of controls.querySelectorAll('[data-feature]')) badge.textContent = '';
    summary.replaceChildren(p('Checking the composition…', 'hint'));
    try {
      const data = await api('/composition-reviews', draft);
      if (turn !== revision || !current()) return;
      if (!initialized) { advancedFields(data); initialized = true; }
      review = data;
      const target = primary(data.plan);
      const closure = new Set(target.closure.map(f => f.id));
      for (const badge of controls.querySelectorAll('[data-feature]')) {
        const id = badge.dataset.feature;
        badge.textContent = target.enabled.includes(id) ? 'Enabled' : closure.has(id) ? 'Required dependency' : 'Off';
      }
      summary.replaceChildren(installation(data), local && local.composition.includeReference !== draft.includeReference
        ? p(draft.includeReference ? `Adds ${app.capability} to the base preset.` : `Removes inherited ${app.capability}.`, 'hint') : '',
        previous && previous !== data.digest ? p('This plan needs a new review.', 'hint') : '');
      author.disabled = next.disabled = busy;
    } catch (failure) {
      if (turn !== revision || !current()) return;
      summary.replaceChildren(p(deriving ? 'Resolve the conflict before saving this preset.' :
        'Resolve the conflict before building. You can still save this draft.', 'hint'));
      error.textContent = failure.message;
      if (!initialized) {
        advancedFields(null);
        advanced.open = true;
      }
    }
  }

  function details(data) {
    const { plan } = data;
    const target = primary(plan);
    const names = items => items.length ? items.join(', ') : 'None';
    const technical = node('details', { class: 'panel pilot-advanced' }, node('summary', {}, 'Advanced'),
      definitions([[`Enabled on ${targetName(app.primary)}`, names(data.addedFeatures)], ['Required by dependencies', names(data.addedDependencies)],
        [`Removed from ${targetName(app.primary)}`, names(data.removedFeatures)],
        ['Settings', names(target.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value))],
        ['Package files', names(target.assets.map(a => a.destination))], ['Review digest', node('code', {}, data.digest)]]));
    for (const target of plan.targets) {
      technical.append(node('details', { class: 'action-foot' },
        node('summary', {}, targetName(target.id) + ' inventory and features'),
        definitions([['Base', target.baseImage], ['Package source', target.packageSource], ['Context', data.contexts[target.id]]]),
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
    const back = button('Edit recipe', () => {
      content.querySelector('aside .panel').insertBefore(error, next.parentElement);
      edit();
    });
    const approve = button('Approve and build', () => persist(true, null, approve, back), 'primary');
    const control = buildControl(ui, approve, () => choosePush(ui, name.value, Object.keys(review.contexts),
      push => persist(true, push, approve, back)));
    const included = panel(baseName, inspect(app.baseline), p(review.plan.targets.map(t => targetName(t.id)).join(' · ') + ' on ' + review.plan.targets[0].platform, 'hint'),
      node('div', { class: 'stack' }, installation(review)));
    const changes = panel(`Changes to ${app.name}`, node('div', { class: 'stack' },
      draft.includeReference ? [node('div', { class: 'actions' }, node('strong', {}, app.title), inspect(app.reference)),
        p(app.descriptionOfCapability), p(app.configuration, 'hint')]
        : draft.capabilities?.length ? null : p(app.title + ' is off.'),
      ...(draft.capabilities ?? []).map(item => node('div', {}, node('div', { class: 'actions' },
        node('strong', {}, item.title + ' · ' + item.version), inspect('authored', item)), p(provides(item), 'hint'))),
      p(count(review.addedFeatures.length, 'feature') + ' enabled directly · ' + review.addedDependencies.length +
        ' required by dependencies · ' + review.removedFeatures.length + ' removed', 'hint'),
      customized ? p('Check your explicit overrides in Advanced before approving.', 'hint') : null));
    view.replaceChildren(heading('Review build', name.value), node('div', { class: 'detail-grid pilot' },
      node('div', {}, changes, details(review)), node('aside', {}, included, error,
        node('div', { class: 'actions' }, control, back))));
  }

  async function persist(build, push, ...buttons) {
    if (busy || (!build && !name.reportValidity()) || (build && !review)) return;
    busy = true;
    error.textContent = '';
    for (const b of [author, save, next, ...buttons]) b.disabled = true;
    const intent = { ...draft, approval: build ? review.digest : null };
    let saved;
    try {
      saved = await api('/editions' + (recipe ? '/' + recipe.id : ''), {
        name: name.value, platform: pair?.platform ?? app.platform, composition: intent
      });
      if (build) await startBuild(saved, push);
      else {
        await navigate(directions('recipes', saved.id), 'Draft saved.');
      }
    } catch (failure) {
      if (saved) {
        await navigate(directions('recipes', saved.id), failure.message, true);
      } else error.textContent = failure.message;
    } finally {
      busy = false;
      for (const b of [save, next, ...buttons]) b.disabled = false;
      author.disabled = next.disabled = !review;
    }
  }

  referenceChoice.onchange = () => { draft.includeReference = referenceChoice.checked; refresh(); };
  edit();
  refresh();
}
