import { app, targetName, primary } from './application.js';
import { capabilityCard, capabilityKey, provides } from './capabilities.js';
import { inspectComposition } from './inspection.js';
import { deriveLink, importPreset, localCard } from './presets.js';

// Presentation for the two pilot entries. Identities, versions and contents come
// from the same pinned declarations and plans that drive the inspectors.
export function pilotEntries(snapshot) {
  const { baseline, reference } = snapshot;
  const catalog = JSON.parse(snapshot.catalog);
  const capability = catalog.capabilities.find(c => c.id === reference.intent.capabilities[0]);
  const target = primary(baseline);
  const selectedPlan = primary(reference);
  const added = selectedPlan.packages.filter(pkg => !target.packages.some(p => p.id === pkg.id));
  const features = selectedPlan.closure.filter(f => !target.closure.some(b => b.id === f.id));
  return {
    presets: {
      scope: app.baseline, name: app.name, id: baseline.intent.preset.id,
      description: app.description,
      version: 'Revision ' + baseline.intent.preset.revision.slice(0, 8),
      facts: baseline.targets.map(t => [targetName(t.id),
        t.packages.length + ' packages · ' + t.closure.length + ' features']),
      terms: [baseline.intent.preset.revision, ...baseline.targets.flatMap(t =>
        [t.host, ...t.packages.map(p => p.id), ...t.closure.map(f => f.id)])]
    },
    capabilities: {
      scope: app.reference, name: capability.title, id: capability.id,
      description: app.descriptionOfCapability,
      version: 'Catalog ' + catalog.revision,
      facts: [[targetName(app.primary), '+' + added.length + ' package' + (added.length === 1 ? '' : 's') + ' · +' + features.length + ' feature' + (features.length === 1 ? '' : 's')],
        ['Configuration', app.configuration]],
      terms: [catalog.id, ...capability.contributions, ...added.map(p => p.id), ...features.map(f => f.id)]
    },
    platform: target.platform
  };
}

export async function catalogPage(ui, section, title) {
  const { node, p, button, view, api, heading, link, primaryLink, label, task, state } = ui;
  const presets = section === 'presets';
  const page = node('div', { class: 'catalog' });
  view.replaceChildren(heading(title, presets ? 'Choose a starting point for a new recipe.'
    : 'Explore what you can add to an application.', !app ? [] : presets
      ? [state.settings.applicationLibrary ? null : link('Shared catalogs', '#/catalogs', 'button'), button('Import preset', () => importPreset(ui)),
         primaryLink('Create preset', '#/presets/new')]
      : [state.settings.applicationLibrary ? null : link('Shared catalogs', '#/catalogs', 'button'), link('Explore features', '#/explore/features', 'button'),
         link('Create capability', '#/capabilities/new', 'button'), link('Suggest contributions', '#/explore/features?suggest=true', 'button'),
         primaryLink('Suggest capabilities', '#/explore/features?suggest=capabilities')]), page);
  if (!app) {
    page.append(node('section', { class: 'panel stack' }, node('h2', {}, 'No application profile'),
      state.settings.applicationBundles ? primaryLink('Import application', '#/applications')
        : p('Mount a Keelchart application profile on the worker to enable the catalog.'),
      link('Open the recipe editor', '#/recipes/new')));
    return;
  }
  page.append(p('Loading the local catalog…', 'hint'));
  try {
    const [snapshot, locals, sources] = await Promise.all([api('/composition-inspection'),
      api(presets ? '/presets' : '/capabilities'), state.settings.applicationLibrary ? [] : api('/catalogs').catch(() => [])]);
    const cardsUi = { ...ui, canPublish: sources.some(source => source.canPublish) };
    if (!page.isConnected) return;
    const entries = pilotEntries(snapshot);
    const entry = entries[section];
    const related = presets ? entries.capabilities : entries.presets;
    const inspect = selected => inspectComposition(ui, selected.scope, { snapshot });
    const details = button('Inspect', () => inspect(entry));
    details.setAttribute('aria-haspopup', 'dialog');
    function addToRecipe(local) {
      const choices = state.recipes.filter(r => !r.archived && r.composition?.preset === app.preset &&
        (local ? !r.composition.capabilities?.some(c => c.id === local.id) : !r.composition.includeReference));
      if (!choices.length) return null;
      return button('Add to existing recipe', () => {
        const field = node('select', {}, choices.map(r => new Option(r.name, r.id)));
        const query = local ? '?capability=' + encodeURIComponent(capabilityKey(local)) : '?add=' + app.reference;
        task('Add ' + (local?.title ?? app.capability) + ' to a recipe', [label(`${app.name} recipe`, field),
          p('You can review the change before saving.', 'hint')],
          'Open recipe', () => { location.hash = '#/recipes/' + field.value + query; });
      });
    }
    const card = node('article', { class: 'catalog-entry panel' },
      node('div', { class: 'catalog-identity' },
        node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' },
          entry.name.slice(0, 1).toUpperCase()),
        node('div', {}, node('h2', {}, link(entry.name, '#/inspect/' + entry.scope, 'catalog-name')),
          node('div', { class: 'hint' }, entry.id)),
        node('span', { class: 'status' }, entries.platform)),
      p(entry.description),
      node('dl', { class: 'catalog-facts' }, [...entry.facts,
        [presets ? 'Optional capability' : 'Works with', button(related.name, () => inspect(related), 'catalog-related')]]
        .map(([term, value]) => node('div', {}, node('dt', {}, term), node('dd', {}, value)))),
      node('div', { class: 'actions' }, primaryLink('Create recipe',
        '#/recipes/new?preset=' + encodeURIComponent(app.preset) + (presets ? '' : '&add=' + app.reference)),
        presets ? null : addToRecipe(), details,
        presets && state.settings.templates.canAdd ? link('Use as recipe template', '#/templates?add=' + encodeURIComponent('preset:' + app.preset), 'button') : null,
        presets ? link('Derive preset', deriveLink(), 'button') : link(`Recreate ${app.capability}`, '#/capabilities/new?from=' + app.reference, 'button')),
      node('small', { class: 'hint' }, 'Local pilot · ' + entry.version));
    const prompt = 'Search ' + title.toLowerCase();
    const search = node('input', { type: 'search', placeholder: prompt, 'aria-label': prompt });
    const empty = node('div', { class: 'empty', hidden: true, role: 'status' },
      p('No matching ' + title.toLowerCase() + '.'), button('Clear search', () => {
        search.value = '';
        filter();
        search.focus();
      }, 'text-action'));
    const index = [entry.name, entry.id, entry.version, entry.description, related.name, entries.platform,
      ...entry.terms].join(' ').toLowerCase();
    const cards = [{ card, index }, ...locals.map(local => presets ? ({
      card: localCard(cardsUi, local), index: [local.key, local.definition.name, local.definition.description,
        local.definition.parent, index, local.composition.includeReference ? app.capability : '',
        ...(local.composition.capabilities ?? []).flatMap(c => [c.title, capabilityKey(c)]), ...Object.keys(local.composition.features)].join(' ').toLowerCase()
    }) : ({
      card: capabilityCard(cardsUi, local, snapshot, addToRecipe(local)),
      index: [local.title, capabilityKey(local), provides(local), app.name, ...local.contributions].join(' ').toLowerCase()
    }))];
    function filter() {
      const query = search.value.trim().toLowerCase();
      for (const item of cards) item.card.hidden = !item.index.includes(query);
      empty.hidden = cards.some(item => !item.card.hidden);
    }
    search.oninput = filter;
    page.replaceChildren(search, ...cards.map(item => item.card), empty);
  } catch (error) {
    page.replaceChildren(p(error.message, 'form-error'), button('Try again', () => catalogPage(ui, section, title)));
  }
}
