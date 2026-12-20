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

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage(), process.argv[2]);
    console.log('Workspace suggestions, returning users, owner connections and scoped CI downloads passed.');
  } finally {
    await browser.close();
  }
})();
