import { app } from './application.js';
import { inspectComposition } from './inspection.js';

const encoded = key => encodeURIComponent(key);
const presetName = entry => entry ? entry.definition.name + ' · ' + entry.definition.version : app.name;
export const deriveLink = key => '#/presets/derive?preset=' + encoded(key ?? app.preset);

export function savePreset(ui, draft, base, presetAction, release) {
  const { node, label, api, task, notice, navigate, p } = ui;
  const name = node('input', { required: true, maxlength: 60, placeholder: 'For example, Order service' });
  const id = node('input', { required: true, maxlength: 64, placeholder: 'order-service' });
  const version = node('input', { required: true, value: '1.0.0', maxlength: 32 });
  const description = node('textarea', { rows: 2, maxlength: 300 });
  const include = node('input', { type: 'checkbox', checked: true });
  let custom = false;
  id.oninput = () => { custom = !!id.value; };
  name.oninput = () => {
    if (!custom) id.value = name.value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  };
  const advanced = (draft.hostMapping?.id !== base?.composition.hostMapping?.id ||
    draft.hostMapping?.version !== base?.composition.hostMapping?.version) || draft.package != null || draft.settingOverride != null || Object.keys(draft.features).length ||
    base?.composition.package != null || base?.composition.settingOverride != null || Object.keys(base?.composition.features ?? {}).length;
  task(presetAction === 'new' ? 'Name your preset' : presetAction ? 'Save derived preset' : 'Save as preset', [
    p('Based on ' + presetName(base) + (draft.includeReference ? ` · Includes built-in ${app.capability}` : '')),
    draft.hostMapping ? p('Host mapping · ' + draft.hostMapping.id + '@' + draft.hostMapping.version, 'hint') : null,
    draft.capabilities?.length ? p('Local capabilities · ' + draft.capabilities.map(c => c.title + ' ' + c.version).join(', '), 'hint') : null,
    label('Preset name', name), node('div', { class: 'fields' }, label('Identifier', id), label('Version', version)),
    label('Description (optional)', description),
    advanced ? node('label', { class: 'check' }, include, 'Include changes to Advanced settings') : null,
    p('Saved versions are fixed. Use another version or derive a preset to make changes.', 'hint')
  ], 'Save preset', async () => {
    const composition = include.checked ? draft : { ...base?.composition, preset: app.preset, includeReference: draft.includeReference, capabilities: draft.capabilities, integrations: draft.integrations, hostPair: draft.hostPair };
    const saved = await api('/presets', { name: name.value.trim(), id: id.value.trim(), version: version.value.trim(),
      description: description.value.trim(), composition });
    const message = 'Saved ' + presetName(saved) + ' in Application presets.';
    if (presetAction) {
      release();
      await navigate('#/presets', message);
    }
    else notice(message + ' Your recipe is unchanged.');
  });
}

export function importPreset(ui) {
  const { node, label, p, api, task, navigate } = ui;
  const file = node('input', { type: 'file', required: true, accept: '.json,application/json' });
  const preview = p('Choose a preset JSON file. Base versions and referenced local capabilities and host mappings will be imported with it.', 'hint');
  async function read() {
    const selected = file.files[0];
    if (!selected || selected.size > 2 * 1024 * 1024) throw new Error('Choose a preset file up to 2 MiB.');
    const bundle = JSON.parse(await selected.text());
    if (bundle?.schema !== 'rivetline/local-preset-1' || !Array.isArray(bundle.presets) || !bundle.presets.length)
      throw new Error('Choose an exported local preset.');
    return bundle;
  }
  file.onchange = async () => {
    try {
      const bundle = await read();
      preview.textContent = [app.name, ...bundle.presets.map(p => p.name + ' ' + p.version)].join(' → ');
    } catch (error) { preview.textContent = error.message; }
  };
  task('Import preset', [label('Preset file', file), preview], 'Import', async () => {
    const imported = await api('/presets/import', await read());
    await navigate('#/presets', presetName(imported) + ' is available in Application presets.');
  });
}

export function localCard(ui, entry) {
  const { node, p, link, primaryLink, button } = ui;
  const { definition: info, key, composition } = entry;
  const parent = info.parent ?? app.name;
  const inspect = button('Inspect', () => inspectComposition(ui, 'local', { local: entry }));
  inspect.setAttribute('aria-haspopup', 'dialog');
  return node('article', { class: 'catalog-entry panel' },
    node('div', { class: 'catalog-identity' }, node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' },
      info.name.slice(0, 1).toUpperCase()),
      node('div', {}, node('h2', {}, link(info.name, '#/inspect/local?key=' + encoded(key), 'catalog-name')),
        p(key, 'hint')), node('span', { class: 'status' }, 'Local')),
    info.description ? p(info.description) : null,
    p('Based on ' + parent + (composition.includeReference ? ` · Includes built-in ${app.capability}` : '') +
      (composition.package != null || composition.settingOverride != null || Object.keys(composition.features).length
        ? ' · Advanced settings' : ''), 'hint'),
    composition.hostPair ? p('Host pair · ' + composition.hostPair, 'hint') : null,
    composition.hostMapping ? p('Host mapping · ' + composition.hostMapping.id + '@' + composition.hostMapping.version, 'hint') : null,
    composition.capabilities?.length ? p(composition.capabilities.map(c => c.title + ' ' + c.version).join(' · '), 'hint') : null,
    node('div', { class: 'actions' }, primaryLink('Create recipe', '#/recipes/new?preset=' + encoded(key)),
      inspect, ui.state.settings.templates.canAdd ? link('Use as recipe template', '#/templates?add=' + encoded('preset:' + key), 'button') : null,
      ui.canPublish ? link('Publish', '#/catalogs/publish?kind=preset&key=' + encoded(key), 'button') : null,
      link('Derive preset', deriveLink(key), 'button'), link('Export', ui.apiUrl('/presets/' + encoded(key) + '/export'), 'button')));
}
