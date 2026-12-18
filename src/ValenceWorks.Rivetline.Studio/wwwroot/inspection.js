// Both the drawer and the standalone page inspect a fixed reference composition.
// Only the contextual impact preview takes the editor's unsaved choices into account.
const componentName = id => id === 'server' ? 'Server' : 'Elsa Studio';
import { contributionName as displayName } from './contributions.js';
export { contributionName } from './contributions.js';

export async function inspectComposition(ui, scope, { draft, review, params, snapshot, local, authored }) {
  const { node, p, button, definitions, view, api } = ui;
  const contributionName = id => authored?.definitions?.find(c => c.id + '@' + c.version === id)?.title ?? displayName(id);
  const capability = scope === 'scheduling' || !!authored;
  const key = authored ? authored.id + '@' + authored.version : local?.key;
  const rootName = authored ? authored.title : local ? local.definition.name : capability ? 'Run on a schedule' : 'Elsa Core';
  const mappingKey = capability && (draft?.hostMapping
    ? draft.hostMapping.id + '@' + draft.hostMapping.version : params?.get('mapping'));
  const query = new URLSearchParams();
  const hostPair = draft?.hostPair ?? local?.composition.hostPair ?? params?.get('pair');
  const inspection = '/composition-inspection' + (hostPair ? '?hostPair=' + encodeURIComponent(hostPair) : '');
  if (hostPair) query.set('pair', hostPair);
  if (key) query.set('key', key);
  if (mappingKey) query.set('mapping', mappingKey);
  const base = '#/inspect/' + scope + (query.size ? '?' + query : '');
  const content = node('div', { class: 'inspect-content' }, p('Loading definitions…', 'hint'));
  const back = button('← Back', goBack, 'text-action');
  back.hidden = true;
  const full = node('a', { href: base, target: '_blank', rel: 'noopener', class: 'entity' }, 'Open full page ↗');
  const drawer = !params && node('dialog', { class: 'inspect-drawer', 'aria-label': rootName + ' details' });
  const shell = node('div', { class: 'inspector' },
    node('div', { class: 'inspect-bar' }, back, node('span', {}, capability ? 'Capability' : 'Application preset'),
      drawer ? full : null, drawer ? button('Close', () => drawer.close()) : null), content);
  if (drawer) {
    drawer.append(shell);
    view.append(drawer);
    drawer.onclose = () => drawer.remove();
    drawer.onclick = event => { if (event.target === drawer && event.clientX < drawer.getBoundingClientRect().left) drawer.close(); };
    drawer.showModal();
  } else {
    view.replaceChildren(shell);
    window.scrollTo(0, 0);
  }

  const history = [];
  const scroll = drawer || document.scrollingElement;
  function goBack() {
    const last = history.pop();
    if (!last) { location.hash = base; return; }
    content.replaceChildren(...last.children);
    full.href = last.href;
    back.hidden = !history.length;
    scroll.scrollTop = last.top;
    last.focus?.focus({ preventScroll: true });
  }
  function section(title, ...children) {
    return node('details', { class: 'inspect-section' }, node('summary', {}, title),
      node('div', { class: 'inspect-body' }, ...children));
  }
  function source(title, text) {
    return section(title, node('pre', { tabindex: 0 }, typeof text === 'string' ? text : JSON.stringify(text, null, 2)));
  }
  const title = text => node(drawer ? 'h2' : 'h1', { class: 'inspect-title', tabindex: -1 }, text);
  const hint = text => p(text, 'hint');
  function item(target, kind, id, note) {
    const href = base + (query.size ? '&' : '?') + new URLSearchParams({ target: target.id, kind, id });
    const children = [node('span', {}, id, note ? node('small', {}, note) : null),
      node('span', { 'aria-hidden': 'true' }, '›')];
    if (!drawer) return node('a', { href, class: 'inspect-item' }, children);
    return node('button', { type: 'button', class: 'inspect-item', onclick: event => {
      history.push({ children: [...content.childNodes], href: full.href, top: scroll.scrollTop, focus: event.currentTarget });
      full.href = href;
      back.hidden = false;
      showItem(target, kind, id);
      scroll.scrollTop = 0;
      content.firstChild.focus({ preventScroll: true });
    } }, children);
  }
  const feature = (target, id) => item(target, 'feature', id,
    target.enabled.includes(id) ? 'Directly enabled' : 'Required dependency');
  const archive = (target, pkg) => item(target, 'package', pkg.id, pkg.version);

  let data, plan, rules;
  try {
    if (authored) {
      const [reference, preview] = await Promise.all([snapshot ?? api(inspection),
        api('/capabilities/preview', authored)]);
      data = { ...reference, authored: preview.plan, catalog: preview.catalog, mappings: preview.mappings };
    } else if (local) {
      const [result, bundle] = await Promise.all([api('/composition-reviews', local.composition),
        api('/presets/' + encodeURIComponent(local.key) + '/export')]);
      data = { local: result.plan, preset: bundle };
    } else data = snapshot ?? await api(inspection);
    if (!shell.isConnected) return;
    if (mappingKey) {
      const hostMapping = draft?.hostMapping ?? (await api('/host-mappings')).find(m => m.id + '@' + m.version === mappingKey);
      if (!hostMapping) throw new Error('This host mapping is unavailable.');
      const result = await api('/composition-reviews', { preset: 'elsa-core', scheduling: !authored,
        capabilities: authored ? [authored] : undefined, hostMapping });
      data = { ...data, [scope]: result.plan, mappings: result.mappings };
    }
    plan = data[scope];
    if (capability) rules = JSON.parse(data.mappings).rules.filter(rule => plan.contributions.includes(rule.contribution));
    if (params?.has('id')) {
      const target = plan.targets.find(t => t.id === params.get('target'));
      back.hidden = false;
      back.textContent = '← ' + rootName;
      showItem(target, params.get('kind'), params.get('id'));
    } else if (capability) showScheduling();
    else showCore();
  } catch (error) {
    content.replaceChildren(title(rootName), p(error.message, 'form-error'));
  }

  function showCore() {
    if (local) {
      content.replaceChildren(title(rootName), hint(local.key), p(local.definition.description || 'Local application preset'),
        definitions([['Inheritance', ['Elsa Core', ...data.preset.presets.map(p => p.id + '@' + p.version)].join(' → ')],
          ['Built-in Scheduling', local.composition.scheduling ? 'Enabled' : 'Disabled'],
          ...(local.composition.hostMapping ? [['Host mapping', local.composition.hostMapping.id + '@' + local.composition.hostMapping.version]] : []),
          ...(local.composition.capabilities ?? []).map(c => [c.title, c.id + '@' + c.version])]),
        source('Effective choices', local.composition));
    } else content.replaceChildren(title(rootName), p('Workflow authoring, execution and JavaScript for Server and Elsa Studio.'),
      hint('Core pins its packages and native features directly. Scheduling is optional.'));
    for (const target of plan.targets) {
      const { enabled, closure, disabled, packages } = target;
      const group = node('div', { class: 'inspect-group' }, node('h3', {}, componentName(target.id)),
        hint(target.platform + ' · ' + packages.length + ' packages · ' + closure.length + ' features'));
      for (const [kind, rows] of [
        ['Features', closure.map(f => feature(target, f.id))],
        ['Packages', packages.map(pkg => archive(target, pkg))]
      ]) {
        const label = 'Filter ' + componentName(target.id) + ' ' + kind.toLowerCase();
        const search = node('input', { type: 'search', placeholder: label, 'aria-label': label });
        const empty = hint('No matches');
        empty.hidden = true;
        search.oninput = () => {
          for (const row of rows) row.hidden = !row.textContent.toLowerCase().includes(search.value.trim().toLowerCase());
          empty.hidden = rows.some(row => !row.hidden);
        };
        group.append(section(kind + ' (' + rows.length + ')',
          kind === 'Features' ? hint(enabled.length + ' directly enabled · ' + (closure.length - enabled.length) + ' required by dependencies') : null,
          search, node('div', { class: 'inspect-list' }, rows, empty)));
      }
      group.append(section('Host and defaults', definitions([['Host', target.host], ['Base image', target.baseImage],
        ['Package source', target.packageSource], ['Explicitly disabled', disabled.join(', ') || 'None'],
        ['Context SHA-256', target.baselineContextSha256]])));
      content.append(group);
    }
    content.append(definitions([['Preset', plan.intent.preset.id], ['Revision', plan.intent.preset.revision]]),
      source('View preset definition', data.preset));
  }

  function showScheduling() {
    const server = plan.targets.find(t => t.id === 'server');
    const stock = data.core.targets.find(t => t.id === 'server');
    const added = server.packages.filter(pkg => !stock.packages.some(p => p.id === pkg.id));
    const direct = server.enabled.filter(id => !stock.enabled.includes(id));
    const required = server.closure.filter(f => !direct.includes(f.id) && !stock.closure.some(b => b.id === f.id));
    const impact = node('div', { class: 'inspect-impact' });
    content.replaceChildren(title(rootName), p(authored ? authored.contributions.map(contributionName).join(' · ') : 'Start workflows at recurring intervals or use a Timer activity in a workflow.'),
      hint('Elsa Core · Server only · ' + (authored ? key : 'Catalog ' + plan.intent.catalog.revision)),
      draft ? impact : null,
      node('div', { class: 'inspect-group' }, node('h3', {}, authored ? 'What this adds to Core' : 'What Scheduling adds to Core'),
        hint(added.length + ' package · ' + direct.length + ' direct features · ' + required.length + ' dependencies'),
        added.map(pkg => archive(server, pkg)),
        rules.map(rule => section(contributionName(rule.contribution),
          rule.features.map(id => feature(server, id)),
          rule.settings.map(s => hint(s.name + ' = ' + s.value)),
          rule.assets.map(a => hint(a.destination)))),
        section('Required dependencies (' + required.length + ')', required.map(f => feature(server, f.id))),
        section('Configuration and files', p(authored ? 'Review the settings and files supplied by the mapped contributions.' : 'No new connection is required. Set the interval when authoring a workflow.'),
          definitions([...server.settings.map(s => [s.feature, s.name + ' = ' + s.value]),
            ...server.assets.map(a => [a.entry, a.destination])]))),
      definitions([['Capability', plan.intent.capabilities[0]], ['Mapping', mappingKey || plan.intent.mappings.id]]),
      source('View capability declaration', authored
        ? JSON.parse(data.catalog).capabilities.find(c => c.id === key) : data.catalog), source('View host mapping', data.mappings));
    if (draft) previewImpact(impact);
  }

  async function previewImpact(box) {
    const other = (draft.capabilities ?? []).filter(c => c.id + '@' + c.version !== key);
    const selected = authored ? other.length !== (draft.capabilities?.length ?? 0) : draft.scheduling;
    box.replaceChildren(node('h3', {}, (selected ? 'If you remove ' : 'If you add ') + (authored ? rootName : 'Scheduling')), hint('Checking your recipe…'));
    const message = box.lastChild;
    try {
      const custom = mappingKey || authored || draft.capabilities?.length || Object.keys(draft.features).length || draft.package != null || draft.preparedStarts != null;
      const lookup = async scheduling => {
        if (!custom) return (scheduling ? data.scheduling : data.core).targets[0];
        if (scheduling === selected && review) return review.plan.targets[0];
        const proposed = authored ? { ...draft, capabilities: scheduling ? [...other, authored] : other } : { ...draft, scheduling };
        return (await api('/composition-reviews', proposed)).plan.targets[0];
      };
      const [withSchedule, without] = await Promise.all([lookup(true), lookup(false)]);
      const count = key => Math.abs(withSchedule[key].length - without[key].length);
      message.textContent = [ ['packages', 'package'], ['closure', 'feature'], ['settings', 'setting'], ['assets', 'activity file'] ]
        .map(([key, name]) => count(key) + ' ' + name + (count(key) === 1 ? '' : 's')).join(' · ') +
        (custom ? '. Includes your other choices.' : '. Elsa Studio stays unchanged.');
    } catch (error) { message.textContent = 'Cannot compare these choices. ' + error.message; }
  }

  // Follow declared edges within the target. Stop at a direct selection or a cycle.
  function origins(target, kind, id, path = []) {
    const reasons = plan.reasons.filter(r => r.target === target.id && r.kind === kind && r.id === id);
    const direct = reasons.filter(r => r.sourceKind !== 'feature');
    if (direct.length) return direct.flatMap(r => {
      if (r.sourceKind === 'contribution') {
        return plan.reasons.filter(edge => edge.kind === 'contribution' && edge.id === r.source)
          .map(edge => [edge.source === data.scheduling?.intent.capabilities[0] ? 'Run on a schedule' : edge.source,
            contributionName(r.source), ...path].join(' → '));
      }
      const retained = local && kind === 'package' && local.composition.package && id === 'Elsa.Activities.Scheduling';
      return [[r.sourceKind === 'preset' ? (retained ? rootName : 'Elsa Core') : 'Advanced settings', ...path].join(' → ')];
    });
    return reasons.filter(r => !path.includes(r.source)).flatMap(r =>
      origins(target, 'feature', r.source, [r.source, ...path]));
  }

  function showItem(target, kind, id) {
    const isFeature = kind === 'feature';
    const value = (isFeature ? target?.closure : kind === 'package' ? target?.packages : [])?.find(x => x.id === id);
    if (!value) throw new Error('This item is unavailable in the selected composition.');
    const uses = target.closure.filter(f => isFeature ? f.requires.includes(id) : f.packageId === id);
    const pkg = isFeature && target.packages.find(p => p.id === value.packageId);
    const why = origins(target, kind, id).map(origin => p(origin));
    content.replaceChildren(title(id), hint([isFeature ? 'Native feature' : 'Package ' + value.version,
      componentName(target.id), authored ? rootName : capability ? 'Core + Scheduling' : rootName].join(' · ')),
      node('div', { class: 'inspect-group' }, node('h3', {}, 'Why is this included?'),
        why.length ? why : hint('No source was declared.')),
      isFeature ? section('Requires (' + value.requires.length + ')',
        value.requires.length ? value.requires.map(dep => feature(target, dep)) : hint('No declared feature dependencies.')) : null,
      section('What depends on this? (' + uses.length + ')',
        uses.length ? uses.map(f => feature(target, f.id)) : hint('No dependent features in this plan.'),
        !isFeature ? hint('Shows active features supplied by this package. The preset does not declare NuGet dependency edges.') : null),
      pkg ? section('Providing package', archive(target, pkg)) : null,
      isFeature ? definitions([['Manifest', value.manifestId], ['Boolean settings', value.publicBooleanSettings.join(', ') || 'None'],
        ...target.settings.filter(s => s.feature === id).map(s => [s.name, String(s.value)])])
        : definitions([['Package source', target.packageSource], ['SHA-512', node('code', {}, value.sha512)]]),
      source('View definition', value));
  }
}
