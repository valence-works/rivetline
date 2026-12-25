// Exercise the hosted path with fixture data only. No account or build is created.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin, platform) {
  const requests = [], errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(7500);
  const edition = { id: 'my-recipe', name: 'Hello', platform };
  const sha = '9'.repeat(64);
  const receipt = { builderVersion: '1.0.0', lockSha256: 'sha256:' + sha, targets: [
    { name: 'hello', platform, imageManifestDigest: 'sha256:' + sha, packages: [] }
  ] };
  const builds = ['new', 'middle', 'old'].map((id, i) => ({
    id, edition, receipt, status: 'Verified', createdAt: '2026-03-0' + (3 - i) + 'T09:00:00Z'
  }));
  builds[0].edition = { ...edition, helloEnabled: false };
  builds[2].edition = { ...edition, helloEnabled: true };
  builds[2].receipt = { ...receipt, lockSha256: 'sha256:' + '8'.repeat(64) };
  builds[0].output = [{ at: '2026-03-03T09:02:25Z', step: 'Verified' }];
  builds[1].requirementsDigest = 'sha256:' + '7'.repeat(64);
  builds.push({ ...builds[2], id: 'failed', receipt: null, status: 'Failed' });
  let signedIn = false;
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [{ id: 'ws', name: 'Team', role: 'Owner' }] }));
  await page.route(origin + '/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const prefix = '/api/w/ws/';
    const values = {
      settings: { templates: { hello: true, manual: true }, sampleSource: { name: 'Hello' } },
      editions: [edition], bases: [], 'package-sources': [], builds,
      'builds/new': builds[0], 'builds/middle': builds[1], 'editions/my-recipe/builds': builds
    };
    if (route.request().method() !== 'GET' || !path.startsWith(prefix) || !Object.hasOwn(values, path.slice(prefix.length))) {
      requests.push(path);
      return route.fulfill({ status: 404 });
    }
    return route.fulfill({ json: values[path.slice(prefix.length)] });
  });
  const fit = async () => assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.goto(origin);
  await page.getByText('Your first build').waitFor();
  await fit();
  signedIn = true;
  await page.goto(origin + '/?workspace=ws#/builds');
  const select = page.locator('tbody input[type=checkbox]');
  const compare = page.getByRole('link', { name: 'Compare selected' });
  await select.nth(0).check();
  await select.nth(3).check();
  assert.equal(await compare.count(), 0);
  await select.nth(3).uncheck();
  await select.nth(2).check();
  await compare.click();
  await page.getByText('Different locks', { exact: true }).waitFor();
  const first = page.locator('.comparison .change-list li').first();
  assert.match(await first.innerText(), /Hello endpoint/);
  assert.deepEqual(await first.locator('code').allTextContents(), ['Enabled', 'Disabled']);
  assert.equal(await page.getByLabel('Compare this build with').inputValue(), 'old');
  assert.equal(await page.getByText('Save recipe to Git').count(), 0);
  assert.equal(await page.getByText('Push to registry').count(), 0);
  await page.getByText('2m 25s including queue').waitFor();
  await page.getByText('Inputs and toolchain').click();
  await page.getByText('Set up a build pipeline').click();
  const commands = [];
  for (const provider of ['github', 'azure']) {
    await page.getByLabel('CI provider').selectOption(provider);
    const link = page.getByText('Download pipeline YAML');
    const yaml = decodeURIComponent((await link.getAttribute('href')).split(',')[1]);
    assert(yaml.includes(sha + '  distribution.lock.json'));
    assert(yaml.includes(' --locked --output replay'));
    assert(!yaml.includes('keelchart'));
    assert(yaml.includes(provider === 'github' ? 'workflow_dispatch' : 'trigger: none'));
    assert(yaml.includes(platform === 'linux/amd64' ? 'ubuntu-24.04' : provider === 'github' ? 'ubuntu-24.04-arm' : 'LinuxArm64'));
    commands.push(yaml.slice(yaml.indexOf('set -euo'), yaml.indexOf('repository-commit.txt')).replace(/\n +/g, '\n'));
    await fit();
  }
  assert.equal(commands[0], commands[1]);
  await page.goto(origin + '/?workspace=ws#/builds/middle');
  await page.getByText('Set up a build pipeline').click();
  await page.getByText(/writes application-requirements.json for the images it builds/).waitFor();
  assert((await page.getByText('Download pipeline YAML').getAttribute('href')).includes(encodeURIComponent(builds[1].requirementsDigest)));
  await fit();
  await page.goto(origin + '/?workspace=ws#/builds/new?compare=failed');
  await page.getByText(/selected build is unavailable/).waitFor();
  assert.deepEqual(errors, []);
  assert.deepEqual(requests, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1250, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 850 }, colorScheme: width === 390 ? 'dark' : 'light' });
      await verify(page, origin, width === 390 ? 'linux/arm64' : 'linux/amd64');
      await page.close();
    }
    console.log('Passed sign-in guide, build selection, missing comparison and both locked CI handoffs.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
