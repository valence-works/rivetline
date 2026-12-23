// Application selection travels with the page URL, so two open tabs can safely work on different versions.
export async function applicationLibrary(ui, current, page, info, describe) {
  const { node, api, apiUrl, openApplication, state, heading, link, primaryLink, button, status, p, navigate } = ui;
  const { applicationKey, applicationOwner } = state.settings;
  const { applications, foundation } = await api('/applications');
  if (!current()) return;
  const actions = (...items) => node('div', { class: 'actions' }, items);
  const title = (name, key, version) => node('div', { class: 'bundle-title' },
    node('h3', {}, name), version ? p('v' + version, 'hint') : null, key === applicationKey ? status('Selected') : null);
  const open = key => link(key === applicationKey ? 'View recipes' : 'Open application', openApplication(key), 'button');
  const create = key => primaryLink('Create recipe', openApplication(key, '#/recipes/new'));
  const versions = applications.filter(item => !item.archived);
  const archived = applications.filter(item => item.archived);
  const error = node('p', { role: 'alert', class: 'form-error' });

  function card({ key, summary, editable, archived }) {
    const route = '/applications/' + key;
    const archive = button(archived ? 'Restore' : 'Archive', async () => {
      archive.disabled = true;
      try {
        await api(route + '/archive', { archived: !archived });
        if (key === applicationKey) location.assign(openApplication('generic', '#/applications'));
        else await navigate('#/applications');
      } catch (e) { error.textContent = e.message; archive.disabled = false; error.scrollIntoView(); }
    });
    archive.title = archived ? 'Make this version and its recipes available again' : 'Hide this version and its recipes until you restore it';
    return node('article', { class: 'panel' }, title(summary.name, key, summary.version),
      p(summary.variants[0].targets.map(t => t.name).join(' · ') + ' · Linux AMD64', 'hint'),
      node('details', { class: 'bundle-hosts' }, node('summary', {}, 'Templates and build inputs'), describe(summary, true)),
      actions(archived ? null : create(key), archived ? null : open(key),
        applicationOwner && !archived && info.plannerRevision && !info.pending
          ? link('Check for updates', '#/applications/upgrades?from=' + key, 'button') : null,
        applicationOwner && editable && !archived ? link('Create new version', '#/applications/design?from=' + key, 'button') : null,
        applicationOwner ? link('Download bundle', apiUrl(route + '/download'), 'button') : null,
        applicationOwner ? archive : null));
  }

  page.classList.add('application-library');
  page.append(heading('Applications', 'Choose the hosts and presets to use for your recipes. Each version keeps its own recipes.',
    applicationOwner && info.plannerRevision && !info.pending ? [
      link('Import bundle', '#/applications/import', 'button'), primaryLink('Create application', '#/applications/design')
    ] : []), error);
  if (info.pending) page.append(node('section', { class: 'panel' },
    node('h2', {}, info.pending.summary.name + ' is ready for review'),
    actions(primaryLink('Resume review', '#/applications/review'))));
  if (applicationOwner && !info.plannerRevision)
    page.append(p('Ask the Studio operator to configure a trusted planner to enable authoring and imports.', 'hint'));
  if (versions.length) page.append(...versions.map(card));
  else if (applicationOwner && !info.pending)
    page.append(p('Start with a base image, add packages or built-in features, then choose which capabilities to offer.',
      'hint'), actions(link('Manage host definitions', '#/hosts'), link('Package sources', '#/sources')));
  page.append(node('h2', {}, 'Starting points'),
    node('section', { class: 'panel' }, title('Base images & packages', 'generic'),
      p('Build a single image from a base and the packages you choose.'), actions(create('generic'), open('generic'))));
  if (foundation) page.append(node('section', { class: 'panel' }, title(foundation.name, 'foundation'),
    p(foundation.description), p(Object.values(foundation.targets).join(' · ') + ' · ' + foundation.capability, 'hint'),
    actions(create('foundation'), open('foundation'))));
  if (archived.length && applicationOwner) page.append(node('details', { class: 'bundle-hosts' },
    node('summary', {}, 'Archived versions (' + archived.length + ')'),
    p('Restore a version to use its recipes again.', 'hint'), ...archived.map(card)));
}
