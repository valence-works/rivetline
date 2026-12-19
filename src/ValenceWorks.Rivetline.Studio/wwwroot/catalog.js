import { capabilityCard, capabilityKey, provides } from './capabilities.js';
import { inspectComposition } from './inspection.js';
import { deriveLink, importPreset, localCard } from './presets.js';

// Presentation for the two pilot entries. Identities, versions and contents come
// from the same pinned declarations and plans that drive the inspectors.
function pilotEntries(snapshot) {
  const { core, scheduling } = snapshot;
  const catalog = JSON.parse(snapshot.catalog);
  const capability = catalog.capabilities.find(c => c.id === scheduling.intent.capabilities[0]);
  const server = core.targets.find(t => t.id === 'server');
  const scheduled = scheduling.targets.find(t => t.id === 'server');
  const added = scheduled.packages.filter(pkg => !server.packages.some(p => p.id === pkg.id));
  const features = scheduled.closure.filter(f => !server.closure.some(b => b.id === f.id));
  return {
    presets: {
      scope: 'core', name: 'Elsa Core', id: core.intent.preset.id,
      description: 'Author and run workflows with JavaScript support. Includes Server and Elsa Studio.',
      version: 'Revision ' + core.intent.preset.revision.slice(0, 8),
      facts: core.targets.map(t => [t.id === 'server' ? 'Server' : 'Elsa Studio',
        t.packages.length + ' packages · ' + t.closure.length + ' features']),
      terms: [core.intent.preset.revision, ...core.targets.flatMap(t =>
        [t.host, ...t.packages.map(p => p.id), ...t.closure.map(f => f.id)])]
    },
    capabilities: {
      scope: 'scheduling', name: capability.title, id: capability.id,
      description: 'Start workflows at recurring intervals or use a Timer activity in a workflow.',
      version: 'Catalog ' + catalog.revision,
      facts: [['Server', '+' + added.length + ' package · +' + features.length + ' features'],
        ['Configuration', 'No new connection required']],
      terms: [catalog.id, ...capability.contributions, ...added.map(p => p.id), ...features.map(f => f.id)]
    },
    platform: server.platform
  };
}

export async function catalogPage(ui, section, title) {
  const { node, p, button, view, api, heading, link, primaryLink, label, task, state } = ui;
  const presets = section === 'presets';
  const page = node('div', { class: 'catalog' });
  view.replaceChildren(heading(title, presets ? 'Choose a starting point for a new recipe.'
    : 'Explore what you can add to an application.', !state.settings.corePilot ? [] : presets
      ? [link('Shared catalogs', '#/catalogs', 'button'), button('Import preset', () => importPreset(ui))]
      : [link('Shared catalogs', '#/catalogs', 'button'), primaryLink('Create capability', '#/capabilities/new')]), page);
  if (!state.settings.corePilot) {
    page.append(node('section', { class: 'panel stack' }, node('h2', {}, 'Set up the Core pilot'),
      p('To browse Elsa Core and Scheduling, stage the Keelchart inputs on the worker. See the Elsa Core pilot in docs/studio.md.'),
      link('Open the recipe editor', '#/recipes/new')));
    return;
  }
  page.append(p('Loading the local catalog…', 'hint'));
  try {
    const [snapshot, locals, sources] = await Promise.all([api('/composition-inspection'),
      api(presets ? '/presets' : '/capabilities'), api('/catalogs').catch(() => [])]);
    const cardsUi = { ...ui, canPublish: sources.some(source => source.canPublish) };
    if (!page.isConnected) return;
    const entries = pilotEntries(snapshot);
    const entry = entries[section];
    const related = presets ? entries.capabilities : entries.presets;
    const inspect = selected => inspectComposition(ui, selected.scope, { snapshot });
    const details = button('Inspect', () => inspect(entry));
    details.setAttribute('aria-haspopup', 'dialog');
    function addToRecipe(local) {
      const choices = state.recipes.filter(r => !r.archived && r.composition?.preset === 'elsa-core' &&
        (local ? !r.composition.capabilities?.some(c => c.id === local.id) : !r.composition.scheduling));
      if (!choices.length) return null;
      return button('Add to existing recipe', () => {
        const field = node('select', {}, choices.map(r => new Option(r.name, r.id)));
        const query = local ? '?capability=' + encodeURIComponent(capabilityKey(local)) : '?add=scheduling';
        task('Add ' + (local?.title ?? 'Scheduling') + ' to a recipe', [label('Elsa Core recipe', field),
          p('You can review the change before saving.', 'hint')],
          'Open recipe', () => { location.hash = '#/recipes/' + field.value + query; });
      });
    }
    const card = node('article', { class: 'catalog-entry panel' },
      node('div', { class: 'catalog-identity' },
        node('span', { class: 'pilot-monogram', 'aria-hidden': 'true' },
          presets ? 'E' : node('i', { class: 'catalog-clock' })),
        node('div', {}, node('h2', {}, link(entry.name, '#/inspect/' + entry.scope, 'catalog-name')),
          node('div', { class: 'hint' }, entry.id)),
        node('span', { class: 'status' }, entries.platform)),
      p(entry.description),
      node('dl', { class: 'catalog-facts' }, [...entry.facts,
        [presets ? 'Optional capability' : 'Works with', button(related.name, () => inspect(related), 'catalog-related')]]
        .map(([term, value]) => node('div', {}, node('dt', {}, term), node('dd', {}, value)))),
      node('div', { class: 'actions' }, primaryLink('Create recipe',
        '#/recipes/new?preset=elsa-core' + (presets ? '' : '&add=scheduling')),
        presets ? null : addToRecipe(), details,
        presets ? link('Derive preset', deriveLink(), 'button') : link('Recreate Scheduling', '#/capabilities/new?from=scheduling', 'button')),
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
        local.definition.parent, index, local.composition.scheduling ? 'scheduling' : '',
        ...(local.composition.capabilities ?? []).flatMap(c => [c.title, capabilityKey(c)]), ...Object.keys(local.composition.features)].join(' ').toLowerCase()
    }) : ({
      card: capabilityCard(cardsUi, local, snapshot, addToRecipe(local)),
      index: [local.title, capabilityKey(local), provides(local), 'Elsa Core', ...local.contributions].join(' ').toLowerCase()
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
