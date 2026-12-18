import { inspectComposition } from './inspection.js';
import { savePreset } from './presets.js';
import { capabilityKey, provides } from './capabilities.js';

// The pilot edits a single intent. A review is valid only for the exact response the user sees.
export function coreEditor(ui, recipe, current, { addScheduling, local, deriving, capabilities, add, mappings, mapping, pair }) {
  const { node, label, link, p, button, panel, definitions, heading, state, view, api, navigate, directions,
    duplicate, archiveTask, startBuild, formatTime, status, notice } = ui;
  const draft = structuredClone(recipe?.composition ?? local?.composition ?? { preset: 'elsa-core', scheduling: false });
  if (pair) draft.hostPair = pair.id;
  if (mapping) draft.hostMapping = mapping;
  const backendName = pair ? 'Foundation Backend' : 'Server';
  const baseName = local ? local.definition.name + ' · ' + local.definition.version : pair?.name ?? 'Elsa Core';
  if (add && !draft.capabilities?.some(c => capabilityKey(c) === add)) {
    const item = capabilities.find(c => capabilityKey(c) === add);
    draft.capabilities = [...(draft.capabilities ?? []), item];
    if (recipe) notice(item.title + ' is selected for review. Your saved recipe is unchanged.');
  }
  if (addScheduling && state.settings.corePilot && !draft.scheduling) {
    draft.scheduling = true;
    if (recipe) notice('Scheduling is selected for review. Your saved recipe is unchanged.');
  }
  draft.features ??= {};
  const previous = draft.approval;
  delete draft.approval;
  let revision = 0, review = null, busy = false;
  const name = node('input', { required: true, maxlength: 60, value: recipe?.name ?? '', placeholder: 'For example, Order processing' });
  const schedule = node('input', { type: 'checkbox', checked: draft.scheduling, disabled: !state.settings.corePilot });
  const summary = node('div', { class: 'stack', 'aria-live': 'polite' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const advanced = node('details', { class: 'panel pilot-advanced' },
    node('summary', {}, 'Advanced', node('span', { class: 'hint' }, 'Packages, features and settings')));
  const controls = node('div', { class: 'stack' });
  if (mappings.length) {
    const select = node('select', {}, node('option', { value: '' }, 'Built-in Scheduling'),
      mappings.map(m => node('option', { value: m.id + '@' + m.version }, m.name + ' · ' + m.id + '@' + m.version)));
    select.value = draft.hostMapping ? draft.hostMapping.id + '@' + draft.hostMapping.version : '';
    select.onchange = () => {
      draft.hostMapping = mappings.find(m => m.id + '@' + m.version === select.value);
      refresh();
    };
    advanced.append(label('Host mapping', select, 'Applies to built-in and local Scheduling contributions.'));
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
    if (!state.settings.corePilot) return null;
    const base = scope === 'core' && local;
    const action = button('Inspect', () => inspectComposition(ui, base ? 'local' : scope,
      base ? { local } : { draft, review, authored }), 'text-action inspect-action');
    action.setAttribute('aria-label', 'Inspect ' + (authored ? capabilityKey(authored) : scope === 'core' ? baseName : 'Run on a schedule'));
    action.setAttribute('aria-haspopup', 'dialog');
    return action;
  }
  const capability = node('div', { class: 'pilot-choice' }, node('label', {}, schedule,
    node('span', {}, node('strong', {}, 'Run on a schedule'),
      p('Start workflows at recurring intervals or use a Timer in a workflow.', 'hint'))), inspect('scheduling'));
  const localChoices = capabilities.map(item => {
    const key = capabilityKey(item);
    const chosen = node('input', { type: 'checkbox', disabled: !state.settings.corePilot,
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
      p(local ? local.definition.description || 'Local preset based on Elsa Core.' : pair ?
        'Foundation Backend and Elsa Studio built from the same recipe.' :
        'Workflow authoring, execution and JavaScript. Includes Server and Elsa Studio.', 'hint')),
    status('Selected'), inspect('core'));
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
      recent.length ? panel('Build history', recent.map(b => node('div', { class: 'pills action-foot' },
        link(formatTime(b.createdAt), directions('builds', b.id)), status(b.status)))) : null));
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
    const search = node('input', { type: 'search', placeholder: 'Filter Server features', 'aria-label': 'Filter Server features' });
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
    const prepared = override(draft.preparedStarts, [['Automatic', 'auto'], ['Enabled', 'true'], ['Disabled', 'false']],
      value => draft.preparedStarts = value);
    controls.replaceChildren(p('Overrides stay with this recipe when you change capabilities. Automatic follows the plan.', 'hint'),
      label(data?.addOn ? data.addOn.id + ' ' + data.addOn.version : 'Scheduling package', archive,
        'Core packages are pinned. Including the archive alone does not enable its features.'),
      label('PreparedStandaloneStarts', prepared), search, list,
      button('Reset overrides', () => {
        draft.package = draft.preparedStarts = null;
        draft.features = {};
        advancedFields(data);
        refresh();
      }));
  }

  function installation(data) {
    const [server, studio] = data.plan.targets;
    const added = data.addOn && server.packages.some(a => a.id === data.addOn.id);
    return definitions([
      ...(draft.hostMapping ? [['Host mapping', draft.hostMapping.id + '@' + draft.hostMapping.version]] : []),
      [backendName, server.packages.length + ' packages · ' + server.closure.length + ' features including dependencies'],
      ['Elsa Studio', studio.packages.length + ' packages · ' + studio.closure.length + ' features'],
      ...(pair && draft.scheduling ? [['Scheduling mapping', 'Recurring starts and Timer → ' + backendName]] : []),
      ['Platform', server.platform],
      ['Added to Core', server.packages.filter(pkg => data.plan.reasons.some(r => r.kind === 'package' && r.sourceKind === 'contribution' && r.id === pkg.id))
        .map(pkg => pkg.id + ' ' + pkg.version).join(', ') || (added ? data.addOn.id + ' ' + data.addOn.version : 'No additional packages')],
      ['Configuration', draft.scheduling ? 'Set the interval when authoring a workflow.' : 'No new connection required.']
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
      const server = data.plan.targets[0];
      const closure = new Set(server.closure.map(f => f.id));
      for (const badge of controls.querySelectorAll('[data-feature]')) {
        const id = badge.dataset.feature;
        badge.textContent = server.enabled.includes(id) ? 'Enabled' : closure.has(id) ? 'Required dependency' : 'Off';
      }
      summary.replaceChildren(installation(data), local && local.composition.scheduling !== draft.scheduling
        ? p(draft.scheduling ? 'Adds Scheduling to the base preset.' : 'Removes inherited Scheduling.', 'hint') : '',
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
    const [server] = plan.targets;
    const names = items => items.length ? items.join(', ') : 'None';
    const technical = node('details', { class: 'panel pilot-advanced' }, node('summary', {}, 'Advanced'),
      definitions([['Enabled on Server', names(data.addedFeatures)], ['Required by dependencies', names(data.addedDependencies)],
        ['Removed from Server', names(data.removedFeatures)],
        ['Settings', names(server.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value))],
        ['Activity files', names(server.assets.map(a => a.destination))], ['Review digest', node('code', {}, data.digest)]]));
    for (const target of plan.targets) {
      technical.append(node('details', { class: 'action-foot' },
        node('summary', {}, target.id === 'server' ? backendName + ' inventory and features' : 'Elsa Studio inventory and features'),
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
    const customized = Object.keys(draft.features).length || draft.package != null || draft.preparedStarts != null;
    const back = button('Edit recipe', () => {
      content.querySelector('aside .panel').insertBefore(error, next.parentElement);
      edit();
    });
    const approve = button('Approve and build', () => persist(true, approve, back), 'primary');
    const included = panel(baseName, inspect('core'), p(backendName + ' and Elsa Studio on ' + review.plan.targets[0].platform, 'hint'),
      node('div', { class: 'stack' }, installation(review)));
    const changes = panel('Changes to Core', node('div', { class: 'stack' },
      draft.scheduling ? [node('div', { class: 'actions' }, node('strong', {}, 'Run on a schedule'), inspect('scheduling')),
        p('Recurring starts and the Timer activity share one Scheduling package.'),
        p(backendName + ' enables scheduled triggers and stages the activity. Elsa Studio keeps its reviewed inventory.', 'hint')]
        : draft.capabilities?.length ? null : p('Run on a schedule is off.'),
      ...(draft.capabilities ?? []).map(item => node('div', {}, node('div', { class: 'actions' },
        node('strong', {}, item.title + ' · ' + item.version), inspect('authored', item)), p(provides(item), 'hint'))),
      p(review.addedFeatures.length + ' features enabled directly · ' + review.addedDependencies.length +
        ' required by dependencies · ' + review.removedFeatures.length + ' removed', 'hint'),
      customized ? p('Check your explicit overrides in Advanced before approving.', 'hint') : null));
    view.replaceChildren(heading('Review build', name.value), node('div', { class: 'detail-grid pilot' },
      node('div', {}, changes, details(review)), node('aside', {}, included, error,
        node('div', { class: 'actions' }, approve, back))));
  }

  async function persist(build, ...buttons) {
    if (busy || (!build && !name.reportValidity()) || (build && !review)) return;
    busy = true;
    error.textContent = '';
    for (const b of [author, save, next, ...buttons]) b.disabled = true;
    const intent = { ...draft, approval: build ? review.digest : null };
    let saved;
    try {
      saved = await api('/editions' + (recipe ? '/' + recipe.id : ''), {
        name: name.value, platform: review?.plan.targets[0].platform ?? pair?.platform ?? 'linux/arm64', composition: intent
      });
      if (build) await startBuild(saved);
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

  schedule.onchange = () => { draft.scheduling = schedule.checked; refresh(); };
  edit();
  if (state.settings.corePilot) refresh();
  else {
    save.disabled = true;
    summary.replaceChildren(p('Elsa Core needs the Keelchart pilot on the worker. Mount the prepared inputs at /keelchart.', 'hint'),
      node('details', {}, node('summary', {}, 'Set up the pilot'), p('Run tools/stage-keelchart.py with the ACS checkout and the ARM64 evidence directory. See docs/studio.md.', 'hint')));
  }
}
