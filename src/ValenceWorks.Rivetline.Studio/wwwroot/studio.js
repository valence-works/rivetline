import { beginRoute, recipeTiming } from './recipe-timing.js';
import { canLeave, confirmDeparture, protectChanges } from './unsaved.js';
import { dependencyReport } from './dependency-report.js';
import { compareBuilds } from './comparison.js';
import { replayPanel, receiptDetails, elapsed } from './build-delivery.js';
import { hostDefinitions } from './host-definitions.js';
import { applicationBundles } from './application-bundles.js';
import { buildOutput, buildPhase } from './build-output.js';
import { templatesPage, previewTemplates } from './templates.js';
import { firstRecipe, startingPoints, journey, recipeActions, historyPanel } from './journey.js';
import { chooseFolder } from './mounted-folders.js';
import { explorePage } from './explore.js';
import { app, targetName, useApplication, foundationFor } from './application.js';
import { registryPage, buildControl, choosePush, pushPanel, publishing } from './registries.js';
import { contributionsPage } from './contributions.js';
import { hostMappings } from './mappings.js';
import { capabilityEditor, capabilityKey } from './capabilities.js';
import { upgradeRecipe } from './recipe-upgrades.js';
import { compositionEditor, selectedCapabilities } from './composition.js';
import { inspectComposition } from './inspection.js';
import { sharedCatalogs } from './shared-catalogs.js';
import { catalogPage } from './catalog.js';
import { hostPairsPage } from './host-pairs.js';
import { repositoriesPage } from './repositories.js';

const element = id => document.getElementById(id);
const view = element('view');
const zero = '00000000-0000-0000-0000-000000000000';
const sections = { hosts: 'Host definitions', applications: 'Application', templates: 'Recipe templates', explore: 'Explore', registries: 'Container registries', catalogs: 'Shared catalogs', recipes: 'Recipes', presets: 'Application presets', capabilities: 'Capabilities', contributions: 'Contributions', mappings: 'Host mappings',
  repositories: 'Git repositories', pairs: 'Host pairs', bases: 'Base images', sources: 'Package sources', builds: 'Builds', backups: 'Backups', trash: 'Trash' };
const validating = build => ['Queued', 'Running'].includes(build.runtimeValidation?.status);
const activeBuild = build => ['Queued', 'Running'].includes(build.status) || validating(build) || publishing(build);
const state = { settings: null, recipes: [], bases: [], sources: [], builds: [] };
let pageChange = 0;
let refreshTimer;
let submitTask;
let apiRoot;
let cloudWorkspace;
let workspaceSummary = false;
let opening;
const nuget = 'https://api.nuget.org/v3/index.json';
const applicationSections = ['presets', 'capabilities', 'mappings', 'contributions'];
const cloudSections = new Set(['applications', 'hosts', ...applicationSections, 'inspect', 'repositories', 'registries', 'templates', 'explore', 'recipes', 'builds', 'bases', 'sources', 'backups', 'trash']);
let listState = { query: '', selected: new Set() };

function node(tag, attributes = {}, ...children) {
  const part = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes)) {
    if (name.startsWith('on')) part.addEventListener(name.slice(2), value);
    else if (typeof value === 'boolean') part.toggleAttribute(name, value);
    else if (value !== undefined && value !== null) part.setAttribute(name, value);
  }
  part.append(...children.flat().filter(child => child !== null && child !== undefined));
  return part;
}

const p = (text, className = '') => node('p', { class: className }, text);
const label = (title, input, hint) => node('label', { class: 'field' }, title, input, hint ? node('span', { class: 'hint' }, hint) : null);
const link = (text, href, className = 'entity') => node('a', { href, class: className }, text);
const button = (text, onclick, className = '') => node('button', { type: 'button', onclick, class: className }, text);
const primaryLink = (text, href) => link(text, href, 'button primary');
const status = text => node('span', { class: 'status ' + text.toLowerCase() }, text);
const isVisible = entry => !entry.archived;
const directions = (section, id) => '#/' + section + (id ? '/' + id : '');
const baseById = id => state.bases.find(base => base.id === (id ?? zero));
const sourceById = id => id === zero ? state.settings.sampleSource : state.sources.find(source => source.id === id);
const formatTime = value => new Date(value).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' });
const shortReference = value => value.split('@')[0];
const latestBuild = id => state.builds.find(build => !build.archived && build.edition.id === id);
const sourceType = source => source.builtIn ? 'Built-in sample'
  : source.kind === 'Folder' ? 'Mounted folder'
  : source.kind === 'NuGet' ? 'NuGet v' + source.protocol + (source.authenticated ? ' · Authenticated' : ' · Anonymous')
  : 'Uploaded archives';

function apiUrl(path) {
  const key = cloudWorkspace && new URLSearchParams(location.search).get('application');
  return apiRoot + path + (key ? (path.includes('?') ? '&' : '?') + 'application=' + encodeURIComponent(key) : '');
}

function openApplication(key, route = '#/recipes') {
  return '?workspace=' + cloudWorkspace.id + '&application=' + encodeURIComponent(key) + route;
}

async function api(path, body, signal) {
  const post = body !== undefined;
  const response = await fetch(apiUrl(path), post ? {
    method: 'POST',
    signal,
    headers: {
      'X-Rivetline-Studio': '1',
      ...(body instanceof FormData ? {} : { 'Content-Type': body instanceof Blob ? 'application/octet-stream' : 'application/json' })
    },
    body: body instanceof Blob || body instanceof FormData ? body : JSON.stringify(body)
  } : { signal });
  if (!response.ok) {
    const error = await response.json().catch(() => ({}));
    throw Object.assign(new Error(error.error || 'Studio could not complete this request.'), { status: response.status, canSearch: error.canSearch });
  }
  return response.json();
}

function notice(text = '', error = false) {
  element('notice').textContent = text;
  element('notice').classList.toggle('error', error);
}

function showError(error) {
  notice(error.message, true);
}

function connection(ready) {
  element('connection-dot').classList.toggle('ready', ready);
  element('connection').textContent = ready ? (cloudWorkspace ? 'Cloud workspace connected' : 'Local worker connected') : (cloudWorkspace ? 'Workspace unavailable' : 'Worker unavailable');
}

function heading(title, description, actions = []) {
  return node('div', { class: 'page-title' },
    node('div', {}, node('h1', {}, title), description ? p(description) : null),
    node('div', { class: 'actions' }, actions)
  );
}

function breadcrumbs(section, detail) {
  const main = link(sections[section], directions(section), '');
  const list = detail ? [main, node('span', { 'aria-hidden': 'true' }, '/'), node('span', { 'aria-current': 'page' }, detail)]
    : [node('span', { 'aria-current': 'page' }, sections[section])];
  element('breadcrumbs').replaceChildren(...list);
  for (const item of element('navigation').querySelectorAll('a')) {
    if (item.dataset.section === section) {
      item.setAttribute('aria-current', 'page');
      const group = item.closest('details');
      if (group) group.open = true;
    }
    else item.removeAttribute('aria-current');
  }
}

function panel(title, ...children) {
  return node('section', { class: 'panel' }, node('h2', {}, title), children);
}

function definitions(rows, className = '') {
  return node('dl', { class: className }, rows.flatMap(([term, value]) => [node('dt', {}, term), node('dd', {}, value)]));
}

function table(headers, rows, searchLabel, section) {
  const saved = section ? listState : { query: '', selected: new Set() };
  if (!rows.length) {
    saved.selected.clear();
    saved.query = '';
    if (section === 'builds') return panel('No builds yet', p('Open a saved recipe and choose Review build. You can download the images before deciding whether to publish.'));
    if (section === 'sources') return panel('No package sources yet', p('Connect a NuGet feed or add a source for your package archives.'));
    if (section === 'bases') return panel('No base images yet', p('Register a pinned image or restore a base from Trash.'));
  }
  const restoringTrash = section === 'trash';
  const search = node('input', { type: 'search', placeholder: searchLabel, 'aria-label': searchLabel, value: saved.query });
  const body = node('tbody');
  const entries = new Set(rows.map(row => row.id));
  for (const id of saved.selected) {
    if (!entries.has(id)) saved.selected.delete(id);
  }
  const selectShown = section ? node('input', { type: 'checkbox', 'aria-label': 'Select all matching items' }) : null;
  const count = node('span', { class: 'hint', role: 'status' });
  const clear = button('Clear selection', () => {
    saved.selected.clear();
    for (const checkbox of boxes.values()) checkbox.checked = false;
    updateSelection();
    search.focus();
  });
  const action = button(restoringTrash ? 'Restore selected' : 'Move to Trash', async () => {
    const chosen = rows.filter(row => saved.selected.has(row.id));
    if (!restoringTrash) {
      bulkTrashTask(section, chosen, saved);
      return;
    }
    restoring = true;
    updateSelection();
    try {
      await restoreSelected(chosen, saved);
    } catch (error) {
      if (listState === saved) showError(error);
    } finally {
      restoring = false;
      updateSelection();
    }
  });
  const purge = restoringTrash && state.settings.permanentTrash
    ? button('Delete permanently', event => showTrashDeletion(event.currentTarget, false, rows.filter(row => saved.selected.has(row.id))))
    : null;
  const compare = section === 'builds' ? link('Compare selected', '#/builds', 'button') : null;
  const actions = node('div', { class: 'actions selection-actions' }, count, clear, compare, action, purge);
  const boxes = new Map();
  let visible = [];
  let restoring = false;

  function updateSelection() {
    if (!section) return;
    const shown = visible.filter(row => saved.selected.has(row.id)).length;
    const hidden = saved.selected.size - shown;
    selectShown.disabled = visible.length === 0;
    selectShown.checked = shown > 0 && shown === visible.length;
    selectShown.indeterminate = shown > 0 && shown < visible.length;
    count.textContent = saved.selected.size + ' selected' + (hidden ? ' · ' + hidden + ' hidden by search' : '');
    if (compare) {
      compare.hidden = true;
      if (saved.selected.size === 2) {
        const [earlier, later] = rows.filter(row => saved.selected.has(row.id)).map(row => row.build)
          .sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt));
        if (earlier.edition.id === later.edition.id && [earlier, later].every(b => b.status === 'Verified' && b.receipt)) {
          compare.href = directions('builds', later.id) + '?compare=' + encodeURIComponent(earlier.id);
          compare.hidden = false;
        } else count.textContent += ' · Compare two verified builds of one recipe';
      }
    }
    actions.hidden = clear.hidden = saved.selected.size === 0;
    action.disabled = clear.hidden || restoring;
    if (purge) purge.disabled = action.disabled;
    if (restoringTrash) action.textContent = restoring ? 'Restoring…' : 'Restore selected';
  }

  selectShown?.addEventListener('change', () => {
    for (const [id, checkbox] of boxes) {
      checkbox.checked = selectShown.checked;
      if (checkbox.checked) saved.selected.add(id);
      else saved.selected.delete(id);
    }
    updateSelection();
  });

  function update() {
    saved.query = search.value;
    const query = saved.query.toLowerCase().trim();
    visible = rows.filter(row => row.search.toLowerCase().includes(query));
    boxes.clear();
    body.replaceChildren(...(visible.length
      ? visible.map(row => {
        const cells = row.columns.map((value, i) => node('td', {},
          section === 'recipes' && i > 0 ? node('span', { class: 'recipe-field', 'aria-hidden': 'true' }, headers[i]) : null, value));
        if (section) {
          const checkbox = node('input', { type: 'checkbox', 'aria-label': 'Select ' + row.name, checked: saved.selected.has(row.id) });
          checkbox.addEventListener('change', () => {
            if (checkbox.checked) saved.selected.add(row.id);
            else saved.selected.delete(row.id);
            updateSelection();
          });
          boxes.set(row.id, checkbox);
          cells.unshift(node('td', { class: 'selection-cell' }, checkbox));
        }
        return node('tr', {}, cells);
      })
      : [node('tr', {}, node('td', { colspan: headers.length + (section ? 1 : 0), class: 'table-empty' }, 'No matching results. ',
        button('Clear search', () => { search.value = ''; update(); search.focus(); }, 'text-action')))]));
    updateSelection();
  }

  search.addEventListener('input', update);
  update();
  return node('section', { class: 'table-panel' },
    node('div', { class: 'toolbar' }, search, section ? actions : null),
    node('div', { class: 'table-scroll' }, node('table', { class: section ? 'selectable-table' : '', 'data-list': section },
      node('thead', {}, node('tr', {}, section ? node('th', { scope: 'col', class: 'selection-cell' }, selectShown) : null,
        headers.map(title => node('th', { scope: 'col' }, title)))), body
    ))
  );
}

function task(title, contents, action, callback) {
  element('dialog-title').textContent = title;
  element('dialog-body').replaceChildren(node('div', { class: 'stack' }, contents));
  element('dialog-error').textContent = '';
  element('dialog-submit').textContent = action;
  element('dialog-submit').hidden = false;
  element('dialog-submit').disabled = false;
  element('dialog-submit').classList.remove('danger');
  submitTask = callback;
  element('task-dialog').showModal();
}

element('close-dialog').addEventListener('click', () => element('task-dialog').close());
element('task-dialog').addEventListener('close', () => {
  if (element('task-dialog').open) return;
  element('dialog-body').replaceChildren();
  submitTask = null;
});
element('task-form').addEventListener('submit', async event => {
  event.preventDefault();
  const submit = element('dialog-submit');
  submit.disabled = true;
  element('dialog-error').textContent = '';
  try {
    const close = await submitTask();
    if (close === false) return;
    element('task-dialog').close();
  } catch (error) {
    element('dialog-error').textContent = error.message;
  } finally {
    submit.disabled = false;
  }
});

async function navigate(hash, message, error = false) {
  if (location.hash === hash) {
    await route();
    if (message) notice(message, error);
  } else {
    if (message) window.addEventListener('hashchange', () => notice(message, error), { once: true });
    location.hash = hash;
  }
}

const registryUi = { state, api, apiUrl, openApplication, button, heading, label, navigate, node, p, panel, showError, status, task, view };

async function startBuild(recipe, push) {
  const query = recipe.composition?.approval ? '?approval=' + encodeURIComponent(recipe.composition.approval) : '';
  const job = await api('/editions/' + recipe.id + (push ? '/build-and-push' : '/builds') + query, push ?? {});
  await navigate(directions('builds', job.id));
}

function recipeImages(recipe) {
  return [recipe, ...(recipe.additionalImages ?? [])];
}

function recipePlatforms(recipe) {
  return [...new Set(recipeImages(recipe).map(image => image.platform))].join(', ');
}

function recipesPage() {
  const hello = state.recipes.find(recipe => recipe.name.toLowerCase() === 'hello');
  const sample = hello ? link('Open Hello', directions('recipes', hello.id), 'button')
    : link('Customize Hello', '#/recipes/new?preset=hello', 'button');
  const sampleAvailable = hello ? !hello.archived : state.bases.some(b => b.id === zero && !b.archived) && !sourceById(zero)?.archived;
  const actions = [state.recipes.some(isVisible) && state.settings.templates.hello && sampleAvailable ? sample : null, primaryLink('Create recipe', directions('recipes', 'new'))];
  const rows = state.recipes.filter(isVisible).map(recipe => {
    const base = recipe.composition ? { name: (recipe.composition.localPreset ?? (recipe.composition.preset === app?.preset ? app.name : recipe.composition.preset)) +
      (recipe.composition.includeReference && app?.preset === recipe.composition.preset ? ' + ' + app.capability : '') +
      (recipe.composition.capabilities ?? []).map(c => ' + ' + c.title).join('') } : baseById(recipe.baseId);
    const images = recipeImages(recipe);
    const platforms = recipePlatforms(recipe);
    const description = images.length > 1 ? images.length + ' images · ' +
      images.map(image => image.imageName ?? image.name).join(', ') : base?.name ?? 'Unknown base';
    const build = latestBuild(recipe.id);
    const target = recipe.composition && state.settings.recipeUpgrades?.[0];
    const upgrade = target ? 'Upgrade available · v' + target.version : '';
    return {
      id: recipe.id, name: recipe.name,
      search: [recipe.name, recipe.isDraft ? 'Draft' : '', upgrade, description, platforms, ...images.map(i => baseById(i.baseId)?.name)].join(' '),
      columns: [
        node('div', { class: 'pills' }, link(recipe.name, directions('recipes', recipe.id)), recipe.isDraft ? status('Draft') : null,
          upgrade ? node('a', { class: 'entity status recipe-upgrade', href: directions('recipes', recipe.id) + '?upgrade',
            'aria-label': upgrade + ' for ' + recipe.name, title: 'Compare versions before saving a copy' }, upgrade) : null),
        description,
        platforms,
        build ? link(build.status, directions('builds', build.id), 'status ' + build.status.toLowerCase()) : 'No builds'
      ]
    };
  });
  view.replaceChildren(heading('Recipes', 'Create image recipes, choose their inputs, and start repeatable builds.', actions),
    rows.length ? table(['Recipe', 'Images', 'Platform', 'Last build'], rows, 'Search recipes', 'recipes')
      : firstRecipe({ node, link, p, state }, state.settings.templates.hello && sampleAvailable));
}

function duplicate(recipe) {
  const name = node('input', { required: true, maxlength: 60, value: (recipe.name + ' copy').slice(0, 60) });
  task('Create a variant', [
    p('Start from the same base image, packages, and shell settings. You can change them in the new recipe.', 'hint'),
    label('New recipe name', name)
  ], 'Create variant', async () => {
    const copy = await api('/editions/' + recipe.id + '/duplicate', { name: name.value });
    await navigate(directions('recipes', copy.id));
  });
}

const trashTypes = {
  hosts: ['host definition', '/host-definitions', 'Installed applications and exported bundles keep their own copies. You can restore the definition from Trash.'],
  recipes: ['recipe', '/editions', 'Build history stays available. Restore deleted recipes to edit them or start a new build.'],
  bases: ['base image', '/bases', 'Existing recipes keep access to their pinned base images. Restore deleted base images to use them in new recipes.'],
  sources: ['package source', '/package-sources', 'Existing recipes retain their saved inputs. Restore any trusted sources or update the source rules before resolving dependencies again.'],
  builds: ['build', '/builds', 'Running builds can finish. Restore deleted builds to download their artifacts.'],
  packages: ['package version', '/package-sources', 'Existing recipes that use this version keep its archive. Fresh dependency resolution and package selection skip it.']
};

function confirmTrash() {
  element('dialog-submit').classList.add('danger');
  element('close-dialog').focus();
}

function bulkTrashTask(section, rows, saved) {
  const [type, endpoint, effect] = trashTypes[section];
  const plural = type + 's';
  const count = rows.length + ' ' + (rows.length === 1 ? type : plural);
  task('Move ' + count + ' to Trash?', [
    node('ul', { class: 'trash-confirmation-list' }, rows.map(row => node('li', {}, row.name))),
    p(effect, 'hint')
  ], 'Move to Trash', async () => {
    const result = await api(endpoint + '/trash', { ids: rows.map(row => row.id) });
    for (const id of result.moved) saved.selected.delete(id);
    const skipped = rows.filter(row => result.notMoved.includes(row.id));
    if (listState !== saved) return;
    await route();
    const moved = result.moved.length;
    const message = 'Moved ' + moved + ' ' + (moved === 1 ? type : plural) + ' to Trash.';
    notice(skipped.length ? message + ' Could not move ' + skipped.map(row => row.name).join(', ') + '.' : message, Boolean(skipped.length));
  });
  confirmTrash();
}

function trashItemKey(item) {
  return JSON.stringify([item.kind, item.id, item.package?.id, item.package?.version]);
}

async function restoreSelected(rows, saved) {
  const result = await api('/trash/restore', { items: rows.map(row => row.item) });
  const restored = new Set(result.restored.map(trashItemKey));
  const skipped = rows.filter(row => !restored.has(row.id));
  for (const id of restored) saved.selected.delete(id);
  if (listState !== saved) return;
  await route();
  if (listState !== saved) return;
  const message = 'Restored ' + restored.size + (restored.size === 1 ? ' item.' : ' items.');
  notice(skipped.length ? message + ' Could not restore ' + skipped.map(row => row.name).join(', ') + '.' : message, Boolean(skipped.length));
  view.querySelector('input[type="search"]')?.focus();
}

async function showTrashDeletion(control, all, rows = []) {
  const saved = listState;
  control.disabled = true;
  const request = { all, items: rows.map(row => row.item) };
  try {
    const preview = await api('/trash/delete-preview', request);
    if (listState !== saved || element('task-dialog').open) return;
    const ready = preview.entries.filter(entry => !entry.blockedBy);
    const blocked = preview.entries.filter(entry => entry.blockedBy);
    const types = { HostDefinition: 'Host definition', Recipe: 'Recipe', BaseImage: 'Base image', PackageSource: 'Package source', Build: 'Build', PackageVersion: 'Package version' };
    const itemList = entries => node('ul', { class: 'purge-list' }, entries.map(entry => node('li', {},
      node('div', {}, entry.name, node('small', { class: 'hint' }, ' · ' + types[entry.item.kind])),
      entry.blockedBy ? p(entry.blockedBy, 'hint') : node('ul', { class: 'hint' }, entry.details.map(detail => node('li', {}, detail))))));
    task(all ? 'Empty Trash' : 'Permanently delete selected items?', [
      p(all ? 'This checks every item in Trash, including items hidden by search.' : 'Review the selected items and what will be removed.'),
      ready.length ? p('Items listed for deletion cannot be restored from Trash.', 'hint') : p('There are no items ready for permanent deletion.', 'hint'),
      blocked.length ? p(blocked.length + (blocked.length === 1 ? ' item will stay in Trash.' : ' items will stay in Trash.'), 'hint') : null,
      node('div', { class: 'purge-preview stack', tabindex: 0, 'aria-label': 'Permanent deletion preview' },
        ready.length ? node('section', {}, node('h3', {}, 'Will be deleted (' + ready.length + ')'), itemList(ready)) : null,
        blocked.length ? node('section', {}, node('h3', {}, 'Will stay in Trash (' + blocked.length + ')'), itemList(blocked)) : null)
    ], 'Delete ' + ready.length + (ready.length === 1 ? ' item' : ' items') + ' permanently', async () => {
      const dialog = element('task-dialog');
      const cancel = element('close-dialog');
      const submit = element('dialog-submit');
      const label = submit.textContent;
      const preventCancel = event => event.preventDefault();
      cancel.disabled = true;
      submit.textContent = 'Deleting…';
      dialog.addEventListener('cancel', preventCancel);
      let result;
      try {
        result = await api('/trash/delete', { ...request, fingerprint: preview.fingerprint });
      } finally {
        dialog.removeEventListener('cancel', preventCancel);
        cancel.disabled = false;
        submit.textContent = label;
      }
      for (const item of result.deleted) saved.selected.delete(trashItemKey(item));
      if (listState !== saved) return;
      await route();
      if (listState !== saved) return;
      const count = result.deleted.length;
      const message = 'Permanently deleted ' + count + (count === 1 ? ' item.' : ' items.');
      notice(result.cleanupPending ? message + ' Studio will retry clearing its local storage.' : message, result.cleanupPending);
    });
    element('dialog-submit').hidden = ready.length === 0;
    confirmTrash();
  } catch (error) {
    if (listState === saved) showError(error);
  } finally {
    control.disabled = !all && !saved.selected.size;
  }
}

function archiveTask(section, id, name, isArchived, packageVersion) {
  const [type, endpoint, effect] = trashTypes[section];
  const action = isArchived ? 'Restore' : 'Move to Trash';
  task(isArchived ? 'Restore ' + type : 'Delete ' + type, [
    p((isArchived ? 'Restore “' + name + '”?' : 'Move “' + name + '” to Trash?')),
    isArchived ? null : p(effect, 'hint')
  ], action, async () => {
    const path = endpoint + '/' + id + (packageVersion ? '/packages' : '') + '/archive';
    await api(path, { archived: !isArchived, ...(packageVersion ? { package: packageVersion } : {}) });
    await navigate(isArchived || section === 'packages' ? location.hash : directions(section));
    notice(isArchived ? 'Restored ' + name + '.' : 'Moved ' + name + ' to Trash.');
  });
  if (!isArchived) confirmTrash();
}

function trashPage(hosts) {
  const rows = [];
  const kinds = { hosts: 'HostDefinition', recipes: 'Recipe', bases: 'BaseImage', sources: 'PackageSource', builds: 'Build', packages: 'PackageVersion' };
  function add(section, id, name, detail, packageVersion) {
    const type = trashTypes[section][0];
    const item = { kind: kinds[section], id, package: packageVersion };
    rows.push({
      id: trashItemKey(item), item, name: name + (detail ? ' · ' + detail : ''),
      search: [name, type, detail].join(' '),
      columns: [
        [packageVersion ? name : link(name, directions(section, id)), detail ? node('small', {}, detail) : null],
        type.charAt(0).toUpperCase() + type.slice(1),
        node('button', { type: 'button', 'aria-label': 'Restore ' + name + (detail ? ' · ' + detail : ''),
          onclick: () => archiveTask(section, id, name, true, packageVersion) }, 'Restore')
      ]
    });
  }
  for (const item of hosts.filter(h => h.archived)) add('hosts', item.id, item.name, item.platform);
  for (const recipe of state.recipes.filter(item => item.archived)) add('recipes', recipe.id, recipe.name);
  for (const base of state.bases.filter(item => item.archived)) add('bases', base.id, base.name);
  for (const source of state.sources) {
    if (source.archived) add('sources', source.id, source.name);
    for (const item of source.deletedPackages ?? [])
      add('packages', source.id, item.id + ' ' + item.version, source.name, item);
  }
  for (const build of state.builds.filter(item => item.archived))
    add('builds', build.id, build.edition.name, formatTime(build.createdAt));
  const contents = rows.length ? table(['Item', 'Type', ''], rows, 'Search Trash', 'trash')
    : node('section', { class: 'empty' }, node('h2', {}, 'Trash is empty'));
  contents.classList.add('trash-items');
  const empty = rows.length && state.settings.permanentTrash
    ? button('Empty Trash', event => showTrashDeletion(event.currentTarget, true))
    : null;
  view.replaceChildren(heading('Trash', 'Restore items to make them available in Studio again.', [empty]), contents);
}

function browsePackages(source, selection = null, onSelectionChange = () => {}, inspect = null, selectionAction = null) {
  if (cloudWorkspace && source.kind === 'Folder')
    return p('This source uses a folder on a self-hosted worker. Upload the packages or connect a NuGet feed instead.', 'hint');
  const manage = !inspect && !selection && source.kind === 'Offline' && !source.builtIn && !source.archived;
  const query = node('input', { type: 'search', maxlength: 100, 'aria-label': 'Search packages', placeholder: 'Search packages, e.g. Company.*' });
  const prerelease = node('input', { type: 'checkbox', checked: source.builtIn ||
    [...(selection?.values() ?? [])].some(item => item.version.includes('-')) });
  const matches = node('tbody');
  const message = node('p', { class: 'hint', role: 'status' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const pageLabel = node('span', { class: 'hint', 'aria-live': 'polite' });
  const versionPanel = node('div', { class: 'catalog-versions stack', hidden: true });
  const selectionList = node('div', { class: 'stack' });
  const selectionTitle = node('summary');
  const selectedDetails = node('details', { class: 'catalog-selection' }, selectionTitle, selectionList);
  let page = [];
  let offsets = [0];
  let pageIndex = 0;
  let nextOffset = null;
  let searchSequence = 0;
  let versionSequence = 0;
  let searchTimer;
  let pageRequest;

  const selectPage = selection ? button('Select page', () => {
    const clear = page.every(item => selection.has(item.id.toLowerCase()));
    for (const item of page) {
      const key = item.id.toLowerCase();
      if (clear) selection.delete(key);
      else if (!selection.has(key)) selection.set(key, item);
    }
    updateSelection();
  }) : null;
  const previous = button('Previous page', () => loadPage(pageIndex - 1));
  const next = button('Next page', () => {
    offsets[pageIndex + 1] = nextOffset;
    loadPage(pageIndex + 1);
  });
  const summary = node('div', { class: 'feed-summary', hidden: true });
  const reveal = button('Show prerelease packages', () => {
    prerelease.checked = true;
    searchFromStart();
    prerelease.focus();
  });
  const empty = node('div', { class: 'catalog-empty', hidden: true, role: 'status' });
  const retry = button('Retry search', () => loadPage(pageIndex));
  retry.hidden = true;
  const headers = [...(selection ? ['Include'] : []), 'Package', 'Version', ''];
  const root = node('div', { class: 'package-catalog stack' }, summary,
    node('div', { class: 'catalog-tools' }, query,
      node('label', { class: 'check' }, prerelease, 'Include prerelease versions'),
      button('Find exact ID', () => { searchFromStart(); showVersions(query.value.trim()); })),
    selection ? node('div', { class: 'catalog-choice' }, selectedDetails, selectionAction) : null,
    versionPanel,
    message, error, retry, empty,
    node('div', { class: 'table-panel' },
      selectPage ? node('div', { class: 'toolbar' }, selectPage) : null,
      node('div', { class: 'table-scroll', tabindex: 0, 'aria-label': 'Package results' },
        node('table', {}, node('thead', {}, node('tr', {},
          headers.map(title => node('th', { scope: 'col' }, title)))), matches)),
      node('div', { class: 'toolbar catalog-pagination' },
        node('div', { class: 'actions' }, previous, pageLabel, next)))
  );

  const table = root.querySelector('.table-panel');

  function showInventory(inventory) {
    summary.hidden = !inventory;
    if (!inventory) return;
    const { packages, versions, prereleases, folder } = inventory;
    const count = (n, label) => n.toLocaleString() + ' ' + label + (n === 1 ? '' : 's');
    const totals = [count(packages, 'package'), count(versions, 'version'), count(prereleases, 'prerelease')].join(' · ');
    summary.replaceChildren();
    if (folder) {
      summary.append(node('div', { class: 'feed-location' },
        node('span', { class: 'status active' }, 'Connected'),
        node('code', {}, folder.workerPath)));
    }
    summary.append(p(totals, 'hint'));
    if (folder?.hostPath) summary.append(node('div', { class: 'feed-host hint' }, 'Host folder ', node('code', {}, folder.hostPath)));
  }

  function updateSelection(notify = true) {
    if (!selection) return;
    selectionTitle.textContent = selection.size + (selection.size === 1 ? ' package selected' : ' packages selected');
    selectionList.replaceChildren(...Array.from(selection, ([key, item]) =>
      node('div', { class: 'package-selection' }, node('span', {}, item.id, ' ', node('code', {}, item.version)),
        node('button', { type: 'button', class: 'text-action', 'aria-label': 'Remove ' + item.id,
          onclick: () => { selection.delete(key); updateSelection(); } }, 'Remove'))));
    selectedDetails.hidden = !selection.size;
    for (const row of matches.querySelectorAll('tr[data-package]')) {
      const item = page[Number(row.dataset.package)];
      const chosen = selection.get(item.id.toLowerCase());
      row.querySelector('input').checked = Boolean(chosen);
      row.querySelector('code').textContent = chosen?.version ?? item.version;
    }
    selectPage.disabled = !page.length;
    selectPage.textContent = page.length && page.every(item => selection.has(item.id.toLowerCase())) ? 'Clear page' : 'Select page';
    if (notify) onSelectionChange();
  }

  function renderRows() {
    matches.replaceChildren(...page.map((item, index) => {
      const include = selection ? node('input', { type: 'checkbox', 'aria-label': 'Include ' + item.id }) : null;
      const key = item.id.toLowerCase();
      include?.addEventListener('change', () => {
        if (include.checked) selection.set(key, item);
        else selection.delete(key);
        updateSelection();
      });
      return node('tr', { 'data-package': index }, include ? node('td', {}, include) : null,
        node('td', { class: 'catalog-package' }, inspect ? button(item.id, () => inspect(selection?.get(key) ?? item), 'text-action') : item.id), node('td', {}, node('code', {}, item.version)),
        node('td', {}, node('button', { type: 'button', class: 'text-action', 'aria-label': 'Versions for ' + item.id,
          onclick: () => showVersions(item.id) }, 'Versions')));
    }));
    updateSelection(false);
  }

  function closeVersions() {
    versionSequence++;
    versionPanel.hidden = true;
    versionPanel.replaceChildren();
  }

  async function showVersions(id) {
    if (!id) {
      query.focus();
      return;
    }
    const current = ++versionSequence;
    const dismiss = button('Close versions', closeVersions);
    const heading = node('h3', {}, 'Versions for ' + id);
    versionPanel.replaceChildren(node('div', { class: 'pills' }, heading, dismiss), p('Loading versions…', 'hint'));
    versionPanel.hidden = false;
    versionPanel.scrollIntoView({ block: 'nearest' });
    try {
      const args = new URLSearchParams({ package: id, prerelease: prerelease.checked });
      const versions = await api('/package-sources/' + source.id + '/versions?' + args);
      if (current !== versionSequence || !root.isConnected) return;
      if (!versions.length) {
        versionPanel.lastChild.textContent = 'No versions found. Check the package ID or include prerelease versions.';
        return;
      }
      const version = node('select', {}, versions.map((item, index) => new Option(item.version, index)));
      const chosen = selection?.get(id.toLowerCase());
      const chosenIndex = versions.findIndex(item => item.version === chosen?.version);
      if (chosenIndex >= 0) version.value = chosenIndex;
      versionPanel.lastChild.replaceWith(node('div', { class: 'actions package-version' }, label('Package version', version),
        inspect ? button('Inspect package', () => inspect(versions[Number(version.value)]), 'primary') : null,
        selection ? button('Use this version', () => {
          const picked = versions[Number(version.value)];
          selection.set(picked.id.toLowerCase(), picked);
          updateSelection();
          closeVersions();
        }, 'primary') : null,
        manage ? button('Delete version', () => {
          const item = versions[Number(version.value)];
          archiveTask('packages', source.id, item.id + ' ' + item.version, false, item);
        }) : null));
      version.focus({ preventScroll: true });
    } catch (failure) {
      if (current === versionSequence && root.isConnected) versionPanel.lastChild.textContent = failure.message;
    }
  }

  async function loadPage(index) {
    const current = ++searchSequence;
    pageRequest?.abort();
    pageRequest = new AbortController();
    pageIndex = index;
    closeVersions();
    previous.disabled = next.disabled = true;
    nextOffset = null;
    page = [];
    retry.hidden = empty.hidden = true;
    table.hidden = true;
    renderRows();
    error.textContent = '';
    message.textContent = 'Loading packages…';
    pageLabel.textContent = 'Page ' + (index + 1);
    try {
      const args = new URLSearchParams({ query: query.value.trim(), prerelease: prerelease.checked, offset: offsets[index] });
      const result = await api('/package-sources/' + source.id + '/browse?' + args, undefined, pageRequest.signal);
      if (current !== searchSequence || !root.isConnected) return;
      page = result.packages;
      nextOffset = result.nextOffset;
      renderRows();
      showInventory(result.inventory);
      message.textContent = '';
      table.hidden = !page.length && !index && nextOffset === null;
      if (table.hidden) {
        empty.hidden = false;
        if (!prerelease.checked && result.inventory?.hasMatchingPrereleases) {
          empty.replaceChildren(p(query.value.trim() ? 'Only prerelease versions match this search.'
            : 'This source contains only prerelease versions.'), reveal);
        } else if (result.inventory?.packages === 0) {
          empty.replaceChildren(p(result.inventory.folder ? 'No valid NuGet packages found in this folder or its subfolders.'
            : 'No packages have been uploaded to this source.'));
        } else {
          empty.replaceChildren(p(!result.inventory && !prerelease.checked
            ? 'No matching packages. Try another search or include prerelease versions.'
            : 'No matching packages. Try another search.'));
        }
      } else if (!page.length) {
        message.textContent = nextOffset !== null ? 'No matches in this part of the feed. Try the next page or refine the search.'
          : 'No more matching packages.';
      }
    } catch (failure) {
      if (current !== searchSequence || !root.isConnected) return;
      summary.replaceChildren();
      summary.hidden = source.kind !== 'Folder';
      if (!summary.hidden) summary.append(node('div', { class: 'feed-location' },
        node('span', { class: 'status failed' }, 'Unavailable'), node('code', {}, source.location)));
      error.textContent = failure.message;
      message.textContent = '';
      retry.hidden = false;
    } finally {
      if (current === searchSequence && root.isConnected) {
        previous.disabled = index === 0;
        next.disabled = nextOffset === null;
      }
    }
  }

  function searchFromStart() {
    clearTimeout(searchTimer);
    offsets = [0];
    loadPage(0);
  }

  query.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchSequence++;
    empty.hidden = true;
    pageRequest?.abort();
    closeVersions();
    page = [];
    renderRows();
    previous.disabled = next.disabled = true;
    searchTimer = setTimeout(searchFromStart, 250);
  });
  query.addEventListener('keydown', event => {
    if (event.key === 'Enter') {
      event.preventDefault();
      searchFromStart();
    }
  });
  prerelease.addEventListener('change', searchFromStart);
  updateSelection(false);
  searchFromStart();
  return root;
}

function startupPackages(recipe) {
  const sources = state.sources.filter(source => !source.archived && source.kind === 'NuGet'
    && source.protocol === 3 && source.location.startsWith('https://'));
  const feeds = new Map((recipe?.startup?.feeds ?? []).map(feed => [feed.id, {
    source: feed.connected ? sourceById(feed.id) : { id: feed.id, name: feed.name, location: feed.serviceIndex },
    connected: feed.connected,
    variable: feed.credentialVariable ?? '',
    packages: new Map(recipe.startup.packages.filter(item => item.sourceId === feed.id)
      .map(item => [item.id.toLowerCase(), item]))
  }]));
  const mode = node('select', {}, new Option('Baked packages only', 'baked'),
    new Option('Allow additional packages at startup', 'additional'));
  mode.value = recipe?.startup ? 'additional' : 'baked';
  const baseHint = p('Select the CShells 0.0.36 host for startup downloads or choose baked packages only.', 'hint');
  const sourceChoice = node('select', { 'aria-label': 'Runtime feed' });
  const list = node('div', { class: 'stack' });
  const add = button('Allow feed', () => {
    const source = sources.find(item => item.id === sourceChoice.value);
    if (!source) return;
    feeds.set(source.id, {
      source,
      connected: true,
      variable: source.authenticated ? 'RIVETLINE_FEED_' + source.id.slice(0, 8).toUpperCase() : '',
      packages: new Map()
    });
    renderFeeds();
  });
  const controls = node('fieldset', { class: 'startup-feeds stack' },
    p('Choose which feeds Nuplane may contact and which packages it should request when the app starts. Supply private feed credentials when deploying the container.', 'hint'),
    node('div', { class: 'actions package-version' }, label('Runtime feed', sourceChoice), add,
      button('Add deployment feed', addDeploymentFeed)), list);

  function addDeploymentFeed() {
    const name = node('input', { required: true, maxlength: 60 });
    const url = node('input', { type: 'url', required: true, maxlength: 2048, placeholder: 'https://packages.example.com/v3/index.json' });
    task('Add a deployment feed', [label('Feed name', name), label('NuGet v3 service index', url)], 'Add feed', async () => {
      const location = new URL(url.value);
      if (location.protocol !== 'https:' || location.username || location.password || location.search || location.hash)
        throw new Error('Enter an HTTPS URL without embedded credentials, query parameters, or a fragment.');
      const id = crypto.randomUUID();
      feeds.set(id, { source: { id, name: name.value, location: location.href }, connected: false, variable: '', packages: new Map() });
      renderFeeds();
    });
  }

  function namePackage(feed) {
    const id = node('input', { required: true, maxlength: 100, spellcheck: false, placeholder: 'Contoso.Plugin' });
    const version = node('input', { required: true, maxlength: 100, spellcheck: false, placeholder: '1.2.3' });
    task('Name a startup package', [label('Package ID', id), label('Exact version', version)], 'Use package', async () => {
      const key = id.value.trim();
      feed.packages.set(key.toLowerCase(), { id: key, version: version.value.trim() });
      renderFeeds();
    });
  }

  function choosePackages(feed) {
    const selection = new Map(feed.packages);
    task('Choose startup packages', [browsePackages(feed.source, selection)], 'Use selected packages', async () => {
      feed.packages = selection;
      renderFeeds();
    });
  }

  function renderFeeds() {
    const available = sources.filter(source => !feeds.has(source.id));
    sourceChoice.replaceChildren(new Option(available.length ? 'Choose a connected feed' : 'No additional feeds available', ''),
      ...available.map(source => new Option(source.name, source.id)));
    add.disabled = true;
    sourceChoice.disabled = !available.length;
    list.replaceChildren(...Array.from(feeds.values(), feed => {
      const variable = node('input', { value: feed.variable, maxlength: 64, spellcheck: false, autocomplete: 'off', disabled: feed.source.archived,
        placeholder: 'RIVETLINE_FEED_TEAM', pattern: 'RIVETLINE_FEED_[A-Z0-9_]{1,48}', required: feed.source.authenticated });
      variable.addEventListener('input', () => { feed.variable = variable.value; });
      const names = Array.from(feed.packages, ([key, item]) => node('div', { class: 'package-selection' },
        node('span', {}, item.id, ' ', node('code', {}, item.version)),
        node('button', { type: 'button', class: 'text-action', 'aria-label': 'Remove startup package ' + item.id,
          onclick: () => { feed.packages.delete(key); renderFeeds(); } }, 'Remove')));
      return node('section', { class: 'panel' }, node('h3', {}, feed.source.name),
        feed.source.archived ? p('This feed is in Trash. Restore it to add startup packages.', 'hint') : null,
        label('Deployment credential variable', variable,
          feed.source.authenticated ? 'Supply the value as a deployment secret.' : 'Leave empty if the feed is public.'),
        names.length ? node('div', { class: 'stack' }, names) : p('No direct startup packages selected for this feed.', 'hint'),
        node('div', { class: 'actions action-foot' },
          feed.connected && !feed.source.archived ? button('Choose packages', () => choosePackages(feed)) : null,
          !feed.source.archived ? button('Name a package', () => namePackage(feed)) : null,
          button('Remove feed', () => { feeds.delete(feed.source.id); renderFeeds(); })));
    }));
  }

  function showMode() {
    controls.hidden = mode.value === 'baked';
    controls.disabled = controls.hidden;
  }

  sourceChoice.addEventListener('change', () => { add.disabled = !sourceChoice.value; });
  mode.addEventListener('change', showMode);
  renderFeeds();
  showMode();

  return {
    panel: panel('Startup packages', label('Nuplane startup mode', mode), baseHint, controls),
    setBase(image) {
      const supported = image.reference === state.settings.startupBaseImage;
      // Preserve a saved policy while the operator selects its replacement host.
      mode.options[1].disabled = !supported;
      baseHint.hidden = supported;
      showMode();
    },
    input() {
      if (mode.value === 'baked') return { enabled: false };
      return {
        enabled: true,
        feeds: Array.from(feeds.values(), feed => ({ sourceId: feed.source.id, credentialVariable: feed.variable,
          ...(!feed.connected ? { name: feed.source.name, serviceIndex: feed.source.location } : {}) })),
        packages: Array.from(feeds.values()).flatMap(feed => Array.from(feed.packages.values(),
          ({ id, version }) => ({ sourceId: feed.source.id, id, version })))
      };
    }
  };
}

async function recipePage(id, query, token, presetAction = null, timing = null) {
  const recipe = id === 'new' ? null : state.recipes.find(value => value.id === id);
  if (!recipe && id !== 'new') throw new Error('This recipe could not be found.');
  if (recipe?.archived) {
    view.replaceChildren(heading(recipe.name, 'This recipe is in Trash.',
      [button('Restore recipe', () => archiveTask('recipes', recipe.id, recipe.name, true)),
        link('Open Trash', directions('trash'), 'button')]));
    return;
  }
  if (recipe?.composition && query.has('upgrade')) {
    if (!state.settings.recipeUpgrades?.length)
      return view.replaceChildren(heading('No newer catalog available', 'Ask a workspace owner to install a newer version.',
        [link('Back to recipe', directions('recipes', recipe.id), 'button')]));
    return upgradeRecipe({ timing, node, label, link, p, button, panel, api, heading, view, directions, openApplication, state },
      recipe, () => pageChange === token);
  }
  async function chooseStart(resume) {
    const catalog = await api('/recipe-templates');
    if (pageChange === token)
      startingPoints({ node, heading, view, link, p, navigate, library: state.settings.applicationLibrary, bundles: state.settings.applicationBundles || state.settings.applicationLibrary }, { catalog, profile: app, resume, query });
  }
  const { manual, hello: offerHello } = state.settings.templates;
  if (!recipe && !presetAction && !query.size) return chooseStart();
  if (!recipe && query.get('preset') === 'hello' && !offerHello) return chooseStart();
  if (!recipe && !manual && ['base', 'source', 'advanced'].some(key => query.has(key))) {
    const catalog = await api('/recipe-templates');
    if (pageChange !== token) return;
    if (query.size !== 1 || !catalog.items.some(item => item.key === 'base:' + query.get('base'))) return chooseStart();
  }
  if (recipe?.composition || (!recipe && !query.has('base') && !query.has('source') &&
      !query.has('advanced') && query.get('preset') !== 'hello')) {
    if (!app || recipe && recipe.composition.preset !== app.preset)
      return view.replaceChildren(heading('Preset unavailable', 'Open the matching application to edit this recipe.',
        [link('All recipes', '#/recipes', 'button'), state.settings.applicationBundles || state.settings.applicationLibrary
          ? primaryLink('Applications', '#/applications') : null]));
    const metadataStart = performance.now();
    const key = recipe ? recipe.composition.localPreset : query.get('preset');
    if (cloudWorkspace && (key && key !== app.preset && !state.settings.customApplication || query.has('pair') || recipe?.composition?.hostPair))
      return view.replaceChildren(heading('Foundation unavailable', 'Choose a foundation available in this workspace.',
        [link('Explore foundations', '#/explore/foundations', 'button')]));
    const local = key && key !== app.preset ? (await api('/presets')).find(p => p.key === key) : null;
    if (pageChange !== token) return;
    if (local === undefined) {
      view.replaceChildren(heading('Preset unavailable', 'Import this preset version or choose another starting point.',
        [link('Application presets', '#/presets', 'button')]));
      return;
    }
    const pairId = recipe?.composition?.hostPair ?? local?.composition.hostPair ?? query.get('pair');
    const catalog = !pairId && (!cloudWorkspace || state.settings.customApplication);
    const loadChoices = () => Promise.all([api('/capabilities'), api('/host-mappings')]);
    // The saved composition contains its own selections. Only the editor needs
    // the full library. Deep links that add a selection still validate it first.
    const defer = catalog && recipe && !query.size;
    const [capabilities, mappings] = catalog && !defer ? await loadChoices() : [[], []];
    const pairs = pairId ? await api('/host-pairs') : [];
    if (pageChange !== token) return;
    const pair = pairs.find(p => p.id === pairId && p.registered);
    if (pairId && !pair)
      return view.replaceChildren(heading('Host pair unavailable', 'Mount and register the pinned pair before opening this recipe.',
        [link('Host pairs', '#/pairs', 'button')]));
    const mapped = query.get('mapping');
    const mapping = mappings.find(m => m.id + '@' + m.version === mapped);
    if (mapped && !mapping)
      return view.replaceChildren(heading('Mapping unavailable', 'Open Host mappings to choose a local version.'));
    const add = query.get('capability');
    if (add && !capabilities.some(c => capabilityKey(c) === add))
      return view.replaceChildren(heading('Capability unavailable', 'Open Capabilities to choose a local version.'));
    timing?.record('metadata', metadataStart);
    return compositionEditor({ timing, loadChoices: defer ? loadChoices : null, hosted: !!cloudWorkspace && !state.settings.customApplication, chooseStart: resume => chooseStart(resume).catch(showError), node, label, link, p, button, panel, definitions, heading, state, view, api, navigate, directions,
      duplicate, archiveTask, startBuild, formatTime, status, notice, task, showError }, recipe, () => pageChange === token,
      { addReference: query.get('add') === app.reference, local, presetAction, capabilities, add, mappings, mapping, pair });
  }
  const ids = query.getAll('package');
  const versions = query.getAll('version');
  const picked = !recipe && (ids.length || versions.length) && query.get('source');
  if (picked && (ids.length !== versions.length || ids.some((id, i) => !id || !versions[i]) ||
      new Set(ids.map(id => id.toLowerCase())).size !== ids.length))
    return view.replaceChildren(heading('Incomplete selection', 'Select one version of each package in Explore.',
      [link('Explore packages', '#/explore/packages')]));
  if (picked && !state.sources.some(item => item.id === picked && !item.archived))
    return view.replaceChildren(heading('Package source unavailable', 'Choose an active source in Explore.', [link('Explore packages', '#/explore/packages')]));
  const samplePreset = !recipe && query.get('preset') === 'hello';
  if (samplePreset && (state.settings.sampleSource.archived || !state.bases.some(b => b.id === zero && !b.archived)))
    return view.replaceChildren(heading('Hello unavailable', 'Restore the sample inputs or choose another starting point.',
      [link('Open Trash', '#/trash', 'button'), link('Choose another', '#/recipes/new', 'button')]));
  const name = node('input', { required: true, maxlength: 60, value: recipe?.name ?? '', placeholder: 'For example, My first recipe' });
  const error = node('p', { class: 'form-error', role: 'alert' });
  const save = node('button', { type: 'submit', value: 'save', class: 'primary' }, recipe ? 'Save changes' : 'Save recipe');
  const submit = node('button', { type: 'submit', value: 'build', class: 'primary' },
    recipe ? 'Save and build' : 'Create and build');

  let pendingPush;
  const control = buildControl(registryUi, submit, () => {
    if (!form.reportValidity() || submit.disabled || submit.value !== 'build') return;
    choosePush(registryUi, name.value, named ? drafts.map(d => d.imageName.value) : null, push => {
      pendingPush = push;
      try { form.requestSubmit(submit); } finally { pendingPush = null; }
    });
  });
  const ui = { node, heading, view, panel, state, link, formatTime, directions, status, p, button, duplicate, archiveTask };
  const nameField = label('Recipe name', name);
  nameField.classList.add('recipe-name');
  const reviewNext = node('button', { type: 'submit', class: 'primary', value: 'next' }, 'Review recipe');
  const retry = button('Review dependencies', resolvePending, 'primary');
  const reviewDescription = node('span');
  const back = button('Back', () => editing ? edit() : navigate(directions('recipes', recipe.id)), 'text-action');
  const cancel = recipe ? button('Cancel', () => {
    if (canLeave()) navigate(directions('recipes', recipe.id));
  }, 'text-action')
    : button('Back', () => chooseStart(edit).catch(showError), 'text-action');
  const form = node('form');
  name.addEventListener('keydown', event => {
    if (event.key === 'Enter') {
      event.preventDefault();
      const action = reviewNext.hidden ? save : reviewNext;
      if (!action.disabled) form.requestSubmit(action);
    }
  });
  let editing = false, reviewing = false, saving = false, buildBlocked = false;

  const slug = value => value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || (recipe ? 'recipe' : 'image-1');
  const originals = recipe ? recipeImages(recipe) : [null];
  const approvals = await Promise.all(originals.map(image => image?.dependencyReviewId
    ? api('/dependency-reviews/' + image.dependencyReviewId) : null));
  if (pageChange !== token) return;
  let rulesRevision = 0;
  let named = !!recipe?.imageName;
  const drafts = originals.map((image, index) => createImage(image,
    index ? image.name : recipe?.imageName ?? slug(name.value), index === 0 ? query : null, approvals[index]));
  if (!drafts[0]) return;

  const imageList = node('div', { class: 'image-list' });
  const imageEditor = node('div');
  const addImage = button('Add image', () => {
    try {
      let number = drafts.length + 1;
      if (!named) drafts[0].imageName.value = slug(name.value);
      while (drafts.some(d => d.imageName.value === 'image-' + number)) number++;
      const next = createImage(null, 'image-' + number, null, null, current.sourceId);
      named = true;
      drafts.push(next);
      selectImage(next);
    } catch (failure) { error.textContent = failure.message; }
  });
  const imagesHeader = node('div', { class: 'image-heading' },
    node('div', {}, node('h2', {}, 'Images'), p('Each image has its own base and packages. One build produces them all.', 'hint')), addImage);
  let current = drafts[0];
  let focused = false;
  const imageTitle = node('h2', { tabindex: '-1', class: 'editor-target' });
  const editState = node('p', { class: 'change-note', role: 'status' });
  const reviewState = node('p', { class: 'change-note', role: 'status' });
  const switcher = node('div', { class: 'image-switch', role: 'group', 'aria-label': 'Switch image' });
  const backToRecipe = button('Back to recipe', () => edit(null), 'text-action');
  const scope = node('section', { class: 'editor-scope' }, backToRecipe, imageTitle, switcher);
  const originalInputs = new Map(drafts.map(draft => [draft, JSON.stringify(draft.input())]));
  const modified = draft => originalInputs.get(draft) !== JSON.stringify(draft.input());
  const dirty = () => name.value !== (recipe?.name ?? '') || drafts.length !== originals.length ||
    drafts.some(modified);
  const release = protectChanges(() => (editing || reviewing) && dirty());
  function updateState() {
    const message = dirty() ? 'Unsaved changes · Saving updates the whole recipe.' :
      recipe ? (recipe.isDraft ? 'Saved draft' : 'Saved recipe') : 'New recipe';
    if (editState.textContent !== message) editState.textContent = message;
    if (reviewState.textContent !== message) reviewState.textContent = message;
  }
  form.addEventListener('input', updateState);
  form.addEventListener('change', updateState);

  function selectImage(next, focus = true) {
    current = next;
    if (named && !focused) return edit(next);
    error.textContent = '';
    imageEditor.replaceChildren(current.customize);
    current.edit();
    changed();
    if (focus && named) imageTitle.focus();
  }

  function removeImage(draft) {
    const title = draft.imageName.value || 'this image';
    task('Remove ' + title + '?', p('This removes the image and its settings from this draft. Saved builds are unaffected.'),
      'Remove image', () => {
        drafts.splice(drafts.indexOf(draft), 1);
        if (current === draft) current = drafts[0];
        edit(null);
      });
  }

  function changed() {
    updateState();
    const busy = saving || drafts.some(d => d.busy);
    const needsReview = drafts.some(d => d.needsReview);
    const pending = drafts.some(d => d.unresolved);
    const missing = drafts.some(d => !d.count);
    backToRecipe.disabled = cancel.disabled = back.disabled = addImage.disabled = busy;
    reviewNext.disabled = missing || busy;
    save.disabled = missing || busy;
    save.hidden = !needsReview && (!editing || !reviewing && (!recipe || named));
    save.textContent = needsReview ? 'Save draft' : recipe ? 'Save changes' : 'Save recipe';
    save.classList.toggle('primary', !needsReview);
    if (reviewing) reviewDescription.textContent = needsReview
      ? 'Save a draft to keep your selections. Approve dependencies for each image using NuGet before building.'
      : editing ? 'Saving keeps this recipe in your workspace. You can start a build from its overview.' : name.value + ' · Build creates downloadable OCI archives.' + (state.settings.registryPublishing ? ' Publishing requires a separate choice.' : '');
    reviewNext.hidden = !!recipe && !needsReview && !named;
    // A failed image has its own recovery action. Avoid a second primary action that
    // would just repeat the same strict review without the selected feeds.
    const recoverHere = pending && drafts.every(d => !d.unresolved || d.canSearch);
    retry.hidden = !pending || recoverHere;
    retry.disabled = missing || busy;
    retry.textContent = busy && !saving ? 'Resolving packages…' : 'Review dependencies';
    control.hidden = editing || needsReview;
    submit.disabled = missing || busy || buildBlocked || needsReview;
    submit.textContent = drafts.length > 1 ? 'Build ' + drafts.length + ' images' : drafts[0].resolved ? 'Build reviewed packages' : 'Build image';
    if (!editing || reviewing) return;
    if (!named) return;
    const names = drafts.map(d => d.imageName.value);
    const labelFor = draft => !draft.count ? 'Choose packages' : draft.needsReview ? 'Needs review'
      : draft.resolved ? 'Approved' : 'Selected archives';
    if (focused) {
      const title = current.imageName.value || 'New image';
      imageTitle.textContent = 'Editing ' + title;
      switcher.replaceChildren(...drafts.map((draft, index) => {
        const image = names[index] || 'Image ' + (index + 1);
        const item = draft === current
          ? node('span', { 'aria-current': 'true' }, image)
          : button(image, () => selectImage(draft), 'text-action');
        if (draft !== current) item.setAttribute('aria-label', 'Edit ' + image);
        item.append(node('small', {}, (modified(draft) ? 'Unsaved · ' : '') + labelFor(draft)));
        return item;
      }));
    }
    imageList.replaceChildren(...drafts.map((draft, index) => {
      const title = names[index] || 'Image ' + (index + 1);
      const duplicate = names[index] && names.indexOf(names[index]) !== names.lastIndexOf(names[index]);
      draft.imageName.setCustomValidity(duplicate ? 'Choose a different name for each image.' : '');
      draft.duplicateHint.hidden = !duplicate;
      const active = focused && draft === current;
      const edit = button('Edit', () => selectImage(draft));
      edit.setAttribute('aria-label', 'Edit ' + title);
      const remove = button('Remove', () => removeImage(draft), 'text-action');
      remove.setAttribute('aria-label', 'Remove ' + title);
      const count = draft.count === 1 ? '1 package' : draft.count + ' packages';
      return node('div', { class: 'image-row', 'aria-current': active ? 'true' : null },
        node('div', {}, node('strong', {}, title), p(draft.description + ' · ' + count, 'hint'),
          p((modified(draft) ? 'Unsaved · ' : '') + labelFor(draft), 'image-readiness'),
          duplicate || !draft.count ? p(duplicate ? 'Choose a unique image name.' : 'Select at least one package.', 'form-error') : null),
        node('div', { class: 'actions' }, active ? node('span', { class: 'image-editing' }, 'Editing') : edit,
          drafts.length > 1 ? remove : null));
    }));
  }

  function validateImages() {
    for (const draft of drafts) {
      const invalid = draft.invalidField();
      if (invalid) {
        selectImage(draft, false);
        for (const details of draft.customize.querySelectorAll('details')) {
          if (details.contains(invalid)) details.open = true;
        }
        invalid.reportValidity();
        return false;
      }
    }
    return true;
  }

  function focusNext() {
    const next = drafts.find(d => d.needsReview)?.dependencyReview.querySelector('button.primary');
    (next ?? (editing && !save.hidden ? save : submit)).focus();
  }

  async function resolvePending() {
    for (const draft of drafts) {
      if (pageChange !== token || !reviewing) return;
      if (draft.unresolved) await draft.resolve();
    }
  }

  function overview() {
    buildBlocked = false;
    editing = reviewing = false;
    const pending = drafts.filter(d => d.needsReview);
    const subject = named ? ' for ' + pending.map(d => d.imageName.value).join(', ') : '';
    const description = pending.length
      ? 'Draft · Approve dependencies' + subject + ' before building' + (drafts.length > 1 ? ' any images.' : '.')
      : drafts.length === 1 ? 'Saved recipe' : 'Saved recipe · ' + drafts.length + ' images';
    journey(ui, 0, recipe.name, description,
      node('div', { class: 'actions overview-actions' }, button('Edit recipe', () => edit(null)),
        pending.length ? button('Review dependencies', () => { editing = true; return showReview(); }, 'primary')
          : button('Review build', showReview, 'primary')),
      ...drafts.map(d => {
        const card = d.imageSummary();
        if (named) {
          const title = d.imageName.value;
          const action = button('Edit ' + title, () => edit(d));
          const header = card.querySelector('h2');
          const row = node('div', { class: 'image-heading' });
          header.replaceWith(row);
          row.append(header, action);
          if (!d.needsReview) header.append(node('small', { class: 'image-readiness' }, d.resolved ? 'Approved' : 'Selected archives'));
          const facts = card.querySelector('dl');
          const summary = node('summary', {}, d.description + ' · ' + d.count + (d.count === 1 ? ' package' : ' packages'));
          card.append(node('details', { class: 'image-facts' }, summary, facts));
        }
        return card;
      }), historyPanel(ui, recipe), recipeActions(ui, recipe));
  }

  function edit(target = focused ? current : null) {
    notice();
    editing = true;
    reviewing = false;
    focused = named && !!target;
    if (focused) current = target;
    const actions = node('div', { class: 'journey-actions' }, cancel, save, reviewNext);
    form.replaceChildren(...(focused ? [scope, editState, imageEditor] :
      [nameField, editState, imagesHeader, named ? imageList : imageEditor]), error, actions);
    const title = focused ? name.value || 'New recipe' : recipe ? 'Edit recipe' : samplePreset ? 'Customize Hello' : 'Customize your recipe';
    journey(ui, recipe ? 0 : 2, title,
      focused ? null : named ? 'Change the shared name or choose an image to edit.'
        : samplePreset ? 'Hello is ready to use. Name your recipe to review the sample image.'
        : 'Choose a base image, then select packages from a trusted source.', form);
    if (!named || focused) selectImage(current, false);
    else changed();
    if (focused) imageTitle.focus({ preventScroll: true });
  }

  function createImage(saved, initialName, seed, review, preferredSource) {
    const useHello = seed && samplePreset;
    const preferredBase = seed?.get('base');
    preferredSource ??= seed?.get('source');
    const bases = state.bases.filter(entry => !entry.archived || entry.id === saved?.baseId);
    const sources = state.sources.filter(entry => !entry.archived || entry.id === saved?.sourceId);
    if (saved?.sourceId === zero || (!saved && offerHello && !state.settings.sampleSource.archived &&
        (useHello || !seed || !sources.length))) sources.unshift(sourceById(zero));
    if (!bases.length || !sources.length) {
      if (!seed) throw new Error('Add an active base image and package source before adding an image.');
      view.replaceChildren(heading('Create a recipe', 'A recipe needs an available base image and package source.',
        [link('Base images', directions('bases'), 'button'), link('Package sources', directions('sources'), 'button'),
          link('Restore inputs from Trash', directions('trash'), 'button')]));
      return;
    }
    const base = node('select', {}, bases.map(entry => new Option(entry.name + (entry.archived ? ' (in Trash)' : ''), entry.id)));
    const source = node('select', { 'aria-label': 'Package source' },
      sources.map(entry => new Option(entry.name + (entry.archived ? ' (in Trash)' : ''), entry.id)));
    base.value = useHello ? zero : bases.some(entry => entry.id === preferredBase) ? preferredBase : saved?.baseId ?? bases[0].id;
    source.value = useHello ? zero : sources.some(entry => entry.id === preferredSource) ? preferredSource : saved?.sourceId ?? sources[0].id;
    const platform = node('select');
    const packageList = node('div', { class: 'packages' });
    const selectedVersions = new Map();
    const startup = startupPackages(saved);
    let approved = review;
    let resolving = false;
    let resolutionError = null;
    const searchSources = new Set();
    const sourceDrafts = new Map();
    const resolve = node('input', { type: 'checkbox', disabled: Boolean(review),
      checked: Boolean(review || saved?.pendingTargetFramework) || !saved && sourceById(source.value).kind === 'NuGet' });
    const framework = node('input', { value: saved?.pendingTargetFramework ?? review?.request.targetFramework ?? 'net10.0', required: true,
      pattern: 'net[0-9]+\\.[0-9]+', spellcheck: false });
    const dependencyReview = node('div', { class: 'stack dependency-review', 'aria-live': 'polite' });
    const resolutionHint = p('', 'hint');
    const frameworkField = label('Target framework', framework, 'Use the framework expected by the pinned host.');
    const hello = node('input', { type: 'checkbox', checked: saved?.helloEnabled ?? true });
    const showHello = offerHello || !!saved && !saved.shellsJson;
    const mode = node('select', {}, showHello ? new Option('Hello preset', 'hello') : null, new Option('Custom shell settings', 'custom'));
    mode.value = !showHello || saved?.shellsJson || !saved && source.value !== zero ? 'custom' : 'hello';
    const shells = node('textarea', { rows: 12, spellcheck: false, required: true }, saved?.shellsJson ?? JSON.stringify({
      CShells: { Shells: { default: { Configuration: { WebRouting: { Path: 'demo' } }, Features: {} } } }
    }, null, 2));
    const helloField = node('label', { class: 'check' }, hello, 'Enable the Hello endpoint in the default shell');
    const customField = label('Shell settings JSON', shells, 'Use the CShells schema expected by the selected host.');
    shells.addEventListener('input', () => shells.setCustomValidity(''));
    function showPlatforms() {
      const previous = platform.value || saved?.platform || state.settings.defaultPlatform;
      const image = baseById(base.value);
      const available = image.platforms;
      startup.setBase(image);
      platform.replaceChildren(...available.map(value => new Option(value)));
      if (available.includes(previous)) platform.value = previous;
    }

    function dependencyRequest() {
      return { baseId: base.value, sourceId: source.value, platform: platform.value, targetFramework: framework.value,
        packages: [...selectedVersions.values()] };
    }

    function requestKey(request) {
      const packages = request.packages.map(item => item.id.toLowerCase() + '@' + item.version.toLowerCase()).sort();
      return JSON.stringify([request.baseId, request.sourceId, request.platform, request.targetFramework, packages]);
    }

    function forImage(title) {
      return named ? title + ' for ' + imageName.value : title;
    }

    function failedReview(request) {
      const title = forImage('Resolution failed');
      const rules = button('Set trusted dependency sources', () => editSourceRules().catch(showError));
      const alert = node('p', { class: 'form-error', role: 'alert', 'aria-label': title }, resolutionError.message);
      if (!resolutionError.canSearch)
        return panel(title, alert, p('Check source rules or go back to change the package versions or target framework. Your selections are preserved.', 'hint'), rules);

      const choices = state.sources.filter(item => !item.archived && item.id !== request.sourceId);
      const offerNuGet = (!cloudWorkspace || state.settings.approvedFeeds?.includes(nuget)) &&
        !state.sources.some(item => item.location === nuget || item.name.toLowerCase() === 'nuget.org');
      const connect = node('input', { type: 'checkbox' });
      const feeds = choices.map(item => {
        const input = node('input', { type: 'checkbox', checked: searchSources.has(item.id) });
        input.onchange = () => input.checked ? searchSources.add(item.id) : searchSources.delete(item.id);
        return node('label', { class: 'check' }, input, item.name);
      });
      if (offerNuGet) feeds.push(node('label', { class: 'check' }, connect, 'Connect NuGet.org to this workspace and include it in the search'));
      const find = button('Find missing packages', () => resolveDependencies(request, {
        ids: choices.filter(item => searchSources.has(item.id)).map(item => item.id),
        connect: connect.checked ? nuget : null
      }), 'primary');
      return panel(title, alert,
        p('Search ' + sourceById(request.sourceId).name + ' first, then review the packages before approving. Existing source rules take priority.', 'hint'),
        feeds.length ? node('fieldset', { class: 'recovery-feeds' },
          node('legend', {}, feeds.length > 1 ? 'Additional feeds in search order (optional)' : 'Additional feed (optional)'),
          feeds, p('Selected feeds can see missing package IDs. Set rules for private packages first.', 'hint')) : null,
        node('div', { class: 'actions' }, find, rules));
    }

    function updateReview() {
      const request = dependencyRequest();
      const ready = resolve.checked && matches(approved);
      changed();
      framework.disabled = !resolve.checked;
      frameworkField.hidden = !resolve.checked;
      resolutionHint.textContent = resolve.checked
        ? 'Source rules tell NuGet where to find dependencies. Map private package IDs to their trusted feed before review.'
        : 'Only the selected archives will be baked. Select any required dependencies yourself or enable NuGet resolution.';
      countLabel.textContent = request.packages.length ? request.packages.length + ' selected' : 'Select at least one package';
      if (!reviewing || !resolve.checked) {
        dependencyReview.replaceChildren();
      } else if (resolving) {
        dependencyReview.replaceChildren(node('p', { class: 'hint', role: 'status' }, forImage('Resolving dependencies') + ' · ' + sourceById(source.value).name + '…'));
      } else if (ready) {
        const count = approved.packages.length;
        dependencyReview.replaceChildren(panel(forImage(count + (count === 1 ? ' package approved' : ' packages approved')),
          p('Builds use this approved set of archives. Resolve again to check for updated dependencies.', 'hint'),
          node('details', { class: 'approved-packages' }, node('summary', {}, 'See approved packages'), dependencyReport({ node, button, p, definitions }, approved)),
          button('Resolve again', () => {
            if (editing) return resolveDependencies(request);
            // Refreshing a saved approval edits the recipe. Only build after an explicit save.
            editing = true;
            approved = review = null;
            return showReview();
          })));
      } else if (matches(review)) {
        dependencyReview.replaceChildren(panel(forImage('Review resolved packages'),
          p('Open a package to see why it’s included and check its hash. Approval covers all packages, including those hidden by filters.', 'hint'),
          dependencyReport({ node, button, p, definitions }, review), button('Approve resolution', () => {
            approved = review;
            updateReview();
            focusNext();
          }, 'primary')));
      } else {
        dependencyReview.replaceChildren(p('Review the exact packages and their sources before you build.', 'hint'));
      }
      if (reviewing && resolve.checked && resolutionError) {
        if (!ready) dependencyReview.replaceChildren();
        dependencyReview.prepend(failedReview(request));
      }
    }

    function editSourceRules() {
      return dependencyRules(() => {
        // A pending graph may no longer follow the workspace mappings. Saved approvals stay pinned.
        rulesRevision++;
        drafts.forEach(draft => draft.resetPending());
      });
    }

    async function resolveDependencies(request, search) {
      if (resolving || saving) return;
      error.textContent = '';
      resolving = true;
      const revision = rulesRevision;
      // A fresh attempt replaces the in-progress approval. The saved recipe stays intact until Save.
      if (matches(approved)) approved = review = null;
      resolutionError = null;
      updateReview();
      try {
        if (search?.connect) {
          try {
            const feed = state.sources.find(item => item.location === search.connect && !item.archived) ??
              await api('/package-sources', { name: 'NuGet.org', kind: 'NuGet', location: search.connect, protocol: 3 });
            if (!sourceById(feed.id)) state.sources.push(feed);
            searchSources.add(feed.id);
            search.ids.push(feed.id);
          } catch (failure) {
            failure.canSearch = true;
            throw failure;
          }
        }
        if (revision !== rulesRevision) return;
        const result = search
          ? await api('/dependency-reviews/search', { request, additionalSourceIds: search.ids })
          : await api('/dependency-reviews', request);
        if (revision !== rulesRevision) return;
        review = result;
        approved = null;
      } catch (failure) {
        if (revision === rulesRevision) resolutionError = failure;
      } finally {
        resolving = false;
        updateReview();
        const heading = dependencyReview.querySelector('h2');
        if (heading) {
          heading.tabIndex = -1;
          heading.focus();
        }
      }
    }

    function showShells() {
      helloField.hidden = mode.value === 'custom';
      customField.hidden = mode.value !== 'custom';
      shells.disabled = mode.value !== 'custom';
    }

    function showPackages(useSavedSelection) {
      selectedVersions.clear();
      const chosenSource = sourceById(source.value);
      const sample = state.settings.package;
      const pins = sourceDrafts.get(chosenSource.id)?.packages ?? (useSavedSelection && saved?.sourceId === chosenSource.id
        ? saved.packages ?? (chosenSource.builtIn ? [sample] : [])
        : useSavedSelection && seed && picked === chosenSource.id ? ids.map((id, i) => ({ id, version: versions[i] }))
        : chosenSource.builtIn ? [sample] : []);
      for (const { id, version } of pins)
        selectedVersions.set(id.toLowerCase(), { id, version });
      if (chosenSource.archived) {
        packageList.replaceChildren(p('This source is in Trash. Restore it to change the package selection.', 'hint'),
          node('ul', {}, Array.from(selectedVersions.values(), item => node('li', {}, item.id, ' ', node('code', {}, item.version)))));
      } else {
        packageList.replaceChildren(browsePackages(chosenSource, selectedVersions, updateReview));
      }
      updateReview();
    }

    base.addEventListener('change', () => { showPlatforms(); updateReview(); });
    platform.addEventListener('change', updateReview);
    resolve.addEventListener('change', updateReview);
    framework.addEventListener('input', updateReview);
    let previousSource = source.value;
    source.addEventListener('change', () => {
      searchSources.clear();
      sourceDrafts.set(previousSource, { packages: [...selectedVersions.values()], resolve: resolve.checked });
      previousSource = source.value;
      if (source.value !== zero) mode.value = 'custom';
      if (!resolve.disabled) resolve.checked = sourceDrafts.get(source.value)?.resolve ??
        (saved?.pendingTargetFramework ? resolve.checked : sourceById(source.value).kind === 'NuGet');
      showShells();
      packages.open = true;
      showPackages(false);
    });
    mode.addEventListener('change', showShells);
    showPlatforms();
    showShells();

    const advanced = node('details', { class: 'panel pilot-advanced' },
      node('summary', {}, 'Startup and shell settings'),
      startup.panel,
      panel('Configure shell features', node('div', { class: 'stack' }, label('Shell configuration', mode), helloField, customField)));
    const countLabel = node('span', { class: 'hint' });
    const packages = node('details', { class: 'panel pilot-advanced', open: source.value !== zero },
      node('summary', {}, 'Packages to bake', countLabel),
      node('div', { class: 'stack' }, packageList,
        node('label', { class: 'check' }, resolve, 'Resolve dependencies with NuGet'), resolutionHint, frameworkField,
        button('Set trusted dependency sources', () => editSourceRules().catch(showError))));
    const inputs = node('div', { class: 'fields' },
      label('Pinned base image', base), label('Target platform', platform), label('Package source', source));
    const imageLabel = node('span', { class: 'hint input-summary' });
    function describeImage() {
      imageLabel.textContent = baseById(base.value).name + ' · ' + platform.value;
    }
    describeImage();
    base.addEventListener('change', describeImage);
    platform.addEventListener('change', describeImage);
    const imageName = node('input', { required: true, maxlength: 63, spellcheck: false, value: initialName,
      pattern: '[a-z0-9][a-z0-9_\\-]{0,62}', placeholder: 'For example, backend' });
    imageName.addEventListener('input', changed);
    const nameField = label('Image name', imageName, 'Use lowercase letters, numbers, hyphens or underscores. Start with a letter or number.');
    nameField.classList.add('recipe-name');
    const duplicateHint = p('Choose a unique image name.', 'form-error');
    duplicateHint.hidden = true;
    const customize = node('div', {}, nameField, duplicateHint,
      useHello ? node('details', { class: 'panel' }, node('summary', {}, 'Image inputs', imageLabel), inputs)
        : panel('Image inputs', inputs),
      packages, advanced);
    function imageSummary() {
      const startupInput = startup.input();
      const direct = Array.from(selectedVersions.values(), item => item.id + ' ' + item.version);
      const title = named ? imageName.value : 'One image';
      const pending = !reviewing && resolve.checked && !matches(approved);
      return panel(pending ? node('span', { class: 'pills' }, title, node('span', { class: 'status waiting' }, 'Needs review')) : title, definitions([
        ['Base image', baseById(base.value).name + ' · ' + platform.value],
        ['Package source', sourceById(source.value).name],
        ['Selected packages', direct.length > 4 ? node('details', {}, node('summary', {}, direct.length + ' packages'),
          node('ul', {}, direct.map(item => node('li', {}, item)))) : direct.join(', ') || 'None'],
        ['Dependencies', resolve.checked ? 'Resolve with NuGet · ' + framework.value : 'Use only the selected archives'],
        ['Startup', startupInput.enabled ? 'Additional packages from ' +
          startupInput.feeds.map(feed => feed.name ?? sourceById(feed.sourceId)?.name).join(', ') : 'Baked packages only'],
        ['Shell', mode.value === 'custom' ? node('details', {}, node('summary', {}, 'Custom settings'), node('pre', {}, shells.value))
          : hello.checked ? 'Hello endpoint enabled' : 'Hello endpoint disabled']
      ]), reviewing ? dependencyReview : null);
    }

    if (saved) {
      for (const item of saved.packages ?? (source.value === zero ? [state.settings.package] : []))
        selectedVersions.set(item.id.toLowerCase(), { id: item.id, version: item.version });
    }
    let initialized = false;
    function matches(result) {
      return result && requestKey(result.request) === requestKey(dependencyRequest());
    }
    return {
      imageName, duplicateHint, customize, dependencyReview, imageSummary,
      get description() { return baseById(base.value).name + ' · ' + platform.value; },
      get sourceId() { return source.value; },
      get count() { return selectedVersions.size; },
      get busy() { return resolving; },
      get needsReview() { return resolve.checked && !matches(approved); },
      get unresolved() { return this.needsReview && !matches(review); },
      get canSearch() { return resolutionError?.canSearch; },
      get resolved() { return resolve.checked; },
      invalidField() {
        if (mode.value === 'custom') {
          let settings;
          try { settings = JSON.parse(shells.value); } catch { /* Report the problem on this image. */ }
          shells.setCustomValidity(settings && typeof settings === 'object' && !Array.isArray(settings)
            ? '' : 'Enter a JSON object for this image’s shell settings.');
        }
        return [...customize.querySelectorAll('input, select, textarea')].find(field => field.willValidate && !field.validity.valid);
      },
      resolve: () => resolveDependencies(dependencyRequest()),
      review() { resolutionError = null; updateReview(); },
      resetPending() { review = approved; resolutionError = null; updateReview(); },
      edit() {
        resolutionError = null;
        imageName.disabled = nameField.hidden = !named;
        if (!initialized) {
          initialized = true;
          showPackages(true);
        }
        updateReview();
      },
      input() {
        return {
          name: imageName.value,
          previousImageName: saved ? initialName : '',
          platform: platform.value,
          helloEnabled: hello.checked,
          baseId: base.value,
          sourceId: source.value,
          packages: [...selectedVersions.values()],
          dependencyReviewId: resolve.checked && matches(approved) ? approved.id : null,
          pendingTargetFramework: this.needsReview ? framework.value : undefined,
          selectedArchivesOnly: !resolve.checked && saved?.pendingTargetFramework ? true : undefined,
          startup: startup.input(),
          shellsJson: mode.value === 'custom' ? shells.value : null
        };
      }
    };
  }

  async function prepareWorker(hint) {
    const path = '/editions/' + recipe.id + '/worker';
    const fallback = 'Studio will request a worker when you build.';
    try {
      let review = await api(path, {});
      while (hint.isConnected && !saving && review.state !== 'OnDemand') {
        const until = new Date(review.expiresAt);
        const remaining = until.getTime() - Date.now();
        if (!(remaining > 0)) break;
        if (review.state === 'Ready') {
          hint.textContent = 'Worker ready until ' + until.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }) + ' local time.';
          setTimeout(() => { if (hint.isConnected) hint.textContent = fallback; }, remaining);
          return;
        }
        hint.textContent = 'Preparing an isolated worker. You can start the build now.';
        await new Promise(resolve => setTimeout(resolve, 6000));
        if (!hint.isConnected || saving) return;
        review = await api(path);
      }
    } catch (failure) {
      // A rejected recipe or workspace cannot build on demand either.
      if (failure.status === 400 && hint.isConnected) {
        buildBlocked = true;
        hint.remove();
        error.textContent = failure.message + ' Go back and reopen Review build to check again.';
        changed();
        return;
      }
    }
    hint.textContent = fallback;
  }

  async function showReview() {
    notice();
    reviewing = true;
    buildBlocked = false;
    error.textContent = '';
    const workerHint = node('p', { class: 'muted', role: 'status' }, 'Requesting an isolated worker…');
    const prepare = cloudWorkspace && recipe && !recipe.isDraft && !editing && state.settings.predictiveWorkers;
    form.replaceChildren(...(editing ? [reviewState] : []), ...drafts.map(draft => node('section', { class: 'image-review', 'aria-label': draft.imageName.value },
      draft.imageSummary())), ...(prepare ? [workerHint] : []), error,
      node('div', { class: 'journey-actions' }, back, save, retry, control));
    journey(ui, recipe ? 0 : 3, editing ? 'Review ' + name.value : 'Review build',
      reviewDescription, form);
    drafts.forEach(draft => draft.review());
    if (prepare) void prepareWorker(workerHint);
    await resolvePending();
  }

  form.addEventListener('invalid', event => {
    for (let parent = event.target.parentElement; parent && parent !== form; parent = parent.parentElement)
      if (parent.tagName === 'DETAILS') parent.open = true;
  }, true);
  form.addEventListener('submit', async event => {
    event.preventDefault();
    if (drafts.some(d => d.busy) || saving) return;
    if (event.submitter === submit && (editing || buildBlocked || drafts.some(d => d.needsReview))) return;
    if (!reviewing && !name.validity.valid) {
      if (focused) edit(null);
      name.reportValidity();
      return;
    }
    if (!reviewing && !validateImages()) return;
    if (!reviewing && (event.submitter !== save || save.hidden)) {
      if (!reviewNext.disabled) await showReview();
      return;
    }
    const push = pendingPush;
    const savingDraft = drafts.some(d => d.needsReview);
    if (drafts.some(d => !d.count) || savingDraft && event.submitter !== save) return;
    error.textContent = '';
    saving = true;
    form.inert = true;
    changed();
    try {
      if (!editing) {
        // A queue rejection keeps this review open. Keep guarding subsequent recipe edits.
        if (event.submitter === submit) await startBuild(recipe, push);
        return;
      }
      const [first, ...others] = drafts.map(draft => draft.input());
      const saved = await api('/editions' + (recipe ? '/' + recipe.id : ''), {
        ...first, name: name.value, imageName: named ? first.name : undefined,
        additionalImages: named ? others : undefined
      });
      if (pageChange !== token || !form.isConnected) return;
      release();
      await navigate(directions('recipes', saved.id), saved.isDraft ? 'Draft saved.' : 'Recipe saved.');
    } catch (failure) {
      error.textContent = failure.message;
    } finally {
      saving = false;
      form.inert = false;
      changed();
    }
  });

  if (recipe) {
    overview();
    timing?.finish('manual');
  }
  else {
    edit();
    originalInputs.set(current, JSON.stringify(current.input()));
    updateState();
  }
}

function registerBase(pin) {
  const name = node('input', { required: true, maxlength: 60, value: pin?.name, placeholder: 'For example, Company CShells Host' });
  const reference = node('input', { required: true, maxlength: 512, value: pin?.reference, readonly: !!pin?.reference, placeholder: 'registry.example.org/team/host@sha256:…', spellcheck: false });
  if (pin?.registry) {
    const reconnect = !!pin.saved;
    if (reconnect) name.readOnly = true;
    const consent = node('input', { type: 'checkbox', required: true });
    task(reconnect ? 'Verify pull access' : 'Register a base image', [
      p('Studio will verify this Linux AMD64 image and pull the same digest for each build. Changing the tag won’t change your recipes.', 'hint'),
      label('Base image name', name),
      definitions([['Pull from', pin.registry.name], ['Platform', 'Linux AMD64'], ['Pinned image', node('code', {}, pin.reference)]]),
      node('label', { class: 'check' }, consent, 'I trust this image and can share its layers with workspace members in built images and CI bundles.')
    ], reconnect ? 'Verify and reconnect' : 'Verify and register', async () => {
      const base = await api('/bases/registry', { name: name.value, reference: pin.reference, registryId: pin.registry.id });
      await navigate(directions('bases', base.id), reconnect ? 'Pull access verified.' : 'Base image verified and registered.');
    });
    return;
  }
  const choices = cloudWorkspace && !pin && state.settings.approvedImages?.length
    ? node('select', { required: true }, new Option('Select an approved image', ''),
      state.settings.approvedImages.map(ref => new Option(ref.split('@')[0] + ' · ' + ref.split(':').at(-1).slice(0, 12), ref))) : null;
  if (choices) {
    reference.readOnly = true;
    choices.onchange = () => {
      reference.value = choices.value;
      if (!name.value || name.value === name.dataset.suggestion) {
        name.value = name.dataset.suggestion = shortReference(choices.value).split('/').at(-1);
      }
    };
  }
  const platforms = (pin?.platforms ?? (cloudWorkspace ? ['linux/amd64'] : state.settings.platforms)).map(platform => ({
    platform, input: node('input', { type: 'checkbox', checked: !!pin?.platforms || platform === state.settings.defaultPlatform })
  }));
  task('Register a pinned base image', [
    p(choices ? 'Choose an approved image for a single host. For a complete application, start with a foundation in Explore.'
      : 'Choose a registry image that follows the CShells host layout. Studio will verify the digest and target platform during the build.', 'hint'),
    ...(choices ? [label('Approved image', choices)] : []),
    label('Base image name', name), label('Pinned OCI reference', reference),
    node('div', { class: 'stack' }, node('h3', {}, 'Supported platforms'),
      platforms.map(({ platform, input }) => node('label', { class: 'check' }, input, platform)))
  ], 'Register base image', async () => {
    const base = await api('/bases', { name: name.value, reference: reference.value,
      platforms: platforms.filter(item => item.input.checked).map(item => item.platform) });
    await navigate(directions('bases', base.id));
  });
}

function basesPage(id) {
  const base = id ? baseById(id) : null;
  if (id && !base) throw new Error('This base image could not be found.');
  if (base) {
    const users = state.recipes.filter(recipe => !recipe.composition && recipeImages(recipe).some(image => image.baseId === id));
    const foundation = cloudWorkspace && foundationFor(base.reference);
    view.replaceChildren(heading(base.name, foundation ? 'This image belongs to ' + app.name + '. Start a recipe with all its hosts.'
      : 'Review the pin and start a recipe from this base.',
      [
        !base.archived && state.settings.applicationOwner && state.settings.workspaceImages?.includes(base.reference)
          ? primaryLink('Create host definition', '#/hosts/new?base=' + base.id) : null,
        base.archived ? null : foundation ? primaryLink('Use foundation', foundation)
          : state.settings.templates.manual ? primaryLink('Use in a recipe', directions('recipes', 'new') + '?base=' + base.id) : null,
        button(base.archived ? 'Restore base image' : 'Delete base image',
          () => archiveTask('bases', base.id, base.name, base.archived))
      ]),
    panel('Image identity', definitions([
      ['Status', base.archived ? 'In Trash' : 'Available'], ['Pinned reference', node('code', {}, base.reference)],
      ['Declared platforms', base.platforms.join(', ')]
    ])),
    panel('Recipes using this base', users.length
      ? node('div', { class: 'stack' }, users.map(recipe => link(recipe.name, directions('recipes', recipe.id))))
      : p('No recipes use this base yet.', 'hint')));
    return;
  }
  view.replaceChildren(heading('Base images', 'Register immutable host images so recipes can select a known base.',
    state.settings.registryBases
      ? [state.settings.approvedImages?.length ? button('Choose approved image', () => registerBase()) : null,
          primaryLink('Add from registry', '#/explore/images')]
      : [link('Explore images', '#/explore/images', 'button'), button('Register base image', () => registerBase(), 'primary')]),
  table(['Base image', 'Platforms'], state.bases.filter(isVisible).map(item => ({
    id: item.id, name: item.name,
    search: item.name + ' ' + item.reference + ' ' + item.platforms.join(' '),
    columns: [[link(item.name, directions('bases', item.id)), node('small', {}, shortReference(item.reference))],
      item.platforms.join(', ')]
  })), 'Search base images', 'bases'));
}

async function dependencyRules(afterSave) {
  const rules = await api('/dependency-source-rules');
  const entries = node('div', { class: 'stack' });
  const rows = new Set();
  function add(rule) {
    const pattern = node('input', { value: rule?.pattern ?? '', placeholder: 'Contoso.*', required: true, spellcheck: false });
    const sources = state.sources.filter(item => !item.archived || item.id === rule?.sourceId);
    if (rule?.sourceId === zero) sources.unshift(sourceById(zero));
    const source = node('select', { required: true }, new Option('Choose a source', ''),
      sources.map(item => new Option(item.name + (item.archived ? ' (in Trash)' : ''), item.id)));
    source.value = rule?.sourceId ?? '';
    const row = { pattern, source };
    rows.add(row);
    const fields = node('div', { class: 'pills rule-row' }, label('Package ID or prefix', pattern), label('Trusted source', source),
      button('Remove rule', () => { rows.delete(row); fields.remove(); }));
    entries.append(fields);
    return pattern;
  }
  for (const rule of rules) add(rule);
  task('Set trusted dependency sources', [
    p('Route internal packages to their private feed with a pattern like Contoso.*. Use * for your default feed. Rules apply to new resolutions across this workspace.', 'hint'),
    entries, button('Add source rule', () => add().focus())
  ], 'Save source rules', async () => {
    await api('/dependency-source-rules', [...rows].map(row => ({ sourceId: row.source.value, pattern: row.pattern.value })));
    afterSave?.();
    notice('Trusted dependency sources saved.');
  });
}

function createSource() {
  const name = node('input', { required: true, maxlength: 60, placeholder: 'For example, Product features' });
  task('Create an upload source', [
    p('Group exact NuGet archives you want to make available to recipes.', 'hint'),
    label('Package source name', name)
  ], 'Create source', async () => {
    const source = await api('/package-sources', { name: name.value });
    await navigate(directions('sources', source.id));
  });
}

function credentialFields() {
  const username = node('input', { maxlength: 255, autocomplete: 'off', required: true });
  const secret = node('input', { type: 'password', autocomplete: 'new-password', required: true });
  return {
    fields: node('div', { class: 'stack' }, label('Feed username', username),
      label('Password or read token', secret, 'Use the feed provider’s NuGet download credentials.')),
    value: () => ({ username: username.value, secret: secret.value })
  };
}

function connectHostedFeed() {
  const name = node('input', { required: true, maxlength: 60, placeholder: 'For example, Product features' });
  const providers = {
    'Azure Artifacts': ['https://pkgs.dev.azure.com/org/project/_packaging/feed/nuget/v3/index.json',
      'In Azure Artifacts, choose Connect to feed → dotnet. Paste the source URL and use a token with Packaging Read access.'],
    'Feedz': ['https://f.feedz.io/organization/repository/nuget/index.json',
      'Copy the NuGet v3 URL from Connect in your Feedz repository. Use a token with package read access.'],
    'GitHub Packages': ['https://nuget.pkg.github.com/owner/index.json',
      'Use your GitHub username and a classic personal access token with read:packages access.']
  };
  const endpoints = state.settings.approvedFeeds ?? [];
  const provider = node('select', { required: true }, new Option('Choose a feed', ''),
    ...(state.settings.privateFeeds ? Object.keys(providers).map(key => new Option(key + ' · Private', key)) : []),
    endpoints.map(endpoint => new Option(endpoint === nuget ? 'NuGet.org' : endpoint, endpoint)));
  const url = node('input', { type: 'url', required: true, maxlength: 2048, spellcheck: false, autocomplete: 'off' });
  const hint = p('', 'hint');
  const custom = node('div', { class: 'stack' }, label('NuGet v3 index URL', url), hint);
  const credentials = credentialFields();
  const auth = node('input', { type: 'checkbox' });
  const optional = node('label', { class: 'check' }, auth, 'This feed requires sign-in');
  const vault = p('Studio keeps credentials in Azure Key Vault. Workspace members can download packages included in builds and backups.', 'hint');
  const details = node('div', { class: 'stack' }, custom, label('Package source name', name), optional, credentials.fields, vault);
  function showFields() {
    const privateFeed = !!providers[provider.value];
    details.hidden = name.disabled = !provider.value;
    custom.hidden = url.disabled = !privateFeed;
    optional.hidden = privateFeed || !state.settings.feedOwner;
    const required = privateFeed || auth.checked;
    credentials.fields.hidden = vault.hidden = !required;
    for (const input of credentials.fields.querySelectorAll('input')) input.disabled = !required;
  }
  provider.addEventListener('change', () => {
    url.value = '';
    auth.checked = false;
    for (const input of credentials.fields.querySelectorAll('input')) input.value = '';
    if (providers[provider.value]) [url.placeholder, hint.textContent] = providers[provider.value];
    name.value = provider.value === nuget ? 'NuGet.org' : '';
    showFields();
  });
  auth.addEventListener('change', showFields);
  showFields();
  task('Connect a NuGet feed', [label('Feed provider', provider), details], 'Verify and connect', async () => {
    const selected = providers[provider.value];
    const location = selected ? url.value.trim() : provider.value;
    if (selected && new URL(location).origin !== new URL(selected[0]).origin)
      throw new Error('Use the NuGet v3 URL from ' + provider.value + '.');
    const source = await api('/package-sources', { name: name.value, kind: 'NuGet', location,
      protocol: 3, credentials: selected || auth.checked ? credentials.value() : null });
    await navigate(directions('sources', source.id), 'Feed connected. Set trusted dependency sources before resolving across feeds.');
  });
}

function connectFeed() {
  if (cloudWorkspace) return connectHostedFeed();
  const name = node('input', { required: true, maxlength: 60, placeholder: 'For example, NuGet.org' });
  const url = node('input', { type: 'url', required: true, maxlength: 2048, placeholder: 'https://api.nuget.org/v3/index.json', spellcheck: false });
  const protocol = node('select', {}, new Option('NuGet v3', '3'), new Option('NuGet v2 (legacy)', '2'));
  const requiresAuth = node('input', { type: 'checkbox' });
  const credentials = credentialFields();
  function updateAuth() {
    credentials.fields.hidden = !requiresAuth.checked;
    for (const input of credentials.fields.querySelectorAll('input')) input.disabled = !requiresAuth.checked;
  }
  requiresAuth.addEventListener('change', updateAuth);
  updateAuth();
  task('Connect a NuGet feed', [
    label('Package source name', name), label('Feed URL', url), label('Protocol', protocol),
    node('label', { class: 'check' }, requiresAuth, 'This feed requires sign-in'), credentials.fields
  ], 'Connect feed', async () => {
    const source = await api('/package-sources', { name: name.value, kind: 'NuGet', location: url.value,
      protocol: Number(protocol.value), credentials: requiresAuth.checked ? credentials.value() : null });
    await navigate(directions('sources', source.id));
  });
}

function connectFolder() {
  if (!cloudWorkspace) chooseFolder({ api, node, button, p, label, task, navigate });
}

function updateCredentials(source) {
  const credentials = credentialFields();
  task('Update feed credentials', [p(source.location, 'hint'), credentials.fields], 'Save credentials', async () => {
    await api('/package-sources/' + source.id + '/credentials', credentials.value());
    await route();
    notice('Feed credentials updated.');
  });
}

function addArchive(source) {
  const file = node('input', { type: 'file', accept: '.nupkg', required: true });
  task('Add a NuGet package archive', [
    p('Upload the version you want recipes to bake. Existing package versions keep their original bytes.', 'hint'),
    label('Package archive', file)
  ], 'Add archive', async () => {
    const archive = file.files[0];
    if (!archive || !archive.name.toLowerCase().endsWith('.nupkg')) throw new Error('Choose a .nupkg archive.');
    await api('/package-sources/' + source.id + '/packages', archive);
    await route();
    notice('Package archive added. It is now available when creating a recipe.');
  });
}

function sourcesPage(id) {
  if (id) {
    const source = state.sources.find(entry => entry.id === id);
    if (!source) throw new Error('This package source could not be found.');
    const canManage = !cloudWorkspace || state.settings.feedOwner;
    const ownerOnly = source.authenticated && !canManage;
    view.replaceChildren(...[heading(source.name, source.archived ? 'This package source is in Trash.' : 'Browse available packages and start a recipe from this source.',
      [
        source.kind === 'Offline' && !source.builtIn && !source.archived ? button('Add package archive', () => addArchive(source)) : null,
        canManage && !source.archived && source.kind === 'NuGet' && source.location.startsWith('https://')
          ? button('Update credentials', () => updateCredentials(source)) : null,
        cloudWorkspace && canManage && source.authenticated && !source.archived
          ? button('Disconnect feed', () => task('Disconnect ' + source.name, [
            p('This removes saved access to this feed. Existing package archives, reviews and builds stay in the workspace.'),
            p('Choose Update credentials to reconnect.', 'hint')
          ], 'Disconnect feed', async () => {
            await api('/package-sources/' + id + '/disconnect', {});
            await navigate('#/sources', 'Feed disconnected. Revoke the read token at your provider when it is no longer needed.');
          })) : null,
        !ownerOnly && !source.archived && state.settings.templates.manual ? primaryLink('Use in a recipe', directions('recipes', 'new') + '?source=' + id) : null,
        ownerOnly ? null : button(source.archived ? 'Restore package source' : 'Delete package source',
          () => archiveTask('sources', id, source.name, source.archived))
      ]),
    source.location && (source.kind !== 'Folder' || source.archived) ? panel('Connection', definitions([['Type', sourceType(source)], ['Location', node('code', {}, source.location)]], 'source-connection')) : null,
    ownerOnly ? p('Ask a workspace owner to browse this private feed or update its credentials.', 'hint') :
      source.archived ? null : panel('Packages',
      link('Explore packages', '#/explore/packages?source=' + source.id), browsePackages(source))].filter(Boolean));
    return;
  }
  view.replaceChildren(heading('Package sources', cloudWorkspace
    ? 'Connect a NuGet feed or upload package archives.'
    : 'Connect remote feeds, browse mounted folders, or group uploaded NuGet archives.',
    [button('Set trusted dependency sources', () => dependencyRules().catch(showError)), button('Create upload source', createSource),
      cloudWorkspace ? null : button('Connect folder', connectFolder), button('Connect NuGet feed', connectFeed, 'primary')]),
  table(['Package source', 'Type'], state.sources.filter(isVisible).map(item => ({
    id: item.id, name: item.name,
    search: item.name,
    columns: [[link(item.name, directions('sources', item.id)), item.location ? node('small', {}, item.location) : null],
      sourceType(item)]
  })), 'Search package sources', 'sources'));
}

function runtimePanel(build, token) {
  const check = build.runtimeValidation;
  if (!state.settings.runtimeValidation)
    return check ? panel('Runtime validation', status(check.status), p(check.message ?? formatTime(check.updatedAt), 'hint')) : null;
  const run = button(check ? 'Run again' : 'Validate runtime', async () => {
    run.disabled = true;
    try {
      await api('/builds/' + build.id + '/validate-runtime', {});
      if (pageChange === token) await route();
    } catch (error) {
      if (pageChange === token) {
        run.disabled = false;
        showError(error);
      }
    }
  });
  return panel('Runtime validation', p('Optional. Run the trusted ' + targetName(app.readinessTarget) + ' image without network access using temporary development settings. This checks startup and readiness only.', 'hint'),
    check ? node('div', { class: 'pills action-foot', role: 'status' }, status(check.status),
      p(check.message ?? (check.status === 'Queued' ? 'Waiting for the worker…' : 'Checking application readiness…')),
      p(formatTime(check.updatedAt), 'hint')) : null,
    build.archived || validating(build) || publishing(build) ? null : node('div', { class: 'actions action-foot' }, run));
}

function buildPage(id, token, compareWith) {
  if (!id) {
    view.replaceChildren(heading('Builds', 'Track progress or select two verified builds of the same recipe to compare them.',
      [primaryLink('Choose a recipe', directions('recipes'))]),
    table(['Recipe', 'Started', 'Platform', 'Status'], state.builds.filter(isVisible).map(build => ({
      build, id: build.id, name: build.edition.name + ' · ' + formatTime(build.createdAt),
      search: [build.id, build.receipt?.lockSha256, build.edition.name, build.status, recipePlatforms(build.edition), build.runtimeValidation?.status, build.push?.status].join(' '),
      columns: [[link(build.edition.name, directions('builds', build.id)), node('small', {}, build.id.slice(0, 8))], formatTime(build.createdAt),
        recipePlatforms(build.edition), [status(build.status), build.runtimeValidation
          ? node('small', {}, 'Runtime · ' + build.runtimeValidation.status) : null,
          build.push ? node('small', {}, 'Push · ' + build.push.status) : null]]
    })), 'Search builds', 'builds'));
    if (state.builds.some(build => !build.archived && activeBuild(build))) scheduleBuildRefresh(token);
    return;
  }
  const build = state.builds.find(item => item.id === id);
  if (!build) throw new Error('This build could not be found.');
  breadcrumbs('builds', build.edition.name);
  const phase = buildPhase(build);
  const output = buildOutput({ node, button, view }, build);
  const targets = build.receipt?.targets ?? [];
  const { application, source } = build.receipt ?? {};
  const image = targets[0];
  const targetLabel = target => build.edition.composition && build.edition.composition.preset === app?.preset && app?.targets[target.name]
    ? targetName(target.name) : target.name.charAt(0).toUpperCase() + target.name.slice(1);
  const actions = image && !build.archived ? [
    primaryLink('Download CI bundle', apiRoot + '/builds/' + id + '/downloads/bundle'),
    ...targets.map(target => link(targets.length === 1 ? 'OCI archive' : targetLabel(target) + ' OCI',
      apiRoot + '/builds/' + id + '/downloads/oci' + (targets.length === 1 ? '' : '-' + target.name), 'button'))
  ] : [];
  const publishUi = cloudWorkspace && targets.length > 1
    ? { ...registryUi, displayTarget: name => targetLabel({ name }) } : registryUi;
  if (state.settings.registryPublishing && build.status === 'Verified' && image && !build.archived && !activeBuild(build)) {
    const retry = ['Failed', 'Interrupted'].includes(build.push?.status);
    actions.push(button(retry ? 'Retry push' : 'Push to registry', () =>
      choosePush(publishUi, build.edition.name, targets.map(t => t.name), async input => {
        await api('/builds/' + id + '/push', input);
        if (pageChange === token) await route();
      }, build.push ?? null)));
  }
  if (!publishing(build)) actions.push(button(build.archived ? 'Restore build' : 'Delete build',
    () => archiveTask('builds', id, build.edition.name + ' build · ' + formatTime(build.createdAt), build.archived)));
  view.replaceChildren(...[heading(build.edition.name + ' build',
    (build.archived ? 'In Trash · ' : '') + 'Started ' + formatTime(build.createdAt), actions),
    panel('Build status', node('div', { class: 'pills action-foot' }, status(build.status), phase ? p(phase) : null, elapsed(build) ? p(elapsed(build), 'hint') : null,
      build.target ? node('code', {}, build.target) : null),
    build.failure ? p([build.failure.category, build.failure.diagnostic].join(' · '), 'form-error') : null,
    build.status === 'Failed' && !build.archived && state.recipes.some(recipe => recipe.id === build.edition.id)
      ? p('Check the last step below. Open the recipe to correct its inputs or retry from Review build.', 'hint') : null,
    image && !build.archived ? p('Download the OCI ' + (targets.length === 1 ? 'archive' : 'archives') +
      ' to use this build. The CI bundle is for replay.' + (build.push || !state.settings.registryPublishing ? '' : ' Publishing is optional.'), 'hint') : null,
    build.status === 'Interrupted' ? p('The worker restarted. Start a new build from the recipe.', 'hint') : null,
    output.details,
    compareBuilds({ ...registryUi, formatTime, link }, build, compareWith),
    image ? receiptDetails({ ...registryUi, definitions }, build.receipt) : null,
    node('div', { class: 'actions action-foot' }, state.settings.applicationLibrary && build.applicationKey && build.applicationKey !== state.settings.applicationKey
      ? link('Open recipe in its application', openApplication(build.applicationKey, directions('recipes', build.edition.id)))
      : state.recipes.some(recipe => recipe.id === build.edition.id)
        ? link('Open recipe', directions('recipes', build.edition.id))
        : state.settings.applicationLibrary ? link('Find the original application', '#/applications') : p('The recipe was permanently deleted.', 'hint'))),
    application || source ? panel('Build record', definitions([
      ...(application ? [['Application ID', application.id], ['Version', application.version],
        ['Content hash', node('code', {}, application.contentSha256)]] : []),
      ...(source ? [['Git repository', source.repository], ['Git commit', node('code', {}, source.revision)]] : [])
    ]), application ? p('The content hash identifies the base images, build contexts and packages used across all images.', 'hint') : null) : null,
    image && build.requirementsDigest && !build.archived ? panel('Application requirements',
      p('Deployment pending · Bind the logical connections in your deployment tool. The CI bundle includes the same file.', 'hint'),
      link('Download application-requirements.json', apiRoot + '/builds/' + id + '/downloads/requirements', 'button')) : null,
    build.push ? pushPanel(publishUi, build.push) : null,
    build.status === 'Verified' && app?.readinessTarget && build.edition.composition?.preset === app.preset &&
      targets.some(t => t.name === app.readinessTarget) && (!build.archived || build.runtimeValidation) ? runtimePanel(build, token) : null,
    ...targets.map(target => panel(targets.length === 1 ? 'Verified OCI image' :
      targetLabel(target) + ' image',
      definitions([['Archive', target.archive], ['Platform', target.platform],
        ['Manifest digest', node('code', {}, target.imageManifestDigest)],
        [build.requirementsDigest && !target.packages.length ? 'Additional packages' : 'Baked packages', node('details', {}, node('summary', {}, target.packages.length + ' packages'),
          node('div', { class: 'pilot-list' }, target.packages.map(item => p(item.id + ' ' + item.version))))]]))),
    image ? (build.archived ? p('Restore this build to download its artifacts.', 'hint') : node('div', { class: 'actions panel' },
        link('Download lock', apiRoot + '/builds/' + id + '/downloads/lock', 'button'),
        link('Download receipt', apiRoot + '/builds/' + id + '/downloads/receipt', 'button'),
        state.settings.gitRecipes && build.status === 'Verified'
          ? link('Save recipe to Git', '#/repositories?build=' + encodeURIComponent(id), 'button') : null)) : null,
    ...recipeImages(build.edition).filter(i => i.startup).map(i => panel(
      build.edition.imageName ? (i.imageName ?? i.name) + ' · Startup packages' : 'Startup packages',
      p('Nuplane downloads these packages when the app starts. Supply the listed credential variables at deployment.', 'hint'),
      definitions(i.startup.feeds.map(feed => {
        const packages = i.startup.packages.filter(item => item.sourceId === feed.id)
          .map(item => item.id + ' ' + item.version).join(', ');
        return [feed.name, [packages || 'Dependencies only',
          feed.credentialVariable ? node('code', {}, ' ' + feed.credentialVariable) : null]];
      })))),
    image && !build.archived && build.status === 'Verified' ? replayPanel({ ...registryUi, link }, build) : null
  ].filter(Boolean));
  output.restore();
  if (activeBuild(build)) scheduleBuildRefresh(token, id);
}

function scheduleBuildRefresh(token, id) {
  const previous = buildSignature(id, state.builds);
  refreshTimer = setTimeout(async () => {
    try {
      const current = id ? [await api('/builds/' + id)] : await api('/builds');
      if (pageChange !== token) return;
      const editingListSearch = !id && document.activeElement?.matches('input[type="search"]');
      if (buildSignature(id, current) === previous || element('task-dialog').open || editingListSearch)
        return scheduleBuildRefresh(token, id);
      if (!id) return await route();
      state.builds = current;
      buildPage(id, token);
    } catch (error) {
      if (pageChange !== token) return;
      showError(error);
      scheduleBuildRefresh(token, id);
    }
  }, 1400);
}

function buildSignature(id, builds) {
  return builds.filter(build => !id || build.id === id)
    .map(build => [build.id, build.status, build.phase, build.target, build.archived, id && build.output?.length, id && build.output?.at(-1)?.at, build.runtimeValidation?.status, build.push?.status, build.push?.images.filter(i => i.digest).length].join('/')).join('|');
}

function backupsPage() {
  const file = node('input', { type: 'file', accept: '.zip,application/zip', required: true });
  const submit = node('button', { type: 'submit', disabled: true }, 'Import backup');
  const error = node('p', { class: 'form-error', role: 'alert' });
  const result = node('div', { class: 'backup-summary stack', 'aria-live': 'polite', hidden: true });
  const form = node('form', { class: 'stack' }, label('Workspace backup ZIP', file),
    node('div', { class: 'actions' }, submit), error);

  file.addEventListener('change', () => {
    submit.disabled = !file.files.length;
    submit.classList.toggle('primary', !submit.disabled);
    error.textContent = '';
    result.hidden = true;
  });
  form.addEventListener('submit', async event => {
    event.preventDefault();
    const backup = file.files[0];
    if (!backup || submit.disabled) return;
    if (backup.size > 2 * 1024 ** 3) {
      error.textContent = 'Choose a workspace backup up to 2 GiB.';
      return;
    }
    submit.disabled = file.disabled = true;
    submit.textContent = 'Importing…';
    error.textContent = '';
    result.hidden = true;
    try {
      const imported = await api('/workspace-backup', backup);
      file.value = '';
      const counts = [
        [imported.presets, 'local preset'],
        [imported.contributions, 'contribution', 'contributions'],
        [imported.hostMappings, 'host mapping', 'host mappings'],
        [imported.capabilities, 'local capability', 'local capabilities'],
        [imported.recipes, 'recipe'],
        [imported.sources, 'package source'],
        [imported.bases, 'base image'],
        [imported.hostDefinitions, 'host definition'],
        [imported.archives, 'package archive']
      ].filter(([count]) => count).map(([count, label, plural]) => count + ' ' + (count === 1 ? label : plural ?? label + 's'));
      const messages = [node('h3', {}, 'Import complete'),
        p(counts.length ? `Added ${new Intl.ListFormat('en').format(counts)}.` : 'This backup added no new items.')];
      if (imported.copies) messages.push(p('Studio marked copies of conflicting items as imported.', 'hint'));
      if (imported.keptSourceRules) messages.push(p('This workspace kept its existing trusted dependency source rules.', 'hint'));
      if (imported.credentialsRequired) messages.push(p('Update credentials for the imported private package sources.', 'hint'));
      messages.push(node('div', { class: 'actions' },
        imported.presets ? link('Open presets', directions('presets')) : null,
        imported.capabilities ? link('Open capabilities', directions('capabilities')) : null,
        imported.contributions ? link('Open contributions', directions('contributions')) : null,
        imported.hostDefinitions ? link('Open host definitions', directions('hosts')) : null,
        imported.hostMappings ? link('Open host mappings', directions('mappings')) : null,
        imported.recipes || !counts.length ? link('Open recipes', directions('recipes')) : null,
        imported.sources || !counts.length ? link('Open package sources', directions('sources')) : null,
        imported.bases ? link('Open base images', directions('bases')) : null));
      result.replaceChildren(...messages);
      result.hidden = false;
    } catch (failure) {
      error.textContent = failure.message;
    } finally {
      file.disabled = false;
      submit.disabled = !file.files.length;
      submit.textContent = 'Import backup';
    }
  });

  view.replaceChildren(heading('Workspace backups', state.settings.applicationLibrary
    ? 'Back up shared workspace resources and recipes for the selected application. Download each application bundle separately from Applications.'
    : 'Save the configuration of this workspace and restore it here or on another Studio instance.'),
    panel(state.settings.applicationLibrary ? 'Export selected configuration' : 'Export this workspace', p('The ZIP contains local capabilities, contributions, host mappings, presets, recipes, base image pins, host definitions, package sources, saved source rules, and stored package archives for approved recipes and managed sources.', 'hint'),
      p('Keep the ZIP private if it contains private packages. Credentials, mounted folders, and build history stay in the original environment.', 'hint'),
      node('div', { class: 'actions action-foot' }, primaryLink('Download workspace backup', apiUrl('/workspace-backup')))),
    panel('Import a workspace backup', p('Studio keeps existing items. Conflicting preset versions stop the import. Reconnect private feeds and remount local folders where needed.', 'hint'), form, result));
}

async function loadWorkspace(buildId) {
  // Older cloud hosts and the local worker still expose separate resources.
  if (!workspaceSummary) {
    const [settings, recipes, bases, sources, builds] = await Promise.all([
      api('/settings'), api('/editions'), api('/bases'), api('/package-sources'),
      buildId ? api('/builds/' + buildId).then(build => [build]) : api('/builds')
    ]);
    return { settings, recipes, bases, sources, builds };
  }
  const path = '/workspace-summary' + (buildId ? '?buildId=' + encodeURIComponent(buildId) : '');
  if (opening?.path === path) return opening.promise;
  opening?.controller.abort();
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 30000);
  const promise = api(path, undefined, controller.signal).catch(error => {
    if (controller.signal.aborted) throw new Error('Opening the workspace took too long. Try again or choose another workspace.');
    throw error;
  }).finally(() => {
    clearTimeout(timeout);
    if (opening?.controller === controller) opening = null;
  });
  opening = { path, promise, controller };
  return promise;
}

async function chooseLibraryApplication(section, token) {
  breadcrumbs(section);
  const title = sections[section];
  const page = node('section', { class: 'panel stack', 'aria-live': 'polite' }, p('Finding installed applications…'));
  view.replaceChildren(heading(title, 'Choose an application to open its ' + title.toLowerCase() + '.'), page);
  const { applications } = await api('/applications', undefined, AbortSignal.timeout(30000));
  if (pageChange !== token) return;
  const choices = applications.filter(item => !item.archived);
  page.replaceChildren(...choices.map(({ key, summary }) =>
    link(summary.name + ' · v' + summary.version, openApplication(key, location.hash), 'button')),
    ...(choices.length ? [] : [p('No active applications yet. Import a bundle or create an application to get started.')]),
    link('Manage applications', '#/applications'));
}

async function route() {
  clearTimeout(refreshTimer);
  const click = beginRoute();
  const token = ++pageChange;
  const legacy = location.hash.startsWith('#edition-');
  const locationPath = legacy ? '/recipes/' + location.hash.slice('#edition-'.length) : location.hash.slice(1) || '/recipes';
  const locationUrl = new URL(locationPath, location.origin);
  const [, requested, id] = locationUrl.pathname.split('/');
  if (cloudWorkspace && requested && !cloudSections.has(requested)) return navigate('#/recipes');
  const section = Object.hasOwn(sections, requested) ? requested : 'recipes';
  const timing = section === 'recipes' && id && id !== 'new' &&
    (!locationUrl.search || locationUrl.searchParams.has('upgrade'))
    ? recipeTiming(locationUrl.search ? 'upgrade' : 'recipe', click) : null;
  try {
    // Reuse only the read-only information already shown in this list. Always
    // refresh membership and workspace state before exposing any actions.
    if (timing && !locationUrl.search && click?.list) {
      const row = state.recipes.find(item => item.id === id && !item.archived);
      if (row?.composition && app && row.composition.preset === app.preset) {
        breadcrumbs(section, row.name);
        view.replaceChildren(node('div', { class: 'journey' },
          heading(row.name, app.name),
          node('div', { class: 'overview-actions', role: 'status' }, 'Showing the last loaded selections. Refreshing recipe…'),
          panel('Capabilities', p(selectedCapabilities(row.composition), 'hint'))));
        window.scrollTo(0, 0);
        timing.record('preview');
      }
    }
    const workspaceStart = performance.now();
    if (cloudWorkspace && !state.settings) {
      breadcrumbs(section);
      element('connection').textContent = 'Loading workspace';
      view.replaceChildren(node('p', { role: 'status' }, 'Opening ' + sections[section] + ' in ' + cloudWorkspace.name + '…'));
    }
    const { settings, recipes, bases, sources, builds } = await loadWorkspace(section === 'builds' && id);
    if (pageChange !== token) return;
    timing?.record('workspace', workspaceStart);
    Object.assign(state, { settings, recipes, bases, sources, builds });
    for (const [section, enabled] of [['hosts', settings.applicationBundles], ['applications', settings.applicationBundles || settings.applicationLibrary], ['templates', settings.templates.canManage], ['repositories', settings.gitRecipes], ['registries', settings.registryPublishing || settings.registryBases]]) {
      const entry = document.querySelector('#navigation [data-section="' + section + '"]');
      if (entry) entry.hidden = !enabled;
    }
    if (cloudWorkspace && ((section === 'repositories' && !settings.gitRecipes) ||
        (section === 'registries' && !settings.registryPublishing && !settings.registryBases))) return navigate('#/recipes');
    if (cloudWorkspace) {
      const library = document.querySelector('[data-section="applications"]');
      const canChooseApplication = settings.applicationLibrary && settings.applicationOwner;
      for (const section of applicationSections)
        document.querySelector('[data-section="' + section + '"]').hidden = !canChooseApplication;
      for (const group of document.querySelectorAll('.nav-group'))
        group.hidden = !group.querySelector('a:not([hidden])');
      if (settings.applicationLibrary) {
        sections.applications = 'Applications';
        library.lastChild.textContent = 'Applications';
        element('workspace-name').after(library);
        let selected = element('application-selection');
        if (!selected) {
          selected = link('', '#/applications', 'application-selection');
          selected.id = 'application-selection';
          library.after(selected);
        }
        selected.textContent = settings.applicationLabel || settings.application?.name || 'Base images & packages';
        selected.title = 'Switch application';
      }
      if (applicationSections.includes(section) && !canChooseApplication) return navigate('#/recipes');
      if (applicationSections.includes(section) && !settings.customApplication) {
        useApplication(settings.application);
        connection(true);
        return await chooseLibraryApplication(section, token);
      }
    }
    useApplication(settings.application);
    connection(true);
    if (section === 'hosts') {
      if (!settings.applicationBundles) return navigate('#/recipes');
      return await hostDefinitions({ ...registryUi, link, primaryLink, table, definitions, breadcrumbs, archiveTask, browsePackages },
        () => token === pageChange, id, locationUrl.searchParams);
    }
    if (section === 'applications') {
      if (!settings.applicationBundles && !settings.applicationLibrary) return navigate('#/recipes');
      breadcrumbs(section, id === 'upgrades' ? 'Catalog upgrades' : id === 'new' ? 'Create bundle' : id === 'create' ? 'Create application' : id === 'design' ? 'Design application' : null);
      return await applicationBundles({ ...registryUi, link, primaryLink, browsePackages, definitions,
        from: locationUrl.searchParams.get('from'), requestedHost: locationUrl.searchParams.get('host') }, () => token === pageChange, id);
    }
    if (section === 'templates') {
      if (!settings.templates.canManage) return navigate('#/recipes');
      const preview = id === 'preview';
      breadcrumbs(section, preview ? 'Preview' : null);
      const ui = { ...registryUi, link, notice };
      const current = () => pageChange === token;
      return preview ? await previewTemplates(ui, current) : await templatesPage(ui, locationUrl.searchParams, current);
    }
    if (section === 'explore') {
      breadcrumbs(section, ({ foundations: 'Foundations', images: 'Images', packages: 'Packages', features: 'Features',
        capabilities: 'Capabilities' })[id] ?? (app && cloudWorkspace ? 'Foundations' : 'Images'));
      return await explorePage({ ...registryUi, link, primaryLink, definitions, state, browsePackages, registerBase,
        connectFeed, connectFolder, cloud: !!cloudWorkspace, zero, sourceType }, id, locationUrl.searchParams);
    }
    if (!app && (['inspect', 'contributions', 'mappings', 'catalogs', 'pairs'].includes(requested) ||
        ['capabilities', 'presets'].includes(section) && id))
      return view.replaceChildren(heading('Application profile unavailable', 'Install an application to use its catalog.',
        [link('Choose a starting point', '#/recipes/new', 'button'), settings.applicationLibrary || settings.applicationBundles
          ? primaryLink('Applications', '#/applications') : null]));
    if (cloudWorkspace && !settings.customApplication && requested === 'inspect' && id !== app?.baseline && id !== app?.reference)
      return navigate('#/explore');
    if (section === 'catalogs') {
      breadcrumbs(section, id === 'publish' ? 'Publish' : id === 'review' ? 'Review import' : null);
      return sharedCatalogs({ node, state, view, heading, api, panel, button, link, p, label, definitions, navigate }, id, locationUrl.searchParams);
    }
    if (section === 'contributions') {
      breadcrumbs('contributions', id === 'new' ? 'Create contribution' : null);
      return await contributionsPage({ node, p, button, panel, definitions, view, api, heading, link, primaryLink, label, navigate, state },
        id === 'new', locationUrl.searchParams);
    }
    if (section === 'mappings' || section === 'capabilities' && id === 'mappings') {
      breadcrumbs('mappings');
      return await hostMappings({ node, p, button, panel, definitions, view, api, heading, link, primaryLink, label, navigate },
        locationUrl.searchParams);
    }
    if (section === 'capabilities' && id === 'new') {
      breadcrumbs('capabilities', 'Create capability');
      return capabilityEditor({ node, p, button, panel, definitions, view, api, heading, link, label, navigate },
        locationUrl.searchParams.get('from') === app.reference, locationUrl.searchParams.get('use'));
    }
    if (requested === 'inspect' && id === 'authored') {
      const authored = (await api('/capabilities')).find(c => capabilityKey(c) === locationUrl.searchParams.get('key'));
      if (pageChange !== token) return;
      breadcrumbs('capabilities', authored?.title);
      if (!authored) return view.replaceChildren(heading('Capability unavailable', 'Choose a saved local version.'));
      return inspectComposition({ node, p, button, definitions, view, api }, 'authored', { params: locationUrl.searchParams, authored });
    }
    if (requested === 'inspect' && id === 'local') {
      const local = (await api('/presets')).find(p => p.key === locationUrl.searchParams.get('key'));
      if (pageChange !== token) return;
      breadcrumbs('presets', local?.definition.name);
      if (!local) return view.replaceChildren(heading('Preset unavailable', 'Import this version in Application presets.'));
      return inspectComposition({ node, p, button, definitions, view, api }, 'local', { params: locationUrl.searchParams, local });
    }
    if (section === 'presets' && (id === 'derive' || id === 'new')) {
      breadcrumbs('presets', id === 'new' ? 'Create preset' : 'Derive preset');
      const query = locationUrl.searchParams;
      const start = new URLSearchParams();
      if (query.has('capability')) start.set('capability', query.get('capability'));
      return await recipePage('new', id === 'new' ? start : query, token, id);
    }
    if (requested === 'inspect' && (id === app?.baseline || id === app?.reference)) {
      breadcrumbs(cloudWorkspace ? 'explore' : id === app.baseline ? 'presets' : 'capabilities', id === app.baseline ? app.name : app.title);
      return inspectComposition({ node, p, button, definitions, view, api }, id, { params: locationUrl.searchParams });
    }
    const detail = id === 'new' ? 'Create recipe' : id && (
      section === 'recipes' ? recipes.find(item => item.id === id)?.name
        : section === 'bases' ? baseById(id)?.name
        : section === 'sources' ? sourceById(id)?.name : null
    );
    breadcrumbs(section, detail);
    if (section === 'presets' || section === 'capabilities')
      return catalogPage({ node, apiUrl, p, button, definitions, view, api, heading, link, primaryLink, label, task, state, navigate },
        section, sections[section]);
    if (section === 'repositories') return await repositoriesPage(
      { node, p, button, panel, definitions, view, api, apiRoot, heading, link, label, navigate, task, notice, state },
      id, () => pageChange === token, locationUrl.searchParams.get('build'));
    if (section === 'pairs') return await hostPairsPage(
      { node, p, button, panel, definitions, view, api, heading, link, primaryLink, navigate }, () => pageChange === token);
    if (section === 'recipes' && id) {
      await recipePage(id, locationUrl.searchParams, token, null, timing);
      if (timing && !view.querySelector('.journey')) timing.finish('unavailable');
    }
    else if (section === 'recipes') recipesPage();
    else if (section === 'bases') basesPage(id);
    else if (section === 'registries' && !settings.registryPublishing && !settings.registryBases)
      view.replaceChildren(heading('Registry publishing is disabled', 'Enable RIVETLINE_REGISTRY_PUBLISHING on the worker to manage registries.',
        [link('View base images', '#/bases', 'button')]));
    else if (section === 'registries') await registryPage(registryUi);
    else if (section === 'sources') sourcesPage(id);
    else if (section === 'backups') backupsPage();
    else if (section === 'trash') {
      const hosts = settings.applicationBundles ? await api('/host-definitions') : [];
      if (token === pageChange) trashPage(hosts);
    }
    else buildPage(id, token, locationUrl.searchParams.get('compare'));
  } catch (error) {
    if (pageChange !== token) return;
    timing?.finish('failed');
    if (!state.settings) connection(false);
    breadcrumbs(section);
    view.replaceChildren(heading('Workspace unavailable', error.message,
      [button('Try again', route, 'primary'), cloudWorkspace && location.search.includes('application=') ? link('Choose application', openApplication('generic', '#/applications'), 'button') : link('All recipes', directions('recipes'), 'button')]));
  }
}

const menu = element('menu-toggle');
function toggleMenu(open) {
  menu.setAttribute('aria-expanded', String(open));
  menu.textContent = open ? 'Close menu' : 'Menu';
}
menu.onclick = () => toggleMenu(menu.getAttribute('aria-expanded') !== 'true');
element('navigation').addEventListener('click', event => {
  if (event.target.closest('a')) toggleMenu(false);
});
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && menu.getAttribute('aria-expanded') === 'true') {
    toggleMenu(false);
    menu.focus();
  }
});
window.addEventListener('hashchange', event => {
  if (!canLeave()) {
    history.replaceState(history.state, '', event.oldURL);
    return;
  }
  toggleMenu(false);
  listState = { query: '', selected: new Set() };
  notice();
  // Initialization will open the latest hash once the workspace scope is known.
  if (apiRoot && !document.body.classList.contains('cloud-entry')) route();
});
initialize();


async function initialize() {
  try {
    const response = await fetch('/cloud');
    if (response.status === 404) {
      apiRoot = '/api';
      await route();
      return;
    }
    if (!response.ok) throw new Error('Studio could not open this workspace.');
    const session = await response.json();
    const invitation = /^#\/join\/([0-9a-f]{64})$/.exec(location.hash)?.[1];
    if (invitation) sessionStorage.setItem('rivetline-invite', invitation);
    workspaceSummary = session.workspaceSummary === true;
    if (session.signedIn) await openCloudWorkspace(session.suggestedWorkspaceName);
    else showCloudSignIn();
  } catch (error) {
    document.body.classList.add('cloud-entry');
    view.replaceChildren(heading('Studio unavailable', error.message),
      primaryLink('Try again', location.pathname + location.search));
  }
}

function showCloudSignIn() {
  document.body.classList.add('cloud-entry');
  const failed = new URLSearchParams(location.search).get('signin') === 'failed';
  view.replaceChildren(
    node('span', { class: 'status active' }, 'Preview'),
    heading('Rivetline Studio Cloud', 'Turn NuGet packages into a Docker image for your Nuplane and CShells application.'),
    ...(failed ? [node('p', { class: 'form-error', role: 'alert' }, 'Sign-in did not complete. Please try again.')] : []),
    node('div', { class: 'actions' }, primaryLink('Create an account', '/cloud/login?signup=true'),
      link('Sign in', '/cloud/login', 'button')),
    node('section', { class: 'panel quick-intro' }, node('h2', {}, 'Your first build'),
      node('ol', {}, [
        ['Choose a starting point', 'Try Hello with the bundled packages, or connect your own NuGet feed.'],
        ['Review your recipe', 'Check the base image, packages and startup settings before you build.'],
        ['Take the result with you', 'Download the verified image or repeat the build in your own pipeline.']
      ].map(([title, explanation]) => node('li', {}, node('strong', {}, title), p(explanation, 'hint'))))));
}

async function cloudRequest(path, body) {
  const request = body === undefined ? {} : {
    method: 'POST',
    headers: { 'X-Rivetline-Studio': '1', 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  };
  const response = await fetch('/cloud' + path, request);
  if (!response.ok) {
    const details = await response.json().catch(() => ({}));
    throw new Error(details.error || 'Studio could not complete this request.');
  }
  if (response.status !== 204) return response.json();
}

async function openCloudWorkspace(suggestedName) {
  const workspaces = await cloudRequest('/workspaces');
  const showWorkspaces = () => showCloudWorkspaces(workspaces, suggestedName);
  const selection = new URLSearchParams(location.search).get('workspace');
  const invitation = sessionStorage.getItem('rivetline-invite');
  cloudWorkspace = workspaces.find(item => item.id === selection) ?? (!selection ? workspaces[0] : null);
  const controls = element('cloud-controls');
  controls.hidden = false;
  const actions = [
    node('span', { class: 'status active' }, 'Preview'),
    button('Workspaces', () => { if (canLeave()) showWorkspaces(); }),
    button('Sign out', async () => {
      const release = confirmDeparture();
      if (!release) return;
      try {
        await cloudRequest('/logout', {});
        release();
        location.assign('/');
      } catch (error) {
        showError(error);
      }
    })
  ];
  controls.replaceChildren(...actions);
  if (invitation) {
    showWorkspaceInvitation(invitation);
    return;
  }
  if (!cloudWorkspace) {
    showWorkspaces();
    return;
  }
  for (const link of document.querySelectorAll('#navigation [data-section]'))
    if (!cloudSections.has(link.dataset.section)) link.remove();
  for (const group of document.querySelectorAll('.nav-group'))
    if (!group.querySelector('a')) group.remove();
  for (const label of document.querySelectorAll('#navigation .nav-label'))
    if (label.nextElementSibling?.matches('.nav-label')) label.remove();
  element('workspace-name').textContent = cloudWorkspace.name;
  if (cloudWorkspace.role === 'Owner') controls.append(button('Invite member', showWorkspaceInviteLink));
  apiRoot = '/api/w/' + cloudWorkspace.id;
  await route();
}

function showCloudWorkspaces(workspaces, suggestedName) {
  opening?.controller.abort();
  beginRoute();
  clearTimeout(refreshTimer);
  ++pageChange;
  document.body.classList.add('cloud-entry');
  const first = workspaces.length === 0;
  const name = node('input', { required: true, maxlength: '60', autocomplete: 'off',
    value: first ? suggestedName || 'My workspace' : '', placeholder: 'For example, Acme Engineering' });
  const create = node('button', { type: 'submit', class: 'primary' }, 'Create workspace');
  const error = node('p', { class: 'form-error', role: 'alert' });
  const form = node('form', { class: 'stack', onsubmit: async event => {
    event.preventDefault();
    create.disabled = true;
    error.textContent = '';
    try {
      const workspace = await cloudRequest('/workspaces', { name: name.value });
      location.assign('/?workspace=' + workspace.id + '#/recipes');
    } catch (failure) {
      error.textContent = failure.message;
      create.disabled = false;
    }
  } }, label('Workspace name', name, first
    ? 'Keep the suggested name or enter your own. People you invite will see it.'
    : 'Choose a name your team will recognize.'), node('div', { class: 'actions' }, create), error);
  const links = workspaces.map(workspace => node('li', {}, link(workspace.name, '/?workspace=' + workspace.id + '#/recipes')));
  view.replaceChildren(heading(first ? 'Create your first workspace' : 'Your workspaces',
    'A workspace keeps your recipes, package sources and builds together. You can create more for other teams or projects.'),
    ...(links.length ? [panel('Open a workspace', node('ul', { class: 'cloud-workspaces' }, links))] : []),
    first ? node('section', { class: 'panel' }, form) : panel('Create a workspace', form));
}


function showWorkspaceInvitation(invitation) {
  document.body.classList.add('cloud-entry');
  const error = node('p', { class: 'form-error', role: 'alert' });
  const join = button('Join workspace', async () => {
    join.disabled = true;
    try {
      const workspace = await cloudRequest('/workspaces/join', { code: invitation });
      sessionStorage.removeItem('rivetline-invite');
      location.assign('/?workspace=' + workspace.id + '#/recipes');
    } catch (failure) {
      error.textContent = failure.message;
      join.disabled = false;
    }
  }, 'primary');
  view.replaceChildren(heading('Join a workspace', 'Accept the invitation to see the workspace’s recipes, sources, and builds.'),
    node('div', { class: 'actions' }, join, button('Cancel', () => {
      sessionStorage.removeItem('rivetline-invite');
      location.assign('/');
    })), error);
}

function showWorkspaceInviteLink() {
  const box = node('input', { readonly: true });
  task('Invite a workspace member', [
    p('Create a single-use link that expires after 24 hours.', 'hint'),
    label('Invitation link', box)
  ], 'Create link', async () => {
    const { code } = await cloudRequest('/workspaces/' + cloudWorkspace.id + '/invite', {});
    box.value = location.origin + '/#/join/' + code;
    box.select();
    const copy = element('dialog-submit');
    copy.textContent = 'Copy link';
    submitTask = async () => {
      await navigator.clipboard.writeText(box.value);
      element('task-dialog').close();
      notice('Invitation link copied.');
    };
    return false;
  });
}
