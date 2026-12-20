import { folderSource, prepareRequest } from './bundle-source.js';

const slug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, '-').slice(0, 64).replace(/^-|-$/g, '');
const versionPattern = '(0|[1-9][0-9]{0,8})(\\.(0|[1-9][0-9]{0,8})){2}';
const idPattern = '[a-z0-9]+([.\\-][a-z0-9]+)*';

export async function bundleCreator(ui, current, info, describe, page) {
  const { node, api, heading, panel, link, primaryLink, button, label, p, task } = ui;
  const path = '/application-bundles';
  const workspace = info.ready ? await api(path + '/authoring') : null;
  if (!current()) return;
  let source, draft, cards;
  const error = node('p', { class: 'form-error', role: 'alert' });
  const stack = (...items) => node('div', { class: 'stack' }, items);
  const columns = (...items) => node('div', { class: 'bundle-columns' }, items);
  const disclosure = (title, ...items) => node('details', { class: 'bundle-hosts' }, node('summary', {}, title), stack(...items));
  const field = (obj, key, title, hint, options = {}) => label(title, node('input', {
    value: obj[key], required: true, maxlength: 90, pattern: '.*\\S.*',
    oninput: e => { obj[key] = e.target.value; }, ...options
  }), hint);
  const identity = obj => columns(
    field(obj, 'id', 'Identifier', 'Lowercase letters, digits, dots and hyphens.', { maxlength: 64, pattern: idPattern }),
    field(obj, 'version', 'Version', 'For example, 1.0.0', { maxlength: 32, pattern: versionPattern }));
  const description = (obj, key = 'description') => field(obj, key, 'Description', null, { required: false, maxlength: 300 });
  const check = (text, checked, onchange, disabled = false) => node('label', { class: 'check' },
    node('input', { type: 'checkbox', checked, disabled, onchange: e => onchange(e.target.checked) }), text);
  const size = bytes => (bytes / 1024 ** 2).toLocaleString(undefined, { maximumFractionDigits: 1 }) + ' MiB';

  function show(step, title, intro, contents, back, next, action = 'Continue') {
    error.textContent = '';
    const steps = node('ol', { class: 'steps', 'aria-label': 'Bundle progress' },
      ['Application', 'Contents', 'Templates', 'Export'].map((name, i) => node('li',
        { class: i <= step ? 'reached' : '', 'aria-current': i === step ? 'step' : null }, node('span', {}, i + 1), name)));
    const controls = node('fieldset', { class: 'bundle-fields' }, contents,
      node('div', { class: 'bundle-actions' }, back ? button('Back', back) : link('Cancel', '#/applications', 'button'),
        next ? node('button', { type: 'submit', class: 'primary' }, action) : null));
    const progress = node('p', { class: 'hint', role: 'status' });
    const form = node('form', { onsubmit: async event => {
      event.preventDefault();
      if (controls.disabled || !next) return;
      controls.disabled = true;
      error.textContent = '';
      if (step === 2) progress.textContent = 'Packaging files, checking hashes and planning each host. This can take a minute…';
      try { await next(); }
      catch (failure) { error.textContent = failure.message; }
      finally { progress.textContent = ''; controls.disabled = false; }
    } }, controls, progress, error);
    page.replaceChildren(steps, heading(title, intro), form);
    const h1 = page.querySelector('h1');
    h1.tabIndex = -1;
    h1.focus({ preventScroll: true });
    window.scrollTo(0, 0);
  }

  function start(value) {
    source = value;
    if (!source) return application();
    const profile = source.profile;
    draft = {
      revision: source.revision || null, name: source.name, id: source.id,
      version: source.version?.replace(/\d+$/, patch => Number(patch) + 1) || '1.0.0',
      presetName: profile.name, description: profile.description, targets: { ...profile.targets },
      capability: profile.capability, descriptionOfCapability: profile.descriptionOfCapability,
      pairs: source.pairs.map(item => item.id), presets: source.presets.map(item => item.key), newPresets: [],
      configuration: profile.configuration || '', includeReadiness: false,
      labels: Object.fromEntries(Object.entries(profile.labels || {}).map(([key, item]) =>
        [key, { title: item.title || key, description: item.description || '' }])),
      library: [...(source.includedLibrary || [])], templates: []
    };
    cards = source.templates.map(({ source: item, choice }) => ({
      key: item.key, name: choice.name || item.name, description: choice.description || item.description,
      included: !choice.hidden, recommended: choice.recommended
    }));
    application();
  }

  function application() {
    const picker = node('input', { type: 'file', webkitdirectory: true, multiple: true, 'aria-label': 'Application folder' });
    picker.onchange = async () => {
      if (!picker.files.length) return;
      try {
        picker.disabled = true;
        const chosen = await folderSource(Array.from(picker.files));
        if (current()) start(chosen);
      } catch (failure) {
        error.textContent = failure instanceof SyntaxError ? 'Check the application profile and host declarations in this folder.' : failure.message;
        picker.disabled = false;
        picker.value = '';
      }
    };
    const choose = stack(p('Choose a prepared folder containing the application profile, host contexts, package archives and composition files. You can also select a parent folder containing profile and pairs.', 'hint'),
      node('div', { class: 'bundle-picker' }, picker, p('Studio reads metadata locally and uploads the selected inputs when you prepare the ZIP.', 'hint')),
      workspace && workspace !== source ? button('Use current application', () => start(workspace)) : null);
    if (!source) return show(0, 'Create a bundle', 'Start with files from the application publisher.',
      [panel('Choose build inputs', choose)], null, null);
    const app = source.profile;
    show(0, 'Create a bundle', 'Share a versioned application with another Studio workspace. Your current application stays unchanged.', [
      panel('Application details', stack(
        p((source.selected ? 'From folder' : 'Current application') + ' · ' + app.name + ' · ' + app.platform, 'hint'),
        field(draft, 'name', 'Application name'), identity(draft),
        disclosure('Customize the profile', field(draft, 'presetName', 'Baseline preset'), description(draft),
          ...Object.keys(draft.targets).map(key => field(draft.targets, key, 'Host label for ' + key, null, { maxlength: 60 })),
          field(draft, 'capability', 'Capability name'), description(draft, 'descriptionOfCapability'),
          field(draft, 'configuration', 'Configuration instructions', null, { required: false, maxlength: 320 }),
          ...Object.entries(draft.labels).map(([key, item]) => disclosure(key, field(item, 'title', 'Contribution name'), description(item)))),
        disclosure('Choose different build inputs', choose)))
    ], null, contents);
  }

  function addPreset() {
    const choices = [
      ...source.recipes.map(recipe => ({ recipe, name: recipe.name + ' · saved recipe' })),
      { name: draft.presetName }, ...source.pairs.map(pair => ({ name: pair.name, pair: pair.id }))
    ];
    const select = node('select', {}, choices.map((choice, index) => node('option', { value: index }, choice.name)));
    const toggle = node('input', { type: 'checkbox', checked: true });
    const option = node('label', { class: 'check' }, toggle, 'Include ' + draft.capability);
    const name = node('input', { required: true, maxlength: 60 });
    const value = { id: '', version: '1.0.0', description: '' };
    const keys = identity(value);
    const id = keys.querySelector('input');
    const sync = () => { value.id = id.value = slug(name.value); };
    const suggest = () => {
      const choice = choices[select.value];
      option.hidden = !!choice.recipe;
      name.value = choice.recipe?.name || choice.name + (toggle.checked ? ' + ' + draft.capability : '');
      sync();
    };
    select.onchange = toggle.onchange = suggest;
    name.oninput = sync;
    suggest();
    task('Add a preset', [label('Start from', select, 'Saved recipes keep their host choices and capabilities.'),
      option, label('Preset name', name), keys, description(value)], 'Add preset', () => {
      const key = value.id + '@' + value.version;
      if (!name.value.trim()) throw new Error('Name this preset.');
      if (source.presets.some(item => item.key === key) || draft.newPresets.some(item => presetKey(item) === key))
        throw new Error('Choose a different identifier or version.');
      const { recipe, pair } = choices[select.value];
      draft.newPresets.push({ ...value, name: name.value.trim(), recipeId: recipe?.id || null, pair: pair || null,
        includeReference: !recipe && toggle.checked });
      contents();
    });
  }

  const presetKey = item => item.id + '@' + item.version;
  const toggleItem = (list, key, included) => {
    if (included && !list.includes(key)) list.push(key);
    if (!included && list.includes(key)) list.splice(list.indexOf(key), 1);
  };

  function contents() {
    const needed = new Set(source.presets.filter(item => draft.presets.includes(item.key)).map(item => item.pair));
    for (const item of draft.newPresets)
      needed.add(item.pair || source.recipes.find(recipe => recipe.id === item.recipeId)?.pair);
    for (const pair of needed) if (pair) toggleItem(draft.pairs, pair, true);
    const extras = [];
    for (const [type, group] of [['capability', source.capabilities], ['mapping', source.mappings], ['contribution', source.contributions]]) {
      for (const item of group) {
        const key = type + ':' + item.key;
        extras.push(check(item.title + ' · ' + type + ' · ' + item.key, draft.library.includes(key),
          included => toggleItem(draft.library, key, included), item.available === false));
        if (item.available === false) extras.push(p('Requires a workspace feed review and cannot travel with this application.', 'hint'));
      }
    }
    const pairPicker = node('input', { type: 'file', webkitdirectory: true, multiple: true, 'aria-label': 'Host pair folder' });
    pairPicker.onchange = async () => {
      if (!pairPicker.files.length) return;
      pairPicker.disabled = true;
      try {
        const pair = await source.addPair(Array.from(pairPicker.files));
        draft.pairs.push(pair.id);
        if (pairPicker.isConnected) contents();
      } catch (failure) {
        error.textContent = failure instanceof SyntaxError ? 'Check the recipe in this host folder.' : failure.message;
        pairPicker.value = '';
      } finally { pairPicker.disabled = false; }
    };
    const variables = source.readinessVariables || Object.keys(source.profile.readiness?.environment || {});
    show(1, 'Choose what to include', 'Studio includes the parent presets, mappings and contributions required by your choices.', [
      panel('Hosts and capabilities', stack(
        p(draft.presetName + ' · ' + Object.values(draft.targets).join(' + ')),
        p('Includes ' + draft.capability + ', its catalog, package archives and pinned base references.', 'hint'),
        ...source.pairs.map(pair => check(pair.name + ' · ' + pair.platform + (needed.has(pair.id) ? ' · Required by a preset' : ''),
          draft.pairs.includes(pair.id), yes => toggleItem(draft.pairs, pair.id, yes), needed.has(pair.id))),
        source.addPair ? disclosure('Add another host pair', p('Choose a prepared host pair directory with the same targets.', 'hint'),
          node('div', { class: 'bundle-picker' }, pairPicker)) : null,
        extras.length ? disclosure('Additional library items', ...extras) : null,
        source.profile.readinessTarget || source.profile.readiness ? stack(
          check('Include the runtime readiness check', draft.includeReadiness, yes => { draft.includeReadiness = yes; }),
          p('Enable this to let recipients test the running host. It shares the profile’s environment values. Check for secrets first.', 'hint'),
          variables.length ? disclosure('Environment variables (' + variables.length + ')',
            ...variables.map(key => node('code', {}, key))) : null) : null)),
      panel('Presets', stack(
        p('Add a reusable configuration for this bundle. Saved recipes and build history stay in this workspace.', 'hint'),
        ...source.presets.map(item => check(item.name + ' · ' + item.key, draft.presets.includes(item.key), yes => {
          toggleItem(draft.presets, item.key, yes);
          contents();
        })),
        ...draft.newPresets.map(item => node('div', { class: 'bundle-title' }, p(item.name + ' · ' + presetKey(item)),
          button('Remove', () => {
            draft.newPresets.splice(draft.newPresets.indexOf(item), 1);
            cards = cards.filter(card => card.key !== 'preset:' + presetKey(item));
            contents();
          }))),
        button('Add preset', addPreset)))
    ], application, templates);
  }

  function templates() {
    const options = new Map([['preset:' + source.profile.preset, { name: draft.presetName, description: draft.description }]]);
    for (const item of source.presets) if (draft.presets.includes(item.key)) options.set('preset:' + item.key, item);
    for (const item of draft.newPresets) options.set('preset:' + presetKey(item), item);
    for (const pair of source.pairs) if (draft.pairs.includes(pair.id)) options.set('pair:' + pair.id, pair);
    for (const [key, item] of options) {
      if (!cards.some(card => card.key === key)) cards.push({ key, name: item.name, description: item.description || '',
        included: true, recommended: !cards.length });
    }
    const active = cards.filter(item => options.has(item.key));
    const baseline = active.find(item => item.key === 'preset:' + source.profile.preset);
    if (baseline.name === source.profile.name) baseline.name = draft.presetName;
    if (baseline.description === source.profile.description) baseline.description = draft.description;
    function move(item, by) {
      const other = active[active.indexOf(item) + by];
      const a = cards.indexOf(item), b = cards.indexOf(other);
      [cards[a], cards[b]] = [cards[b], cards[a]];
      templates();
    }
    function card(item, index) {
      const recommendation = node('input', { type: 'radio', name: 'recommended', checked: !!item.recommended,
        onchange: () => { for (const entry of cards) entry.recommended = entry === item; } });
      const order = (text, by) => node('button', { type: 'button', title: text, 'aria-label': text,
        onclick: () => move(item, by) }, by < 0 ? '↑' : '↓');
      return node('section', { class: 'panel stack' }, node('div', { class: 'bundle-title' },
        check(options.get(item.key).name, item.included, yes => { item.included = yes; templates(); }),
        node('div', { class: 'bundle-order' }, index > 0 ? order('Move up', -1) : null,
          index < active.length - 1 ? order('Move down', 1) : null)),
        item.included ? stack(field(item, 'name', 'Template name'),
          label('Description', node('textarea', { rows: 2, maxlength: 320, oninput: e => {
            item.description = e.target.value.replace(/[\r\n]+/g, ' ');
          } }, item.description)),
          node('label', { class: 'check' }, recommendation, 'Recommend this template')) : null);
    }
    show(2, 'Set up recipe templates', 'Choose what people see when they create a recipe. Unchecked items stay available in the library.', [
      ...active.map(card),
      p('Share only trusted build inputs. The ZIP includes host contexts and profile settings, including any selected readiness settings. Check them for secrets first. Studio leaves out connections and build history.', 'hint')
    ], contents, async () => {
      draft.templates = active.filter(item => item.included).map(item => {
        const [type, key] = item.key.split(':');
        return { [type]: key, name: item.name, description: item.description, recommended: !!item.recommended };
      });
      if (!draft.templates.length) throw new Error('Choose at least one recipe template.');
      const result = await api(path + '/prepare', prepareRequest(draft, source));
      if (current()) show(3, 'Your bundle is ready', 'Studio checked the ZIP using the same validation as an import.', [
        describe(result.summary, false),
        panel('Download ZIP', stack(p(result.name + ' · ' + size(result.bytes) + ' · ' + result.files + ' files'),
          primaryLink('Download bundle', '/api' + path + '/download/' + result.id),
          p('Save this file before preparing another bundle or restarting the worker. Import it from Administration → Application in a clean workspace with a matching planner.', 'hint')))
      ], templates, null);
    }, 'Prepare bundle');
  }

  start(workspace);
}
