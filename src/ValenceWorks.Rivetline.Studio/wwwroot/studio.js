// Adapted from the Image Builder workbench's local API and job polling pattern.
const element = id => document.getElementById(id);
const terminal = new Set(['Verified', 'Failed', 'Interrupted']);
const phases = {
  Inputs: 'Preparing recipe inputs',
  PackageResolution: 'Verifying the baked packages',
  BaseResolution: 'Checking the pinned base image',
  Assembly: 'Assembling the image with Buildx',
  ArtifactVerification: 'Verifying the OCI archive',
  Completion: 'Receipt committed'
};

let settings;
let editions = [];
let selected;
let builds = [];
let activeBuild;
let refreshTimer;

async function request(path, body) {
  const options = body === undefined ? {} : {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Rivetline-Studio': '1' },
    body: JSON.stringify(body)
  };
  const response = await fetch('/api' + path, options);
  if (!response.ok) {
    const error = await response.json().catch(() => ({}));
    throw new Error(error.error || 'The Studio request failed.');
  }
  return response.json();
}

function notice(text = '', error = false) {
  element('notice').textContent = text;
  element('notice').classList.toggle('error', error);
}

function surfaceError(error) {
  notice(error.message, true);
}

function renderEditions() {
  element('no-editions').hidden = editions.length > 0;
  element('edition-list').replaceChildren(...editions.map(edition => {
    const link = document.createElement('a');
    link.className = 'edition-link';
    link.href = '#edition-' + edition.id;
    link.textContent = edition.name;
    if (edition.id === selected?.id) link.setAttribute('aria-current', 'page');
    const label = document.createElement('small');
    label.textContent = edition.helloEnabled ? 'Hello enabled' : 'Hello disabled';
    link.append(label);
    return link;
  }));
}

function updateSelected(edition) {
  selected = edition;
  element('edition-title').textContent = edition.name;
  element('edition-name').value = edition.name;
  element('platform').value = edition.platform;
  element('hello-enabled').checked = edition.helloEnabled;
  renderEditions();
}

async function select(id, updateLocation = false) {
  clearTimeout(refreshTimer);
  activeBuild = null;
  builds = [];
  selected = editions.find(edition => edition.id === id);
  element('welcome').hidden = Boolean(selected);
  element('edition-view').hidden = !selected;
  element('build-hello').textContent = editions.some(edition => edition.name === 'Hello') ? 'Open Hello' : 'Build Hello';
  renderEditions();
  renderBuild();
  if (selected) {
    updateSelected(selected);
    if (updateLocation) history.replaceState(null, '', '#edition-' + selected.id);
    await refreshBuilds(id);
  }
}

function renderBuild() {
  const build = builds.find(item => item.id === activeBuild);
  element('no-builds').hidden = Boolean(build);
  element('build-detail').hidden = !build;
  element('build-history-label').hidden = builds.length < 2;
  element('build-history').replaceChildren(...builds.map(item =>
    new Option(new Date(item.createdAt).toLocaleString() + ' · ' + item.status, item.id, false, item.id === activeBuild)
  ));
  if (!build) return;

  element('build-status').textContent = build.status;
  element('build-phase').textContent = [phases[build.phase], build.target].filter(Boolean).join(' · ');
  const failure = build.failure;
  element('build-error').textContent = failure
    ? [failure.category, failure.target, failure.diagnostic].filter(Boolean).join(' · ')
    : build.status === 'Interrupted' ? 'The worker restarted. Start a new build to try again.' : '';
  const image = build.receipt?.targets[0];
  element('build-result').hidden = !image;
  if (!image) return;

  element('image-platform').textContent = image.platform;
  element('replay-platform').textContent = image.platform;
  element('image-archive').textContent = image.archive;
  element('image-digest').textContent = image.imageManifestDigest;
  for (const [id, kind] of Object.entries({
    'download-bundle': 'bundle', 'download-image': 'oci', 'download-lock': 'lock', 'download-receipt': 'receipt'
  })) element(id).href = `/api/builds/${build.id}/downloads/${kind}`;
}

async function refreshBuilds(editionId) {
  const current = await request(`/editions/${editionId}/builds`);
  if (selected?.id !== editionId) return;
  const historyMenu = element('build-history');
  builds = current;
  if (!builds.some(build => build.id === activeBuild)) activeBuild = builds[0]?.id;
  // Updating the native select while the user is choosing would close it.
  if (document.activeElement !== historyMenu) renderBuild();
  if (builds.some(build => !terminal.has(build.status))) {
    clearTimeout(refreshTimer);
    refreshTimer = setTimeout(() => refreshBuilds(editionId).catch(surfaceError), 900);
  }
}

function recipeInput() {
  return {
    name: element('edition-name').value,
    platform: element('platform').value,
    helloEnabled: element('hello-enabled').checked
  };
}

async function startBuild(edition) {
  const job = await request(`/editions/${edition.id}/builds`, {});
  if (selected?.id !== edition.id) return;
  activeBuild = job.id;
  await refreshBuilds(edition.id);
}

element('build-hello').addEventListener('click', async event => {
  const button = event.currentTarget;
  button.disabled = true;
  notice();
  try {
    const existing = editions.find(edition => edition.name === 'Hello');
    if (existing) {
      await select(existing.id, true);
      return;
    }
    const hello = await request('/editions', { name: 'Hello', platform: settings.defaultPlatform, helloEnabled: true });
    editions.push(hello);
    await select(hello.id, true);
    await startBuild(hello);
  } catch (error) {
    surfaceError(error);
  } finally {
    button.disabled = false;
  }
});

element('recipe-form').addEventListener('submit', async event => {
  event.preventDefault();
  const editionId = selected?.id;
  const buttons = [element('build-edition'), element('save-edition')];
  for (const button of buttons) button.disabled = true;
  notice();
  try {
    const saved = await request(`/editions/${editionId}`, recipeInput());
    editions = editions.map(edition => edition.id === saved.id ? saved : edition);
    if (selected?.id !== saved.id) return;
    updateSelected(saved);
    if (event.submitter === element('build-edition')) await startBuild(saved);
    else notice('Recipe saved.');
  } catch (error) {
    surfaceError(error);
  } finally {
    for (const button of buttons) button.disabled = false;
  }
});

element('duplicate').addEventListener('click', () => {
  element('duplicate-error').textContent = '';
  element('duplicate-name').value = (selected.name + ' copy').slice(0, 60);
  element('duplicate-dialog').showModal();
  element('duplicate-name').select();
});
element('close-duplicate').addEventListener('click', () => element('duplicate-dialog').close());
element('duplicate-form').addEventListener('submit', async event => {
  event.preventDefault();
  const button = event.submitter;
  button.disabled = true;
  try {
    const copy = await request(`/editions/${selected.id}/duplicate`, { name: element('duplicate-name').value });
    editions.push(copy);
    element('duplicate-dialog').close();
    notice();
    await select(copy.id, true);
    element('edition-name').focus();
  } catch (error) {
    element('duplicate-error').textContent = error.message;
  } finally {
    button.disabled = false;
  }
});
element('build-history').addEventListener('change', event => {
  activeBuild = event.currentTarget.value;
  renderBuild();
});
element('build-history').addEventListener('blur', renderBuild);

function currentEdition() {
  return location.hash.startsWith('#edition-') ? location.hash.slice('#edition-'.length) : null;
}

window.addEventListener('hashchange', () => {
  notice();
  select(currentEdition()).catch(surfaceError);
});

async function openWorkspace() {
  [settings, editions] = await Promise.all([request('/settings'), request('/editions')]);
  element('platform').replaceChildren(...settings.platforms.map(platform => new Option(platform)));
  element('base-version').textContent = settings.baseVersion;
  element('base-image').textContent = settings.baseImage;
  element('package-source').textContent = settings.package.source;
  element('sample-package').textContent = settings.package.id + ' ' + settings.package.version;
  element('build-hello').disabled = false;
  await select(currentEdition() ?? editions[0]?.id, true);
}

openWorkspace().catch(surfaceError);
