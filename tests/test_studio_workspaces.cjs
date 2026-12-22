// Run against a local Studio. Browser fixtures intercept all cloud requests.
// node tests/test_studio_workspaces.cjs http://127.0.0.1:5187
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(5000);
  let suggestedWorkspaceName = 'Sipke’s workspace';
  const workspaces = [];
  const submissions = [];
  await page.route(origin + '/cloud', route =>
    route.fulfill({ json: { signedIn: true, suggestedWorkspaceName } }));
  await page.route(origin + '/cloud/workspaces', route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: workspaces });
    submissions.push(route.request().postDataJSON());
    return route.fulfill({ status: 400, json: { error: 'Try another name.' } });
  });

  await page.goto(origin);
  const name = page.getByRole('textbox', { name: /Workspace name/ });
  const create = page.getByRole('button', { name: 'Create workspace' });
  assert.equal(await name.inputValue(), suggestedWorkspaceName);
  assert.deepEqual(submissions, []);
  await create.click();
  await page.getByText('Try another name.').waitFor();
  assert.deepEqual(submissions, [{ name: suggestedWorkspaceName }]);
  await name.fill('Team workspace');
  await create.click();
  await page.getByText('Try another name.').waitFor();
  assert.equal(await name.inputValue(), 'Team workspace');
  assert.deepEqual(submissions[1], { name: 'Team workspace' });

  suggestedWorkspaceName = undefined;
  await page.reload();
  assert.equal(await name.inputValue(), 'My workspace');
  suggestedWorkspaceName = 'Sipke’s workspace';
  workspaces.push({ id: 'existing', name: 'Existing team', role: 'Member' });
  await page.goto(origin + '/?workspace=unavailable');
  await page.getByRole('link', { name: 'Existing team' }).waitFor();
  assert.equal(await name.inputValue(), '');
  assert.equal(submissions.length, 2);

  const workspace = workspaces[0];
  const base = { name: 'Stock host', id: 'zero', platforms: ['linux/amd64'], reference: 'stock' };
  const requests = [];
  await page.route(origin + '/api/w/existing/**', route => {
    const resource = new URL(route.request().url()).pathname.split('/').pop();
    requests.push(resource);
    const owner = workspace.role === 'Owner';
    const settings = { templates: { manual: true, hello: true }, sampleSource: { id: 'zero', name: 'Hello' },
      gitRecipes: owner, registryPublishing: owner, cloudConnections: true, defaultPlatform: base.platforms[0],
      platforms: base.platforms, package: { id: 'Hello', version: '1' } };
    return route.fulfill({ json: resource === 'settings' ? settings : resource === 'bases' ? [base] : [] });
  });
  await page.goto(origin + '/?workspace=existing#/registries');
  await page.waitForURL('**#/recipes');
  assert(!requests.includes('registries'));
  assert.equal(await page.locator('#navigation [data-section="registries"]:visible').count(), 0);
  workspace.role = 'Owner';
  await page.goto(origin + '/?workspace=existing&owner=true#/registries');
  await page.getByRole('button', { name: 'Add registry' }).click();
  await page.getByText(/Azure Key Vault/).waitFor();
  assert.deepEqual(await page.locator('dialog select option').allTextContents(), ['Docker Hub', 'Azure Container Registry']);
  await page.keyboard.press('Escape');
  await page.goto(origin + '/?workspace=existing&owner=true#/repositories');
  await page.getByRole('button', { name: 'Link repository' }).click();
  await page.getByText(/Azure Key Vault/).waitFor();
  assert(requests.includes('git-repositories'));
  await page.keyboard.press('Escape');
  await page.route(origin + '/api/w/existing/git-repositories**', route => {
    const path = new URL(route.request().url()).pathname;
    const link = { id: 'demo', branch: 'main', folder: 'recipes', remote: 'https://github.com/team/demo.git' };
    if (path.endsWith('/builds/verified')) return route.fulfill({ json: {
      name: 'Hello', recipeSha256: 'sha256:example', content: '{"targets":[{"context":"app"}]}' } });
    if (path.endsWith('/demo/recipes')) return route.fulfill({ json: { revision: '0123456789', recipes: [] } });
    return route.fulfill({ json: [link] });
  });
  await page.goto(origin + '/?workspace=existing&owner=true#/repositories/demo?build=verified');
  const bundle = page.getByRole('link', { name: 'Download CI bundle' });
  assert.equal(await bundle.getAttribute('href'), '/api/w/existing/builds/verified/downloads/bundle');
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
}

async function verifyPrivateFeeds(page, origin) {
  const sources = [];
  const posts = [];
  const settings = { templates: { manual: true }, sampleSource: { id: 'zero' }, cloudConnections: true,
    feedOwner: true, privateFeeds: true, approvedFeeds: ['https://api.nuget.org/v3/index.json'],
    defaultPlatform: 'linux/amd64', platforms: ['linux/amd64'] };
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [{ id: 'team', name: 'Team', role: 'Owner' }] }));
  await page.route(origin + '/api/w/team/**', route => {
    const key = new URL(route.request().url()).pathname.slice('/api/w/team/'.length);
    if (key === 'package-sources' && route.request().method() === 'POST') {
      const input = route.request().postDataJSON();
      posts.push(input);
      const { credentials, ...entry } = input;
      sources.push({ id: 'private', authenticated: !!credentials, ...entry });
      return route.fulfill({ json: sources[0] });
    }
    return route.fulfill({ json: ({ settings, 'package-sources': sources, 'package-sources/private/browse': { packages: [] } })[key] ?? [] });
  });
  const click = name => page.getByRole('button', { name, exact: true }).click();
  await page.goto(origin + '/?workspace=team#/sources');
  await click('Connect NuGet feed');
  const provider = page.getByRole('combobox', { name: 'Feed provider' });
  await provider.selectOption('Azure Artifacts');
  await page.getByText(/Azure Key Vault/).waitFor();
  assert(await page.locator('dialog[open]').evaluate(dialog => dialog.scrollWidth <= dialog.clientWidth));
  await page.getByLabel('Feed username').fill('reader');
  await page.getByLabel(/Password or read token/).fill('discard');
  await provider.selectOption('Feedz');
  assert.equal(await page.getByLabel(/Password or read token/).inputValue(), '');
  await provider.selectOption('Azure Artifacts');
  await page.getByLabel('NuGet v3 index URL').fill('https://f.feedz.io/team/library/nuget/index.json');
  await page.getByLabel('Package source name').fill('Internal packages');
  await page.getByLabel('Feed username').fill('reader');
  await page.getByLabel(/Password or read token/).fill('fixture-secret');
  await click('Verify and connect');
  await page.getByText('Use the NuGet v3 URL from Azure Artifacts.').waitFor();
  assert.equal(posts.length, 0);
  const location = 'https://pkgs.dev.azure.com/team/project/_packaging/private/nuget/v3/index.json';
  await page.getByLabel('NuGet v3 index URL').fill(location);
  await click('Verify and connect');
  await page.getByRole('button', { name: 'Disconnect feed' }).waitFor();
  assert.deepEqual(posts, [{ name: 'Internal packages', kind: 'NuGet', location,
    protocol: 3, credentials: { username: 'reader', secret: 'fixture-secret' } }]);
  assert(!await page.locator('body').evaluate(body => body.innerText.includes('fixture-secret')));
  settings.privateFeeds = settings.feedOwner = false;
  await page.goto(origin + '/?workspace=team&member=true#/sources');
  await click('Connect NuGet feed');
  assert.deepEqual(await page.locator('dialog select option').allTextContents(), ['Choose a feed', 'NuGet.org']);
  await page.keyboard.press('Escape');
}

async function verifyRegistryBases(page, origin) {
  page.setDefaultTimeout(5000);
  const registry = { id: 'private', host: 'orders.azurecr.io', namespace: 'team', name: 'Orders ACR', authenticated: true };
  const manifest = 'sha256:' + 'b'.repeat(64);
  const pin = registry.host + '/team/backend@' + manifest;
  const settings = { applicationOwner: true, applicationLibrary: true, applicationBundles: true, cloudConnections: true,
    templates: { manual: true }, sampleSource: { id: 'zero' }, registryBases: true, registryPublishing: false,
    workspaceImages: [], approvedImages: [], defaultPlatform: 'linux/amd64', platforms: ['linux/amd64'] };
  const bases = [];
  const posts = [];
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [{ id: 'team', name: 'Team', role: 'Owner' }] }));
  await page.route(origin + '/api/w/team/**', route => {
    const key = new URL(route.request().url()).pathname.slice('/api/w/team/'.length);
    if (key.endsWith('/browse')) {
      const query = route.request().postDataJSON();
      const platforms = query.tag === 'arm' ? { 'linux/arm64': manifest } : { 'linux/amd64': manifest };
      return route.fulfill({ json: { reference: registry.host + '/' + query.repository + '@sha256:' + 'a'.repeat(64), platforms } });
    }
    if (key === 'bases/registry') {
      const request = route.request().postDataJSON();
      posts.push(request);
      bases.push({ name: request.name, id: 'backend', reference: request.reference, platforms: ['linux/amd64'] });
      settings.workspaceImages = [request.reference];
      return route.fulfill({ json: bases[0] });
    }
    return route.fulfill({ json: ({ settings, bases, registries: [registry], 'application-bundles': {} })[key] ?? [] });
  });
  const click = name => page.getByRole('button', { name, exact: true }).click();
  await page.goto(origin + '/?workspace=team#/bases');
  await page.getByRole('link', { name: 'Add from registry' }).click();
  await page.getByLabel('Registry', { exact: true }).selectOption('private');
  await page.getByText('orders.azurecr.io/team', { exact: true }).waitFor();
  await page.getByLabel('Repository path').fill('backend');
  await page.getByLabel('Image tag or digest').fill('arm');
  await click('Look up');
  await page.getByText(/no compatible Linux/).waitFor();
  assert.equal(await page.getByRole('button', { name: 'Register base image' }).count(), 0);
  await page.getByLabel('Image tag or digest').fill('v1');
  await click('Look up');
  await page.getByText(pin, { exact: true }).waitFor();
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await click('Register base image');
  assert(await page.locator('dialog[open]').evaluate(dialog => dialog.scrollWidth <= dialog.clientWidth));
  await click('Verify and register');
  assert.equal(posts.length, 0);
  await page.getByRole('checkbox', { name: /I trust this image/ }).check();
  await click('Verify and register');
  await page.getByRole('link', { name: 'Create host definition' }).click();
  assert.deepEqual(posts, [{ name: 'backend v1', reference: pin, registryId: registry.id }]);
  assert.equal(await page.getByLabel(/Pinned image reference/).inputValue(), pin);
  assert.equal(await page.getByRole('combobox', { name: 'Base image', exact: true }).inputValue(), 'backend');
}

async function verifyApplications(page, origin) {
  page.setDefaultTimeout(5000);
  const key = '6124118a-ea9e-40af-8525-c1665ef8573e';
  const user = { id: 'existing', name: 'Team', role: 'Owner' };
  const summary = { name: 'Orders', id: 'orders', version: '1.0.0', capability: 'Reporting',
    variants: [{ name: 'Orders', targets: [{ name: 'API', platform: 'linux/amd64' }] }],
    templates: ['Standard'], presets: ['Base'], contributions: ['List'] };
  const requested = [];
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [user] }));
  await page.route(origin + '/api/w/existing/**', route => {
    const url = new URL(route.request().url());
    const applicationKey = url.searchParams.get('application') || 'generic';
    const owner = user.role === 'Owner';
    const name = url.pathname.split('/').pop();
    requested.push([name, applicationKey]);
    const settings = { applicationKey, applicationLibrary: true, applicationOwner: owner, applicationBundles: owner,
      templates: { manual: true, hello: false }, sampleSource: { id: 'zero' }, platforms: ['linux/amd64'] };
    const responses = { settings, applications: { applications: [{ key, summary, editable: true }],
      foundation: { name: 'Optional foundation', targets: { server: 'Backend' }, capability: 'Timers' } },
      'application-bundles': { plannerRevision: 'operator' } };
    return route.fulfill({ json: responses[name] ?? [] });
  });
  await page.goto(origin + '/?workspace=existing#/applications');
  const orders = page.locator('article').filter({ hasText: 'Orders' });
  await page.getByRole('link', { name: 'Create application', exact: true }).waitFor();
  await page.getByRole('heading', { name: 'Optional foundation' }).waitFor();
  const version = orders.getByRole('link', { name: 'Create new version' });
  assert.equal(await version.getAttribute('href'), '#/applications/design?from=' + key);
  await page.setViewportSize({ width: 390, height: 844 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  user.role = 'Member';
  requested.length = 0;
  await orders.getByRole('link', { name: 'Open application' }).click();
  await page.waitForURL('**application=' + key + '#/recipes');
  await page.locator('h1').waitFor();
  await page.goto(origin + '/?workspace=existing&application=' + key + '#/applications');
  await orders.waitFor();
  assert(requested.some(([name]) => name === 'editions'));
  assert(requested.every(([name, value]) => value === key && name !== 'application-bundles'));
  assert.equal(await version.count(), 0);
  assert(await page.locator('#navigation [data-section="contributions"]').evaluate(link => link.hidden));
  assert.equal(await page.getByRole('link', { name: 'Create application', exact: true }).count(), 0);
}

async function verifyWorkspaceOpen(page, origin, width) {
  await page.setViewportSize({ width, height: 900 });
  page.setDefaultTimeout(5000);
  const key = '6124118a-ea9e-40af-8525-c1665ef8573e';
  const calls = [];
  let release;
  const delayed = new Promise(resolve => { release = resolve; });
  let fail = false;
  let admit;
  const membership = new Promise(resolve => { admit = resolve; });
  await page.addInitScript(() => {
    const original = window.fetch;
    window.unscoped = [];
    window.fetch = (url, options) => {
      if (String(url).startsWith('/api/') && !String(url).startsWith('/api/w/existing/')) window.unscoped.push(url);
      return original(url, options);
    };
  });
  await page.route(origin + '/cloud', r => r.fulfill({ json: { signedIn: true, workspaceSummary: true } }));
  await page.route(origin + '/cloud/workspaces', async r => {
    await membership;
    return r.fulfill({ json: [{ id: 'existing', name: 'Team', role: 'Owner' }] });
  });
  await page.route(origin + '/api/w/existing/**', async r => {
    const url = new URL(r.request().url());
    const name = url.pathname.split('/').pop();
    calls.push(name);
    if (name === 'workspace-summary') {
      await delayed;
      if (fail) return r.fulfill({ status: 503, json: { error: 'Please retry.' } });
      const selected = url.searchParams.get('application') === key;
      return r.fulfill({ json: {
        settings: { templates: {}, applicationLibrary: true, applicationOwner: true,
          customApplication: selected, application: selected ? { name: 'Orders' } : null },
        recipes: [], bases: [], sources: [], builds: []
      } });
    }
    if (name === 'composition-inspection') return r.fulfill({ json: {
      catalog: '{"contributions":[]}', mappings: '{"rules":[]}', baseline: { targets: [] }
    } });
    if (name === 'applications') return r.fulfill({ json: { applications: [
      { key, summary: { name: 'Orders', version: '1.0.0' } },
      { key: 'old', archived: true, summary: { name: 'Archived', version: '0.1.0' } }
    ] } });
    return r.fulfill({ json: [] });
  });
  const checking = page.waitForRequest(origin + '/cloud/workspaces');
  await page.goto(origin + '/?workspace=existing#/recipes');
  await checking;
  await page.evaluate(() => new Promise(resolve => {
    window.addEventListener('hashchange', () => resolve(), { once: true });
    location.hash = '#/capabilities';
  }));
  assert.deepEqual(await page.evaluate(() => window.unscoped), []);
  admit();
  await page.getByText('Opening Capabilities in Team…').waitFor();
  await page.evaluate(() => { location.hash = '#/presets'; });
  await page.getByText('Opening Application presets in Team…').waitFor();
  await page.evaluate(() => { location.hash = '#/capabilities'; });
  await page.getByText('Opening Capabilities in Team…').waitFor();
  release();
  const choice = page.getByRole('link', { name: 'Orders · v1.0.0' });
  await choice.waitFor();
  assert.deepEqual(calls, ['workspace-summary', 'applications']);
  assert.equal(await page.getByText(/Archived/).count(), 0);
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  fail = true;
  await choice.click();
  await page.waitForURL('**application=' + key + '#/capabilities');
  await page.getByText('Please retry.').waitFor();
  fail = false;
  await page.getByRole('button', { name: 'Try again' }).click();
  await page.getByRole('link', { name: 'Suggest capabilities' }).waitFor();
  assert.equal(calls.filter(n => n === 'workspace-summary').length, 3);
  assert(!calls.some(n => ['editions', 'settings', 'bases', 'package-sources', 'builds'].includes(n)));
  await page.goto(origin + '/?workspace=existing#/presets');
  await choice.waitFor();
  const menu = page.locator('#menu-toggle');
  if (await menu.isVisible()) await menu.click();
  const contributions = page.locator('#navigation [data-section="contributions"]');
  await contributions.click();
  await page.getByRole('heading', { name: 'Contributions', exact: true }).waitFor();
  await choice.click();
  await page.waitForURL('**application=' + key + '#/contributions');
  await page.getByRole('searchbox', { name: 'Search contributions' }).waitFor();
  assert(!await contributions.evaluate(link => link.hidden));
  await page.close();
}

async function verifySwitch(page, origin, width) {
  await page.setViewportSize({ width, height: 844 });
  page.setDefaultTimeout(5000);
  const teams = [{ id: 'one', name: 'Team One', role: 'Owner' }, { id: 'two', name: 'Team Two', role: 'Member' }];
  const zero = '00000000-0000-0000-0000-000000000000';
  const base = { name: 'Stock host', id: zero, platforms: ['linux/amd64'], reference: 'stock' };
  const settings = { templates: { manual: true, hello: true }, sampleSource: { id: zero, name: 'Hello', builtIn: true },
    defaultPlatform: base.platforms[0], platforms: base.platforms, package: { id: 'Hello', version: '1.0.0' } };
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: teams }));
  const requests = [];
  await page.route(origin + '/api/w/**', route => {
    const path = new URL(route.request().url()).pathname;
    requests.push(path);
    return route.fulfill({ json: path.endsWith('/settings') ? settings : path.endsWith('/bases') ? [base] : [] });
  });
  await page.goto(origin + '/?workspace=one#/recipes/new?preset=hello');
  const name = page.getByLabel('Recipe name');
  await name.fill('Unsaved greeting');
  const switcher = page.getByRole('button', { name: 'Workspaces' });
  const dialogs = [];
  page.on('dialog', async dialog => {
    dialogs.push(dialog.message());
    if (dialogs.length === 1) await dialog.dismiss();
    else await dialog.accept();
  });
  await switcher.click();
  assert.deepEqual(dialogs, ['Discard unsaved recipe changes?']);
  assert.equal(await name.inputValue(), 'Unsaved greeting');
  await page.route(origin + '/cloud/logout', route =>
    route.fulfill({ status: 503, json: { error: 'Could not sign out.' } }));
  await page.getByRole('button', { name: 'Sign out' }).click();
  await page.getByText('Could not sign out.').waitFor();
  assert.equal(await name.inputValue(), 'Unsaved greeting');
  assert.equal(dialogs.length, 2);
  await switcher.click();
  await page.getByRole('link', { name: 'Team Two' }).click();
  await page.waitForURL('**/?workspace=two#/recipes');
  await page.getByRole('heading', { name: 'Recipes', exact: true }).waitFor();
  assert.equal(dialogs.length, 3);
  assert(requests.includes('/api/w/two/settings'));
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.close();
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage(), process.argv[2]);
    for (const width of [1366, 390]) await verifySwitch(await browser.newPage(), process.argv[2], width);
    await verifyApplications(await browser.newPage(), process.argv[2]);
    for (const width of [1113, 390]) await verifyWorkspaceOpen(await browser.newPage(), process.argv[2], width);
    for (const width of [1366, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 844 }, colorScheme: width === 390 ? 'dark' : 'light' });
      const feedPage = await browser.newPage({ viewport: { width, height: 844 }, colorScheme: width === 390 ? 'dark' : 'light' });
      await verifyPrivateFeeds(feedPage, process.argv[2]);
      await feedPage.close();
      await verifyRegistryBases(page, process.argv[2]);
      await page.close();
    }
    console.log('Workspace suggestions, safe switching, returning users, owner connections, private feed setup, verified registry bases and scoped CI downloads passed.');
  } finally {
    await browser.close();
  }
})();
