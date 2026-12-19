const root = '#/registries';
const path = entry => [entry.host, entry.namespace].filter(Boolean).join('/');
const slug = name => name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'recipe';
export const publishing = build => ['Waiting', 'Queued', 'Running'].includes(build.push?.status);

function register(ui, existing, done) {
  const { task, node, label, p, api } = ui;
  const name = node('input', { required: true, maxlength: 60, placeholder: 'Team registry' });
  const host = node('input', { required: true, placeholder: 'docker.io', spellcheck: false, autocapitalize: 'none' });
  const namespace = node('input', { placeholder: 'myteam', spellcheck: false, autocapitalize: 'none' });
  const username = node('input', { autocomplete: 'off', required: !!existing, maxlength: 256 });
  const secret = node('input', { type: 'password', autocomplete: 'new-password', required: !!existing, maxlength: 16384 });
  const fields = existing ? [p(path(existing))] : [
    label('Registry name', name), label('Registry host', host, 'Use docker.io, myteam.azurecr.io or another HTTPS registry host.'),
    label('Namespace', namespace, 'Your Docker Hub username, organization or an optional repository prefix.')];
  task(existing ? 'Update credentials' : 'Add registry', [...fields, label('Username or client ID', username),
    label('Access token or password', secret),
    p('Credentials are encrypted on this worker. ' + (existing ? '' : 'Leave both fields empty for anonymous access.'), 'hint')],
    existing ? 'Update credentials' : 'Add registry', async () => {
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
  view.replaceChildren(heading('Container registries', 'Choose where to push verified images when you build or from a completed build.',
    [button('Add registry', () => register(ui, null, refresh), 'primary')]), body);
  const items = await api('/registries');
  if (!items.length) body.append(node('div', { class: 'empty' }, 'Connect Docker Hub, Azure Container Registry or another OCI registry.'));
  for (const entry of items) {
    body.append(node('article', { class: 'panel catalog-entry' },
      node('div', { class: 'catalog-identity' }, node('div', {}, node('h2', {}, entry.name), node('code', {}, path(entry))),
        node('span', { class: 'status' }, entry.authenticated ? 'Credentials saved' : 'Anonymous')),
      node('div', { class: 'actions' }, button('Update credentials', () => register(ui, entry, refresh)),
        button('Remove', () => task('Remove registry', [p('Remove ' + entry.name + ' and its saved credentials from this worker? Published images will stay in the registry.')],
          'Remove registry', async () => { await api('/registries/' + entry.id + '/remove', {}); await refresh(); })))));
  }
}

export function buildControl(ui, primary, open) {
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
  const { node, label, p, task, api, showError } = ui;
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
    const repository = node('input', { required: true, spellcheck: false, maxlength: 240,
      pattern: '[a-z0-9]+(?:(?:[._]|/|__|-+)[a-z0-9]+)*', title: 'Enter a lowercase repository path.',
      value: saved?.repository ?? (targets?.length > 1 ? slug(name) + '-' + slug(target) : slug(name)) });
    return { target, repository };
  });
  const preview = node('div', { class: 'push-preview', 'aria-live': 'polite' });
  function update() {
    const selected = entries.find(e => e.id === registry.value);
    if (!selected) return preview.replaceChildren();
    preview.replaceChildren(...fields.map(f => node('code', {}, path(selected) + '/' + f.repository.value + ':' + (tag.value || '<tag>'))));
  }
  for (const field of [registry, tag, ...fields.map(f => f.repository)]) field.oninput = update;
  update();
  const title = previous === undefined ? 'Build & Push' : 'Push images';
  task(title, [label('Container registry', registry), ...fields.map(f => label('Repository for ' + f.target, f.repository)),
    label('Tag', tag), preview, p('Only verified images will be uploaded. Existing tags may be replaced. Check repository visibility before pushing.', 'hint')],
    title, async () => {
      const images = fields.map(f => ({ target: f.target, repository: f.repository.value.trim() }));
      if (new Set(images.map(i => i.repository)).size !== images.length) throw new Error('Use a different repository for each image.');
      await send({ registryId: registry.value, images, tag: tag.value });
    });
}

export function pushPanel(ui, push) {
  const { panel, p, node, status } = ui;
  return panel('Registry push', node('div', { class: 'pills action-foot' }, status(push.status), p(push.registry.name)),
    push.message ? p(push.message, 'form-error') : null,
    ...push.images.map(image => node('div', { class: 'push-preview action-foot' }, node('code', {}, image.reference),
      image.digest ? p('Verified · ' + image.digest, 'hint') : p('Remote digest unconfirmed', 'hint'))));
}
