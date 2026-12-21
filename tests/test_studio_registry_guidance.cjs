// Run against local Studio. Registry API fixtures make this test independent of accounts and network.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  const digest = 'sha256:' + 'a'.repeat(64);
  const registry = { id: 'team', name: 'Development', host: 'registry.example.org:5000', namespace: 'team/apps' };
  const hub = { id: 'hub', name: 'Docker Hub', host: 'docker.io', namespace: 'demo' };
  const build = { id: 'one', status: 'Verified', createdAt: '2026-01-03T00:00:00Z', edition: { name: 'Demo', id: 'demo' },
    receipt: { targets: ['backend', 'studio'].map(name => ({ name, platform: 'linux/amd64', imageManifestDigest: digest, packages: [] })) } };
  const errors = [];
  let pushed;
  const hubChecks = [];
  page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(5000);
  await page.route(origin + '/cloud', route => route.fulfill({ status: 404 }));
  await page.route(origin + '/api/**', route => {
    const key = new URL(route.request().url()).pathname.slice(5);
    const routes = { settings: { templates: { manual: true }, registryPublishing: true, platforms: ['linux/amd64'] },
      bases: [], editions: [], builds: [], 'package-sources': [], registries: [registry, hub], 'builds/one': build, 'editions/demo/builds': [build] };
    if (key === 'registries/team/browse') {
      const query = route.request().postDataJSON();
      if (query.tag) {
        if (query.repository === 'team/apps/server') return route.fulfill({ json: { reference: registry.host + '/team/apps/server@' + digest } });
        return route.fulfill({ status: 400, json: { error: 'Cannot confirm this tag.' } });
      }
      return route.fulfill({ json: query.after ? { items: ['team/apps/server'] } : { items: [], next: 'other' } });
    }
    if (key === 'registries/hub/browse') {
      const query = route.request().postDataJSON();
      if (query.tag) hubChecks.push(query);
      return route.fulfill({ status: 400, json: { error: 'Cannot list this registry.' } });
    }
    if (key === 'builds/one/push') {
      pushed = route.request().postDataJSON();
      return route.fulfill({ json: build });
    }
    if (route.request().method() === 'GET' && Object.hasOwn(routes, key)) return route.fulfill({ json: routes[key] });
    errors.push(key);
    return route.fulfill({ status: 404 });
  });
  const click = name => page.getByRole('button', { name, exact: true }).click();
  const field = name => page.getByLabel(name);
  const fits = async () => assert(await page.locator('dialog').evaluate(el => el.scrollWidth <= el.clientWidth));
  await page.goto(origin + '/#/registries');
  await click('Add registry');
  await field('Provider').selectOption('Docker Hub');
  assert.equal(await field('Registry host').inputValue(), 'docker.io');
  assert(await field('Registry host').evaluate(input => input.readOnly));
  assert(await field('Namespace').evaluate(input => input.required));
  await field('Username or client ID').fill('sample');
  await field('Access token or password').fill('fixture');
  await field('Provider').selectOption('Azure Container Registry');
  assert.equal(await field('Username or client ID').inputValue(), '');
  assert.equal(await field('Access token or password').inputValue(), '');
  await field('Login server').fill('wrong.example.org');
  assert(await field('Login server').evaluate(input => input.validity.patternMismatch));
  await field('Login server').fill('myteam-123.azurecr.io');
  assert(await field('Login server').evaluate(input => input.validity.valid));
  await fits();
  await page.keyboard.press('Escape');
  await page.goto(origin + '/#/builds/one');
  await click('Push to registry');
  await field('Container registry').selectOption('team');
  await click('Browse repositories for backend');
  await click('Next page');
  await click('team/apps/server');
  assert.equal(await field('Repository for backend').inputValue(), 'server');
  await field('Tag').fill('v1');
  await page.getByText('registry.example.org:5000/team/apps/server:v1', { exact: true }).waitFor();
  await click('Check existing tags');
  const destination = reference => page.locator('.push-preview > div').filter({ has: page.getByText(reference, { exact: true }) });
  await destination('registry.example.org:5000/team/apps/server:v1').getByText(/This tag already exists/).waitFor();
  await destination('registry.example.org:5000/team/apps/demo-studio:v1').getByText(/Tag unconfirmed/).waitFor();
  await fits();
  await field('Tag').fill('v2');
  assert.equal(await page.getByText(/This tag already exists/).count(), 0);
  await field('Repository for studio').fill('server');
  assert(await field('Repository for studio').evaluate(input => input.validity.customError));
  await field('Container registry').selectOption('hub');
  await click('Browse repositories for studio');
  await page.getByText('Cannot list this registry.').waitFor();
  await field('Repository for studio').fill('team/studio');
  assert(await field('Repository for studio').evaluate(input => input.validity.customError));
  await field('Repository for studio').fill('studio');
  assert(await page.locator('#task-form').evaluate(form => form.checkValidity()));
  await page.getByText('docker.io/demo/studio:v2').waitFor();
  await fits();
  await page.keyboard.press('Escape');

  // A pasted Docker Hub repository replaces the recipe default for both checking and pushing.
  build.edition.name = 'Hello Azure';
  build.receipt.targets = [{ ...build.receipt.targets[0], name: 'hello-azure' }];
  await page.reload();
  await click('Push to registry');
  await field('Container registry').selectOption('hub');
  const repository = field('Repository for hello-azure');
  assert.equal(await repository.inputValue(), 'hello-azure');
  await field('Tag').fill('preview');
  let capture;
  const pending = new Promise(resolve => { capture = resolve; });
  await page.route('**/registries/hub/browse', capture, { times: 1 });
  await click('Check existing tags');
  const delayed = await pending;
  await destination('docker.io/demo/hello-azure:preview').getByText('Checking tag…').waitFor();
  await repository.fill('rivetline-hello');
  await delayed.fulfill({ json: { reference: 'docker.io/demo/hello-azure@' + digest } });
  await click('Check existing tags');
  const result = destination('docker.io/demo/rivetline-hello:preview');
  await result.getByText(/^Tag unconfirmed/).waitFor();
  assert.deepEqual(hubChecks, [{ repository: 'demo/rivetline-hello', tag: 'preview' }]);
  assert.doesNotMatch(await page.locator('.push-preview').innerText(), /hello-azure|Checking tag/);
  await fits();
  await click('Push images');
  await page.locator('dialog').waitFor({ state: 'hidden' });
  assert.deepEqual(pushed, { registryId: 'hub', images: [{ target: 'hello-azure', repository: 'rivetline-hello' }], tag: 'preview' });
  assert.deepEqual(errors, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1250, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 850 }, colorScheme: width === 390 ? 'dark' : 'light' });
      await verify(page, origin);
      await page.close();
    }
    console.log('Passed provider switching, paged destination discovery, validation and tag checks.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
