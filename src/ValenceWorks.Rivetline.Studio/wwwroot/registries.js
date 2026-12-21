import { copyValue } from './copy-value.js';

const root = '#/registries';
const path = entry => [entry.host, entry.namespace].filter(Boolean).join('/');
const slug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'recipe';
export const publishing = build => ['Waiting', 'Queued', 'Running'].includes(build.push?.status);

export const providers = ui => ['Docker Hub', 'Azure Container Registry',
  ...(ui.state.settings.cloudConnections ? [] : ['Other OCI registry'])];

export function register(ui, existing, done, provider) {
  const hosted = ui.state.settings.cloudConnections;
  const { task, node, label, p, api } = ui;
  const name = node('input', { required: true, maxlength: 60, placeholder: 'Team registry' });
  const host = node('input', { required: true, placeholder: 'docker.io', spellcheck: false, autocapitalize: 'none' });
  const namespace = node('input', { placeholder: 'myteam', spellcheck: false, autocapitalize: 'none' });
  const username = node('input', { autocomplete: 'off', required: !!existing, maxlength: 256 });
  const secret = node('input', { type: 'password', autocomplete: 'new-password', required: !!existing, maxlength: 16384 });
  const kind = node('select', {}, providers(ui).map(value => new Option(value, value)));
  kind.value = provider ?? (hosted ? 'Docker Hub' : 'Other OCI registry');
  if (hosted) username.required = secret.required = true;
  const address = node('div', { class: 'stack' });
  const access = p('', 'hint');
  function configure() {
    const docker = kind.value === 'Docker Hub';
    const azure = kind.value === 'Azure Container Registry';
    host.readOnly = docker;
    host.value = docker ? 'docker.io' : '';
    host.placeholder = azure ? 'myteam.azurecr.io' : 'registry.example.org';
    host.removeAttribute('pattern');
    if (azure) host.pattern = '[A-Za-z0-9\\-]+[.]azurecr[.]io';
    namespace.required = docker;
    namespace.removeAttribute('pattern');
    if (docker) namespace.pattern = '[a-z0-9]+(?:[._\\-][a-z0-9]+)*';
    address.className = hosted && azure ? 'fields connection-fields' : 'stack';
    const destination = label(azure ? 'Login server' : 'Registry host', host, azure ? 'Copy the login server from the registry overview in Azure.'
        : docker ? null : 'Enter a host and optional port, without a scheme or path. The worker must trust its HTTPS certificate.');
    const prefix = label('Namespace', namespace, docker ? 'Your Docker Hub username or organization.' : 'Optional repository prefix, such as team/apps.');
    address.replaceChildren(...(hosted && docker ? [prefix] : [destination, prefix]));
    access.textContent = docker ? 'Use your Docker ID and a personal access token. Browsing by namespace lists public repositories only.'
      : azure ? 'Use a repository token name and password or a service principal’s client ID and secret. Studio needs a reachable public login server.'
      : 'Use a registry account and its token or password.';
  }
  kind.onchange = () => {
    // Never carry credentials entered for one provider into another connection.
    username.value = secret.value = '';
    configure();
  };
  if (!existing) configure();
  const identity = provider ? [label('Registry name', name)] : [label('Provider', kind), label('Registry name', name)];
  const fields = existing ? [p(path(existing))] : [
    ...(hosted && !provider ? [node('div', { class: 'fields connection-fields' }, identity)] : identity), address, access];
  const credentialsFields = [label('Username or client ID', username), label('Access token or password', secret)];
  task(existing ? 'Update credentials' : provider ? 'Connect ' + provider : 'Add registry', [...fields,
    ...(hosted ? [node('div', { class: 'fields connection-fields' }, credentialsFields)] : credentialsFields),
    p((hosted ? 'Azure Key Vault stores these credentials for workspace owners. ' :
      'Credentials are encrypted on this worker. ' + (existing ? '' : 'Leave both fields empty for anonymous access. ')) +
      'Read access is enough for base images. Only publishing needs write access.', 'hint')],
    existing ? 'Update credentials' : 'Add registry', async () => {
      if ((username.value || secret.value) && (!username.value.trim() || !secret.value.trim())) throw new Error('Provide both a username and an access token.');
      const credentials = username.value || secret.value ? { username: username.value.trim(), secret: secret.value } : null;
      const saved = existing ? await api('/registries/' + existing.id + '/credentials', credentials)
        : await api('/registries', { name: name.value, host: host.value, namespace: namespace.value, credentials });
      secret.value = '';
      setTimeout(() => done(saved), 0);
    });
}

export async function registryPage(ui) {
  const { api, button, heading, node, p, view, task, navigate } = ui;
  const body = node('div', { class: 'catalog' });
  const refresh = () => navigate(root);
  const hosted = ui.state.settings.cloudConnections;
  view.replaceChildren(heading('Container registries', ui.state.settings.registryBases ? 'Connect Docker Hub or Azure Container Registry to browse and pin base images.' :
    hosted ? 'Connect a destination, then publish from a verified build.' :
    'Choose where to push verified images when you build or from a completed build.',
    [button('Add registry', () => register(ui, null, refresh), 'primary')]), body);
  const items = await api('/registries');
  if (!items.length) body.append(node('div', { class: 'empty' }, hosted ? 'Connect Docker Hub or Azure Container Registry.' : 'Connect Docker Hub, Azure Container Registry or another OCI registry.'));
  for (const entry of items) {
    body.append(node('article', { class: 'panel catalog-entry' },
      node('div', { class: 'catalog-identity' }, node('div', {}, node('h2', {}, entry.name), node('code', {}, path(entry))),
        node('span', { class: 'status' }, entry.authenticated ? 'Credentials saved' : 'Anonymous')),
      node('div', { class: 'actions' }, button('Browse images', () => navigate('#/explore/images?registry=' + entry.id)), button('Update credentials', () => register(ui, entry, refresh)),
        button('Remove', () => task('Remove registry', [p('Remove ' + entry.name + ' and its saved credentials? Published images will stay in the registry.' + (ui.state.settings.registryBases ? ' New builds using this connection will need fresh pull access.' : ''))],
          'Remove registry', async () => { await api('/registries/' + entry.id + '/remove', {}); await refresh(); })))));
  }
}

export function buildControl(ui, primary, open) {
  if (!ui.state.settings.registryPublishing || ui.state.settings.cloudConnections) return primary;
  const { button, node } = ui;
  const more = button('▾', () => toggle(action.hidden), 'primary build-toggle');
  more.setAttribute('aria-label', 'More build options');
  const action = button('Build & Push…', () => { toggle(false); open(); }, 'push-option');
  function toggle(expanded) {
    action.hidden = !expanded;
    more.setAttribute('aria-expanded', String(expanded));
    if (expanded) action.focus();
  }
  toggle(false);
  const group = node('div', { class: 'build-control' }, primary, more, action);
  // Keep the option focused when browsers move focus to the body on a button click.
  action.onmousedown = e => e.preventDefault();
  group.onfocusout = e => { if (!group.contains(e.relatedTarget)) toggle(false); };
  group.onkeydown = e => { if (e.key === 'Escape') { toggle(false); more.focus(); } };
  return group;
}

export async function choosePush(ui, name, targets, send, previous) {
  const { node, label, p, task, api, showError, button } = ui;
  const href = location.href;
  let entries;
  try { entries = await api('/registries'); }
  catch (error) { showError(error); return; }
  if (location.href !== href) return;
  if (!entries.length) return register(ui, null, () => choosePush(ui, name, targets, send, previous));
  const registry = node('select', {}, entries.map(e => new Option(e.name + ' · ' + path(e), e.id)));
  registry.required = true;
  if (previous && entries.some(e => e.id === previous.registry.id)) registry.value = previous.registry.id;
  else if (previous || entries.length > 1) {
    registry.prepend(new Option('Choose a registry', ''));
    registry.value = '';
  }
  const tag = node('input', { required: true, maxlength: 128, pattern: '[A-Za-z0-9_][A-Za-z0-9_.\\-]{0,127}',
    placeholder: '1.0.0', value: previous?.tag ?? '', spellcheck: false });
  const fields = (targets ?? [slug(name)]).map(target => {
    const saved = previous?.images.find(i => i.target === target);
    const title = ui.displayTarget?.(target) ?? target;
    const repository = node('input', { required: true, spellcheck: false, maxlength: 240,
      pattern: '[a-z0-9]+(?:(?:[._]|/|__|-+)[a-z0-9]+)*', title: 'Enter a lowercase repository path.',
      value: saved?.repository ?? (targets?.length > 1 ? slug(name) + '-' + slug(title) : slug(name)) });
    return { target, title, repository, result: node('div') };
  });
  const paired = fields.length > 1;
  const retry = ui.state.settings.cloudConnections && ['Failed', 'Interrupted'].includes(previous?.status);
  const preview = node('div', { class: 'push-preview', 'aria-live': 'polite' });
  const selection = () => entries.find(e => e.id === registry.value);
  const repositoryPath = (selected, field) => [selected.namespace, field.repository.value].filter(Boolean).join('/');
  const checkTag = button('Check existing tags', check, 'text-action');
  let browsing, checking;
  function resetBrowser() {
    browsing?.abort();
    for (const field of fields) field.results.replaceChildren();
  }
  function update() {
    resetBrowser();
    checking?.abort();
    const selected = selection();
    for (const field of fields) {
      field.browse.disabled = !selected || (selected.host === 'docker.io' && !selected.namespace && !field.repository.value.includes('/'));
      field.repository.setCustomValidity('');
    }
    checkTag.disabled = !selected || !tag.validity.valid;
    if (!selected) return preview.replaceChildren();
    preview.replaceChildren(...fields.map(f => {
      const repository = f.repository.value;
      const full = selected.host + '/' + repositoryPath(selected, f);
      f.result.replaceChildren();
      if (selected.host === 'docker.io' && full.split('/').length !== 3)
        f.repository.setCustomValidity(selected.namespace ? 'Enter just the repository name. The namespace is already included.' : 'Enter namespace/repository.');
      else if (full.length > 255) f.repository.setCustomValidity('Shorten the repository path to fit the 255-character limit including the host.');
      else if (fields.some(other => other !== f && other.repository.value === repository))
        f.repository.setCustomValidity('Use a different repository for each image.');
      if (!f.repository.validity.valid) checkTag.disabled = true;
      const reference = full + ':' + (tag.value || '<tag>');
      const recheck = retry && previous.images.some(i => i.target === f.target && i.reference === reference && (i.digest || i.previousDigest));
      return node('div', {}, node('code', {}, reference),
        recheck ? p('Previously published. Studio will verify this tag again without uploading.', 'hint') : null, f.result);
    }));
  }
  async function browse(field, after, history = []) {
    resetBrowser();
    const selected = selection();
    const prefix = selected.namespace || (selected.host === 'docker.io' ? field.repository.value.split('/')[0] : '');
    const controller = new AbortController();
    browsing = controller;
    const { results, repository } = field;
    results.replaceChildren(p('Reading repositories…', 'hint'));
    try {
      const data = await api('/registries/' + selected.id + '/browse', { after, hubNamespace: prefix }, controller.signal);
      if (controller.signal.aborted || !results.isConnected) return;
      results.replaceChildren(
        selected.host === 'docker.io' ? p('Docker Hub lists public repositories only. Enter a private repository manually.', 'hint') : null,
        data.items.length ? node('div', { class: 'explore-options' }, data.items.map(item => button(item, () => {
          repository.value = selected.namespace ? item.slice(selected.namespace.length + 1) : item;
          update();
          repository.focus();
        }))) : p(data.next ? 'No repositories in this namespace on this page.' : 'No repositories found. You can enter a name manually.', 'hint'),
        node('div', { class: 'actions' },
          history.length ? button('Previous page', () => browse(field, history.at(-1), history.slice(0, -1))) : null,
          data.next ? button('Next page', () => browse(field, data.next, [...history, after])) : null,
          button('Close list', () => { resetBrowser(); repository.focus(); })));
    } catch (error) {
      if (!controller.signal.aborted) results.replaceChildren(p(error.message, 'form-error'),
        button('Try again', () => browse(field, after, history)));
    }
  }
  async function check() {
    const selected = selection();
    const controller = new AbortController();
    checking = controller;
    checkTag.disabled = true;
    for (const field of fields) field.result.replaceChildren();
    for (const field of fields) {
      const repository = repositoryPath(selected, field);
      field.result.replaceChildren(p('Checking tag…', 'hint'));
      try {
        const data = await api('/registries/' + selected.id + '/browse', { repository, tag: tag.value }, controller.signal);
        if (controller.signal.aborted || !preview.isConnected) return;
        field.result.replaceChildren(p('This tag already exists. Pushing may replace it.', 'hint'), node('code', {}, data.reference));
      } catch {
        if (controller.signal.aborted || !preview.isConnected) return;
        field.result.replaceChildren(p('Tag unconfirmed. It may be new or inaccessible. Check read access or choose another tag.', 'hint'));
      }
    }
    checkTag.disabled = false;
  }
  for (const field of fields) {
    field.results = node('div', { class: 'stack', 'aria-live': 'polite' });
    field.browse = button('Browse repositories', () => browse(field), 'text-action');
    field.browse.setAttribute('aria-label', 'Browse repositories for ' + field.title);
  }
  for (const field of [registry, tag, ...fields.map(f => f.repository)]) field.oninput = update;
  update();
  const title = previous === undefined ? 'Build & Push' : 'Push images';
  task(title, [label('Container registry', registry),
    ...fields.map(f => node('div', {}, label('Repository for ' + f.title, f.repository), f.browse, f.results)),
    label('Tag', tag, paired ? 'One tag applies to all images. Choose a separate repository for each.' : null),
    preview, node('div', {}, checkTag),
    p(paired ? 'Studio checks all archives first. Each upload is separate, so one image may be published even if another fails. Check visibility and existing tags before pushing.'
      : 'Only verified images will be uploaded. Existing tags may be replaced. Check repository visibility before pushing.', 'hint')],
    title, async () => {
      const images = fields.map(f => ({ target: f.target, repository: f.repository.value.trim() }));
      await send({ registryId: registry.value, images, tag: tag.value });
    });
  registry.closest('dialog')?.addEventListener('close', () => {
    browsing?.abort();
    checking?.abort();
  }, { once: true });
}

export function pushPanel(ui, push) {
  const { panel, p, node, status } = ui;
  const paired = push.images.length > 1;
  const count = push.images.filter(image => image.digest).length;
  return panel('Registry push', node('div', { class: 'pills action-foot' }, status(push.status), p(push.registry.name),
    paired ? p(count + ' of ' + push.images.length + ' verified', 'hint') : null),
    push.message ? p(push.message, 'form-error') : null,
    ...push.images.map(image => {
      const digest = image.digest ?? image.previousDigest;
      const confirmed = digest && image.reference.endsWith(':' + push.tag);
      const pinned = confirmed ? image.reference.slice(0, -push.tag.length - 1) + '@' + digest : null;
      return node('div', { class: 'push-preview action-foot' },
        paired ? p(ui.displayTarget?.(image.target) ?? image.target) : null, node('code', {}, image.reference),
        pinned ? p(image.digest ? 'Verified digest' : 'Previously verified digest · current tag unconfirmed', 'hint') : p(image.digest ? 'Verified · ' + image.digest : 'Remote digest unconfirmed', 'hint'),
        pinned ? copyValue(ui, pinned, 'Copy pinned reference') : null);
    }));
}
