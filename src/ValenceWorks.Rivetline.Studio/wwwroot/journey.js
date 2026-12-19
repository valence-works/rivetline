// The same frame is used by the profile planner and single-image editor.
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

export function startingPoints(ui, { hello, presets, pairs, profile, resume, query }) {
  const { node, link, p, navigate } = ui;
  const options = [];
  let previous;
  if (resume) {
    if (query.has('pair')) previous = 'pair=' + encodeURIComponent(query.get('pair'));
    else if (query.has('preset')) previous = 'preset=' + encodeURIComponent(query.get('preset'));
    else if (profile && !['base', 'source', 'advanced'].some(key => query.has(key)))
      previous = 'preset=' + encodeURIComponent(profile.preset);
  }
  function choice(key, title, description, targets) {
    const radio = node('input', { type: 'radio', name: 'start', value: key, checked: previous ? key === previous : !options.length });
    const art = node('div', { class: 'art' });
    // Static line drawings only. All profile and workspace text uses text nodes.
    art.innerHTML = illustration(targets.length > 1);
    options.push(node('label', { class: 'start-card' }, art,
      node('span', {}, node('strong', {}, title), node('span', {}, description),
        node('small', {}, targets.length + (targets.length === 1 ? ' image' : ' images') + ' · ' + targets.join(' and '))), radio));
  }
  if (profile) {
    const targets = Object.values(profile.targets);
    choice('preset=' + encodeURIComponent(profile.preset), profile.name, profile.description, targets);
    for (const pair of pairs.filter(pair => pair.registered))
      choice('pair=' + encodeURIComponent(pair.id), pair.name, 'Build both pinned hosts together on ' + pair.platform + '.',
        Object.keys(pair.targets).map(id => profile.targets[id] ?? id));
    for (const { key, definition } of presets)
      choice('preset=' + encodeURIComponent(key), definition.name + ' · ' + definition.version,
        definition.description || 'Use the saved selections from this preset.', targets);
  }
  if (hello) choice('preset=hello', 'Hello sample', 'Try your first build with a small web service that returns a greeting.', ['CShells host']);
  const manual = link('Choose your own base image and packages', '#/recipes/new?advanced=1');
  if (resume && !previous) {
    manual.textContent = 'Continue with your own inputs';
    manual.onclick = event => { event.preventDefault(); resume(); };
  }
  const form = node('form', { onsubmit: event => {
    event.preventDefault();
    const selected = new FormData(event.currentTarget).get('start');
    if (resume && selected === previous) resume();
    else if (selected) navigate('#/recipes/new?' + selected);
  } }, node('fieldset', { class: 'starting-points', 'aria-label': 'Starting point' }, options),
  manual, node('div', { class: 'journey-actions' }, link('Cancel', '#/recipes', 'text-action button'),
    node('button', { type: 'submit', class: 'primary' }, 'Continue', node('span', { 'aria-hidden': 'true' }, '  →'))));
  journey(ui, 1, 'What would you like to build?', 'Choose a starting point. You can customize it in the next step.',
    options.length ? form : node('div', { class: 'panel' }, p('There are no available presets in this workspace.'), manual));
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

const illustration = pair => '<svg viewBox="0 0 104 82" aria-hidden="true" fill="none" stroke="var(--mint)" stroke-width="1.6" stroke-linejoin="round" stroke-linecap="round">'+(pair?'<rect x="36" y="12" width="60" height="45" rx="5" fill="var(--paper)"/><path d="M37 22h58 M43 17h1m4 0h1m4 0h1 M64 32h21m-21 7h13m-13 7h17"/><path d="M66 59v9m-8 0h16" stroke="var(--muted)"/><g fill="var(--rail)"><rect x="7" y="33" width="47" height="17" rx="4"/><rect x="7" y="54" width="47" height="17" rx="4"/></g><path d="M15 42h5m-5 20h5 M39 42h7m-7 20h7" stroke="var(--gold)" stroke-width="2.4"/>':'<g stroke="var(--gold)"><rect x="14" y="16" width="76" height="52" rx="6" fill="var(--paper)"/><path d="M15 28h74 M22 22h1m4 0h1m4 0h1 M27 39l7 7-7 7m13 0h14" stroke-width="2.1"/></g><path d="M70 45v9m-4-4h8m-7-12 3 2m9 0-2 2"/>')+'</svg>';
