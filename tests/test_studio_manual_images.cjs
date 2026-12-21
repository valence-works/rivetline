// Run against a disposable local workspace with Hello enabled. No registry writes.
// node tests/test_studio_manual_images.cjs http://127.0.0.1:5187 [--build]
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const { execFileSync } = require('node:child_process');

async function verify(page, origin, build) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const api = async (path, data) => {
    const url = origin + '/api/' + path;
    const response = data === undefined ? await page.request.get(url)
      : await page.request.post(url, { data, headers: { 'X-Rivetline-Studio': '1' } });
    if (!response.ok()) throw new Error(await response.text());
    return response.json();
  };
  const button = name => page.getByRole('button', { name, exact: true });
  const click = name => button(name).click();
  const image = page.getByLabel('Image name');
  const stamp = Date.now();
  const settings = await api('settings');
  const source = await api('package-sources', { name: 'Image packages ' + stamp });
  const archive = execFileSync('python3', ['-c',
    'from test_studio import package_fixture; import sys; sys.stdout.buffer.write(package_fixture("Example.Studio"))'], { cwd: __dirname });
  const pin = await api('package-sources/' + source.id + '/packages', archive);
  const platform = settings.defaultPlatform;
  const base = await api('bases', { name: 'UI host ' + stamp,
    reference: process.env.SECOND_IMAGE_BASE || settings.baseImage, platforms: [platform] });
  const original = await api('editions', { name: 'Demo ' + stamp, platform, helloEnabled: true });
  const read = async () => (await api('editions')).find(r => r.id === original.id);
  await page.goto(origin + '/#/recipes/' + original.id);
  await click('Edit recipe');
  await click('Add image');
  await image.fill('studio');
  await page.getByLabel('Pinned base image').selectOption(base.id);
  await page.getByLabel('Package source', { exact: true }).selectOption(source.id);
  await page.getByLabel('Include Example.Studio').check();
  await page.getByLabel('Resolve dependencies with NuGet').check();
  await page.getByText('Startup and shell settings', { exact: true }).click();
  await page.getByLabel('Shell settings JSON').fill('{');
  await click('Edit demo-' + stamp);
  await click('Review recipe');
  assert.equal(await image.inputValue(), 'studio');
  await page.getByLabel('Shell settings JSON').fill('{"CShells":{"Shells":{}}}');
  await click('Edit demo-' + stamp);
  await image.fill('studio');
  await click('Review recipe');
  await page.getByText('Choose a unique image name.').first().waitFor();
  await image.fill('backend');
  await click('Edit studio');
  assert.equal(await page.getByLabel('Pinned base image').inputValue(), base.id);
  assert(await page.getByLabel('Include Example.Studio').isChecked());
  await click('Add image');
  await image.fill('discard');
  await click('Remove discard');
  await click('Remove image');
  assert.equal(await page.locator('.image-row').count(), 2);
  if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/edit.png', fullPage: true });
  await page.setViewportSize({ width: 360, height: 800 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await click('Review recipe');
  await button('Approve resolution').waitFor({ timeout: 60000 });
  assert(await button('Save changes').isHidden());
  assert.equal(await page.locator('.image-review').count(), 2);
  assert.deepEqual(await read(), original);
  await click('Approve resolution');
  await page.setViewportSize({ width: 1250, height: 900 });
  if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/review.png', fullPage: true });
  await click('Save changes');
  await button('Edit recipe').waitFor();
  const saved = await read();
  const [second] = saved.additionalImages;
  assert.equal(saved.imageName, 'backend');
  for (const key of ['id', 'baseId', 'sourceId', 'platform', 'packages', 'helloEnabled', 'shellsJson', 'startup', 'dependencyReviewId'])
    assert.deepEqual(saved[key], original[key], key);
  assert.equal(second.name, 'studio');
  assert.equal(second.sourceId, source.id);
  assert.deepEqual(second.packages, [pin]);
  assert(second.dependencyReviewId && second.shellsJson);
  await page.reload();
  await click('Edit recipe');
  await click('Remove backend');
  await click('Remove image');
  assert.equal(await image.inputValue(), 'studio');
  await click('Cancel');
  await button('Review build').waitFor();
  assert.deepEqual(await read(), saved);
  await click('Review build');
  await button('Build 2 images').waitFor();
  if (settings.registryPublishing) {
    await page.route('**/api/registries', route => route.fulfill({ json: [
      { id: 'example', name: 'Example registry', host: 'registry.example.org', namespace: 'team' }
    ] }));
    await click('More build options');
    await click('Build & Push…');
    assert.equal(await page.getByLabel('Repository for backend').inputValue(), 'demo-' + stamp + '-backend');
    assert.equal(await page.getByLabel('Repository for studio').inputValue(), 'demo-' + stamp + '-studio');
    await page.keyboard.press('Escape');
  }
  if (build) {
    await click('Build 2 images');
    await page.waitForURL('**/#/builds/*');
    const id = page.url().split('/').at(-1);
    console.log('Build ' + id);
    await page.getByRole('link', { name: 'Studio OCI' }).waitFor({ timeout: 180000 });
    await page.getByRole('link', { name: 'Backend OCI' }).waitFor();
    const job = await api('builds/' + id);
    assert.equal(job.status, 'Verified');
    assert.deepEqual(job.receipt.targets.map(t => [t.name, t.baseImage, t.packages.map(p => p.id)]),
      [['backend', settings.baseImage, [settings.package.id]], ['studio', base.reference, [pin.id]]]);
    if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/build.png', fullPage: true });
  }
  assert.deepEqual(errors, []);
  console.log('Passed single-image upgrade, independent packages and approvals, validation, removal, cancellation and reload.');
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage({ colorScheme: 'dark', viewport: { width: 1250, height: 900 } }),
      process.argv[2], process.argv.includes('--build'));
  } finally { await browser.close(); }
})();
