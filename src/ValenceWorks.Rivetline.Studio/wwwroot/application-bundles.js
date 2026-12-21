import { catalogCheck } from './feature-dependencies.js';
import { applicationLibrary } from './application-library.js';
import { applicationDesigner } from './application-designer.js';
import { bundleCreator } from './bundle-creator.js';

export async function applicationBundles(ui, current, creating) {
  const { node, api, navigate, heading, panel, view, link, primaryLink, button, status, p, state } = ui;
  const path = '/application-bundles';
  const cloud = state.settings.applicationLibrary;
  const info = cloud && !state.settings.applicationOwner ? {} : await api(path);
  if (!current()) return;
  const page = node('div', { class: 'application-bundle' });
  view.replaceChildren(page);
  const title = (name, description) => heading(name, description);
  const actions = (...items) => node('div', { class: 'actions' }, items);
  const error = node('p', { class: 'form-error', role: 'alert' });
  const create = () => primaryLink('Create bundle', '#/applications/new');
  const steps = () => actions(create(), link('Host definitions', '#/hosts', 'button'), link('Create recipe', '#/recipes/new', 'button'), link('Recipe templates', '#/templates', 'button'),
    link('Explore capabilities', '#/explore/capabilities', 'button'));
  const setup = () => panel('Connect the planner', p('This worker needs a matching Keelchart planner before it can review an application.'),
    state.settings.templates.manual ? actions(link('Create a recipe without a planner', '#/recipes/new?advanced=1', 'button')) : null,
    node('details', { class: 'bundle-hosts' }, node('summary', {}, 'Set up the worker in Docker Compose'),
      node('div', { class: 'stack' },
        p('Set RIVETLINE_KEELCHART to a trusted directory containing the published cli/ folder and a revision file. Leave application.json out of that directory for a generic worker.'),
        p('Recreate the worker, then refresh this page. Studio only runs the planner supplied by the host.'),
        info.installed ? node('code', {}, info.installed.plannerRevision) : null)));

  function describe(bundle, installed) {
    const field = (label, value) => node('div', {}, node('dt', {}, label), node('dd', {}, value));
    const facts = node('dl', { class: 'bundle-facts' },
      field('Recipe templates', bundle.templates.join(' · ')),
      field('Presets', bundle.presets.join(' · ')),
      field('Capabilities', [bundle.capability, ...(bundle.additionalCapabilities || [])].join(' · ')),
      bundle.hostMappings?.length ? field('Host mappings', bundle.hostMappings.join(' · ')) : null,
      field('Contributions', bundle.contributions.join(' · ')));
    const variants = bundle.variants.map(item => node('details', { class: 'bundle-hosts' },
      node('summary', {}, item.name, node('span', { class: 'hint' }, item.targets[0].platform + ' · ' +
        (item.targets.every(t => t.embedded) ? 'Bases included' : 'Registry access needed'))),
      node('dl', { class: 'stack' }, item.targets.map(target => field(target.name + ' · ' + target.packages + ' baseline packages',
        node('code', {}, target.baseImage))), item.repository ? field('Git repository', item.repository) : null,
        item.revision ? field('Git commit', node('code', {}, item.revision)) : null)));
    return node('section', { class: 'panel' },
      node('div', { class: 'bundle-title' }, node('h2', {}, bundle.name), node('span', { class: 'hint' }, 'v' + bundle.version),
        status(installed ? 'Installed' : 'Checked')),
      facts, catalogCheck(ui, bundle.catalogIssues), node('h3', {}, 'Build inputs'), variants,
      node('details', { class: 'bundle-hosts' }, node('summary', {}, 'Bundle details'),
        node('dl', { class: 'stack' }, field('Application ID', bundle.id), field('ZIP digest', node('code', {}, bundle.sha256)),
          field('Planner revision', node('code', {}, bundle.plannerRevision)))),
      info.hostTemplates ? p('Your host controls which recipe templates appear in the wizard.', 'hint') : null);
  }

  function review({ summary, confirmation }) {
    const trust = node('input', { type: 'checkbox' });
    const submit = button('Install application', () => finish(true), 'primary');
    const cancel = button('Discard', () => finish(false));
    submit.disabled = true;
    trust.onchange = () => { submit.disabled = !trust.checked; };
    async function finish(install) {
      cancel.disabled = submit.disabled = trust.disabled = true;
      error.textContent = '';
      try {
        const result = await api(path + (install ? '/install' : '/discard'), confirmation);
        if (cloud && result.key && current()) return location.assign(ui.openApplication(result.key, '#/recipes/new'));
        if (current()) await navigate('#/applications', install ? summary.name + ' is ready. Choose a template to create your first recipe.' : '');
      } catch (failure) {
        error.textContent = failure.message;
        cancel.disabled = trust.disabled = false;
        submit.disabled = !trust.checked;
      }
    }
    page.replaceChildren(title('Review application', 'Studio checked the files and planned each host. Review what this workspace will gain.'),
      describe(summary, false),
      node('label', { class: 'check' }, trust, cloud ? 'I trust this application and its package sources.' : 'I trust this publisher and its build files. Studio supports one application per workspace.'),
      p('File checks confirm integrity. Verify the ZIP digest with the publisher if you are unsure of its origin.', 'hint'),
      error, actions(submit, cancel));
    page.querySelector('h1').tabIndex = -1;
    page.querySelector('h1').focus({ preventScroll: true });
  }

  if (cloud && (!state.settings.applicationOwner || !info.plannerRevision ||
    !['design', 'import', 'review'].includes(creating) || creating === 'review' && !info.pending))
    return applicationLibrary(ui, current, page, info, describe);

  if (creating === 'design') {
    if (cloud && ui.from) ui.design = await api('/applications/' + encodeURIComponent(ui.from) + '/design');
    ui.hosts = (await api('/host-definitions')).filter(item => !item.archived);
    if (!current()) return;
    if (ui.requestedHost && !ui.hosts.some(h => h.id === ui.requestedHost))
      throw Error('This host definition is unavailable. Check Host definitions or restore it from Trash.');
  }
  if (['create', 'design'].includes(creating) && info.plannerRevision && !info.pending && !info.mounted && !info.installed)
    return applicationDesigner(ui, current, page, describe, review, creating === 'design');
  if (creating === 'new' && info.plannerRevision) return bundleCreator(ui, current, info, describe, page);

  if (info.installed || info.mounted) {
    page.append(title('Application', info.mounted ? 'Your worker operator manages this application.' : 'These templates and capabilities are available in this workspace.'));
    if (info.installed) page.append(describe(info.installed, true));
    else if (info.ready) page.append(panel(state.settings.application.name, p(state.settings.application.description)));
    page.append(info.ready ? steps() : setup());
    return;
  }
  if (info.pending) return review(info.pending);
  if (cloud) page.append(title('Import application', 'Choose a Designer bundle with approved Linux AMD64 base images.'));
  else page.append(title('Application', 'Define the hosts, capabilities and recipe templates for this workspace.'));
  if (!info.plannerRevision) return page.append(setup(), actions(link('Manage host definitions', '#/hosts', 'button')));

  const file = node('input', { type: 'file', accept: '.zip,application/zip', 'aria-label': 'Application bundle' });
  const progress = node('p', { class: 'hint', role: 'status' });
  const submit = button('Review bundle', async () => {
    file.disabled = submit.disabled = true;
    error.textContent = '';
    progress.textContent = 'Checking the archive, package hashes and host plans…';
    try {
      const result = await api(path + '/review', file.files[0]);
      if (current()) review(result);
    } catch (failure) {
      error.textContent = failure.message;
      progress.textContent = '';
      file.disabled = submit.disabled = false;
    }
  }, 'primary');
  submit.disabled = true;
  file.onchange = () => {
    const selected = file.files[0];
    const tooBig = selected?.size > (cloud ? 256 * 1024 ** 2 : 2 * 1024 ** 3);
    error.textContent = tooBig ? (cloud ? 'Choose a ZIP up to 256 MiB.' : 'Choose a ZIP smaller than 2 GiB.') : '';
    submit.disabled = !selected || tooBig;
  };
  if (cloud) return page.append(panel('Application bundle',
    node('div', { class: 'bundle-picker' }, file, p('ZIP file · Up to 256 MiB', 'hint')),
    error, actions(submit, link('Cancel', '#/applications', 'button'), progress)));
  page.append(panel('Application Designer', p('Define your own hosts, map features to capabilities and choose the presets your team can build.'),
    actions(primaryLink('Design from scratch', '#/applications/design'), link('Host definitions', '#/hosts', 'button'))),
    panel('Start with a known image', p('Use the worker’s compatibility data to find matching hosts and pinned packages.', 'hint'),
      actions(link('Create application', '#/applications/create', 'button'))),
    panel('Import an application', p('Choose a Rivetline application ZIP from a publisher you trust. You can inspect the contents before installing.', 'hint'),
    node('div', { class: 'bundle-picker' }, file, p('ZIP file · Up to 2 GiB', 'hint')),
    error, actions(submit, progress)),
    p('Already have a workspace backup? Install its application first, then restore your recipes and connections.', 'hint'),
    panel('Create a bundle', p('Package your own prepared application files into a ZIP for another workspace.'), actions(create())));
}
