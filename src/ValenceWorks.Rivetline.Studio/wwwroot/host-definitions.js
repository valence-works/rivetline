import { authoringControls } from './application-designer.js';
import { customHosts } from './custom-hosts.js';

export function hostSummary(ui, item) {
  const { node, panel, definitions, state } = ui;
  const { host: h, probe } = item;
  const source = state.sources.find(s => s.id === h.sourceId && !s.archived);
  return panel(h.label, definitions([
    ['Base image', node('code', {}, h.image)],
    ['Platform', item.platform],
    ['Host ID', h.id],
    ['Runtime kind', h.options.runtimeKind],
    ['CShells', h.options.shell + ' · /' + h.shellDirectory + '/shells.json'],
    ['Nuplane feed', h.options.feedName + ' · /' + h.profileDirectory + '/' + h.packageFolder],
    ['Desired packages', '/' + h.profileDirectory + '/' + h.options.desiredFile],
    ['Feature manifest', item.manifest],
    ['Built-in features', h.provided.join(', ') || 'None specified'],
    ...(h.packages.length ? [
      ['Package source', source?.name || 'Unavailable · restore the source or choose a replacement'],
      ['Packages', node('div', {}, h.packages.map(pkg => node('div', {}, pkg.id + ' ' + pkg.version)))],
      ...(h.packageFeatures || []).map(mapping => ['CShells features', mapping.features.join(', ') + ' · ' + mapping.packageId]),
      ['Base dependencies', h.baseDependencies?.map(pin => pin.id + ' ' + pin.version).join(', ') || 'Bake all dependencies'],
    ] : []),
    ['Readiness', probe ? 'HTTP · ' + probe.port + probe.path : 'Off']
  ], 'host-facts'));
}

export async function hostDefinitions(ui, current, id, query) {
  const { api, node, view, heading, link, primaryLink, table, panel, p, button, navigate, breadcrumbs, archiveTask } = ui;
  const [all, status] = await Promise.all([api('/host-definitions'), api('/application-bundles')]);
  if (!current()) return;
  const hosts = all.filter(item => !item.archived);
  const root = '#/hosts';
  const create = primaryLink('Create host definition', root + '/new');
  const canUse = status.plannerRevision && !status.installed && !status.pending && !status.mounted;
  const use = (item, primary) => canUse
    ? link('Use in application', '#/applications/design?host=' + item.id, primary ? 'button primary' : 'button') : null;
  if (!id) {
    breadcrumbs('hosts');
    view.replaceChildren(heading('Host definitions', 'Save the image, shell and package settings for a host. Each host in an application produces one image.',
      [link('Base images', '#/bases', 'button'), create]),
    hosts.length ? table(['Host', 'Runtime kind', 'Platform', ''], hosts.map(item => ({
      id: item.id, name: item.name, search: [item.name, item.host.image, item.host.options.runtimeKind, item.platform].join(' '),
      columns: [[link(item.name, root + '/' + item.id), node('small', {}, item.host.image.split('@')[0])],
        item.host.options.runtimeKind, item.platform, use(item, false) || link('View', root + '/' + item.id)]
    })), 'Search host definitions', 'hosts') :
      panel('Set up your first host', p('Start with an image that already runs Nuplane and CShells. Choose where it reads its packages and which features it provides.'),
        p('You can save a definition before connecting a planner or creating an application.', 'hint')));
    return;
  }
  const editing = query.has('edit');
  const copying = id === 'new' && query.has('copy');
  const saved = hosts.find(h => h.id === (copying ? query.get('copy') : id));
  if (!saved && (id !== 'new' || copying)) {
    breadcrumbs('hosts', 'Unavailable');
    return view.replaceChildren(heading('Host definition unavailable', 'It may have been moved to Trash.',
      [link('View Trash', '#/trash', 'button'), primaryLink('Host definitions', root)]));
  }
  const page = node('div', { class: 'application-bundle host-definition' });
  view.replaceChildren(page);
  if (id !== 'new' && !editing) {
    breadcrumbs('hosts', saved.name);
    window.scrollTo(0, 0);
    page.append(node('div', { class: 'stack' }, heading(saved.name, 'Applications take a copy of these settings. Editing this definition leaves existing bundles unchanged.',
      [link('Duplicate', root + '/new?copy=' + id, 'button'), link('Edit definition', root + '/' + id + '?edit', 'button'), use(saved, true)]),
      hostSummary(ui, saved),
      !canUse ? panel('Using this host', p(status.installed || status.mounted
        ? 'This workspace already has an application. You can edit and back up this definition here. To design another application, use a workspace without an installed application.'
        : 'Connect a planner and finish any pending installation review to use the application designer.')) : null,
      node('div', { class: 'actions' }, button('Move to Trash', () => archiveTask('hosts', id, saved.name, false), 'danger'))));
    return;
  }
  const initial = saved && structuredClone(saved);
  if (copying) {
    initial.name = (initial.name.slice(0, 54) + ' copy');
    delete initial.revision;
  }
  const title = copying ? 'Duplicate host definition' : saved ? 'Edit host definition' : 'Create host definition';
  breadcrumbs('hosts', title);
  const controls = authoringControls(ui, current, page, ['Host', 'Inputs', 'Review'], saved ? root + '/' + saved.id : root);
  const base = id === 'new' && query.has('base') ? ui.state.bases.find(b => b.id === query.get('base') && !b.archived) : null;
  customHosts(ui, controls, undefined, { initial, base, title, review(item, back) {
    controls.show(2, 'Review host definition', 'Check where the host will find its shell and packages. Studio resolves dependencies when you design an application.',
      controls.stack(panel('Save to your library', controls.field(item, 'name', 'Definition name')), hostSummary(ui, item)), back, 'Save host definition', async () => {
        const result = await api('/host-definitions' + (item.revision ? '/' + saved.id : ''), item);
        controls.release();
        if (current()) navigate(root + '/' + result.id, 'Host definition saved.');
      }, 'Saving host definition…');
  } });
}
