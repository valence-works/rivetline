// The same frame is used by the profile planner and manual recipe editor.
// Moving between steps reuses the live controls so Back never saves a draft.
export function journey({ node, heading, view }, step, title, description, ...children) {
  const names = ['Starting point', 'Customize', 'Review'];
  const progress = step ? node('ol', { class: 'steps', 'aria-label': 'Create recipe' },
    names.map((name, i) => node('li', {
      'aria-current': step === i + 1 ? 'step' : null,
      class: i + 1 <= step ? 'reached' : ''
    }, node('span', { 'aria-hidden': 'true' }, i + 1 < step ? '✓' : String(i + 1)), name))) : null;
  const frame = node('div', { class: 'journey' }, progress, heading(title, description), ...children);
  view.replaceChildren(frame);
  const h1 = frame.querySelector('h1');
  h1.tabIndex = -1;
  h1.focus({ preventScroll: true });
  window.scrollTo(0, 0);
}

function startQuery(key) {
  const [type, id] = key.split(':');
  return (type === 'sample' ? 'preset' : type) + '=' + encodeURIComponent(id);
}

export function startingPoints(ui, { catalog, profile, resume, query, preview = false }) {
  const { node, link, p, navigate, view } = ui;
  let previous;
  if (resume) {
    for (const key of ['pair', 'preset', 'base']) {
      if (query.has(key)) {
        previous = key + '=' + encodeURIComponent(query.get(key));
        break;
      }
    }
    if (!previous && profile && !query.has('source') && !query.has('advanced'))
      previous = 'preset=' + encodeURIComponent(profile.preset);
  }
  const { items } = catalog;
  const preferred = items.find(item => startQuery(item.key) === previous) ?? items.find(item => item.recommended) ?? items[0];
  const options = items.map(item => {
    const { targets } = item;
    const radio = node('input', { type: 'radio', name: 'start', value: startQuery(item.key), checked: item === preferred });
    const art = node('div', { class: 'art' });
    // Only the built-in illustration contains markup. Template content is plain text.
    art.innerHTML = illustration(targets.length > 1);
    return node('label', { class: 'start-card' }, art,
      node('span', {}, node('span', {}, node('strong', {}, item.name),
        item.recommended ? node('span', { class: 'recommended' }, 'Recommended') : null),
        item.description ? node('span', {}, item.description) : null,
        node('small', {}, targets.length + (targets.length === 1 ? ' image' : ' images') + ' · ' + targets.join(' and '))), radio);
  });
  const manual = !catalog.manual ? null : preview ? p('Choose your own base image and packages', 'entity')
    : link('Choose your own base image and packages', '#/recipes/new?advanced=1');
  if (manual && resume && !previous) {
    manual.textContent = 'Continue with your own inputs';
    manual.onclick = event => { event.preventDefault(); resume(); };
  }
  const importLink = !preview && !profile && !resume && ui.bundles
    ? link(ui.library ? 'Choose or create an application' : 'Import an application bundle', '#/applications') : null;
  const form = node('form', { onsubmit: event => {
    event.preventDefault();
    if (preview) return;
    const selected = new FormData(event.currentTarget).get('start');
    if (resume && selected === previous) resume();
    else if (selected) navigate('#/recipes/new?' + selected);
  } }, node('fieldset', { class: 'starting-points', 'aria-label': 'Starting point' }, options),
  node('div', { class: 'stack' }, manual, importLink), node('div', { class: 'journey-actions' }, preview ? node('span', {}, 'Cancel') : link('Cancel', '#/recipes', 'text-action button'),
    node('button', { type: 'submit', class: 'primary', disabled: preview }, 'Continue', node('span', { 'aria-hidden': 'true' }, '  →'))));
  journey(ui, 1, 'What would you like to build?', 'Choose a starting point. You can customize it in the next step.',
    options.length ? form : node('div', { class: 'panel stack' }, p(catalog.manual ? 'Start with your own inputs.'
      : 'No templates are available. Ask your workspace owner to check the template inputs.'), manual, importLink,
      !preview && !catalog.manual ? link('Back to recipes', '#/recipes') : null));
  if (preview) view.prepend(node('div', { class: 'template-preview' }, node('span', {}, 'Template preview'), link('Back to templates', '#/templates', 'button')));
}

export function recipeActions({ node, button, duplicate, archiveTask }, recipe) {
  return node('details', { class: 'recipe-actions' }, node('summary', {}, 'More actions'),
    node('div', { class: 'actions' }, button('Create variant', () => duplicate(recipe)),
      button('Delete recipe', () => archiveTask('recipes', recipe.id, recipe.name, false))));
}

export function historyPanel({ node, panel, state, link, formatTime, directions, status, p }, recipe) {
  const recent = state.builds.filter(b => b.edition.id === recipe.id && !b.archived).slice(0, 5);
  return panel('Build history', recent.length ? node('div', {}, recent.map(b => node('div', { class: 'pills action-foot' },
    link(formatTime(b.createdAt), directions('builds', b.id)), status(b.status),
    b.runtimeValidation ? node('small', { class: 'hint' }, 'Runtime · ' + b.runtimeValidation.status) : null)))
    : p('Your first build will appear here.', 'hint'));
}

export const illustration = pair => '<svg viewBox="0 0 104 82" aria-hidden="true" fill="none" stroke="var(--mint)" stroke-width="1.6" stroke-linejoin="round" stroke-linecap="round">'+(pair?'<rect x="36" y="12" width="60" height="45" rx="5" fill="var(--paper)"/><path d="M37 22h58 M43 17h1m4 0h1m4 0h1 M64 32h21m-21 7h13m-13 7h17"/><path d="M66 59v9m-8 0h16" stroke="var(--muted)"/><g fill="var(--rail)"><rect x="7" y="33" width="47" height="17" rx="4"/><rect x="7" y="54" width="47" height="17" rx="4"/></g><path d="M15 42h5m-5 20h5 M39 42h7m-7 20h7" stroke="var(--gold)" stroke-width="2.4"/>':'<g stroke="var(--gold)"><rect x="14" y="16" width="76" height="52" rx="6" fill="var(--paper)"/><path d="M15 28h74 M22 22h1m4 0h1m4 0h1 M27 39l7 7-7 7m13 0h14" stroke-width="2.1"/></g><path d="M70 45v9m-4-4h8m-7-12 3 2m9 0-2 2"/>')+'</svg>';

// Keep the first action reversible. Opening a starting point never queues a build.
export function firstRecipe({ node, link, p, state }, hello) {
  const { manual } = state.settings.templates;
  const path = (title, text, href, action) => node('section', { class: 'first-path' },
    node('h3', {}, title), p(text, 'hint'), link(action, href, 'entity'));
  const routes = [
    hello ? path('Try the Hello sample', 'Use the stock host and a bundled package. No feed or registry needed.',
      '#/recipes/new?preset=hello', 'Customize Hello') : null,
    manual ? path('Start with packages', 'Browse a feed and choose the exact versions to bake into your image.',
      '#/explore/packages', 'Browse packages') : null,
    state.settings.gitRecipes ? path('Work from Git', 'Edit recipe files on a linked branch and review changes before pushing.',
      '#/repositories', 'Open Git repositories') : null
  ].filter(Boolean);
  return node('section', { class: 'panel first-recipe' },
    node('h2', {}, 'Your first image'),
    p('A recipe combines a base image with packages. Save it, then review and start the build when you’re ready.'),
    routes.length ? node('div', { class: 'first-paths' }, routes) : link('Choose a starting point', '#/recipes/new'),
    node('div', { class: 'first-foot' }, p('After verification you can download the image and a locked bundle for CI.', 'hint'),
      state.recipes.length ? link('Find deleted recipes in Trash', '#/trash') : null));
}
