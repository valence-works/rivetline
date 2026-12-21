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
    'from test_studio import package_fixture; import sys; sys.stdout.buffer.write(package_fixture("Example.Studio", "Example.Shared"))'], { cwd: __dirname });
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
  await button('Edit demo-' + stamp).focus();
  await page.keyboard.press('Enter');
  assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Editing demo-' + stamp);
  assert.match(await button('Edit studio').innerText(), /Unsaved .*Needs review/);
  assert.deepEqual(await read(), original);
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
  await click('Back to recipe');
  await click('Add image');
  await image.fill('discard');
  await click('Back to recipe');
  await click('Remove discard');
  await click('Remove image');
  assert.equal(await page.locator('.image-row').count(), 2);
  if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/edit.png', fullPage: true });
  await page.setViewportSize({ width: 360, height: 800 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await click('Review recipe');
  await page.getByText('Resolution failed for studio').waitFor({ timeout: 60000 });
  assert(await button('Save changes').isHidden());
  assert.equal(await page.locator('.image-review').count(), 2);
  assert.deepEqual(await read(), original);
  assert(await button('More build options').isHidden());
  assert(await button('Save draft').isEnabled());
  if (process.env.SHOTS) {
    await page.evaluate(() => scrollTo(0, 0));
    await page.screenshot({ path: process.env.SHOTS + '/draft-mobile.png', fullPage: true });
  }
  await click('Save draft');
  await button('Review dependencies').waitFor();
  await page.getByText('Needs review').waitFor();
  assert(await button('Review build').isHidden());
  const draft = await read();
  assert(draft.isDraft);
  assert.equal(draft.additionalImages[0].pendingTargetFramework, 'net10.0');
  assert.deepEqual(draft.additionalImages[0].packages, [pin]);
  assert.equal(draft.additionalImages[0].dependencyReviewId, null);
  const path = 'editions/' + draft.id;
  await assert.rejects(api(path + '/builds', {}), /draft.*studio/);
  if (settings.registryPublishing)
    await assert.rejects(api(path + '/build-and-push', { images: [], tag: 'test' }), /draft.*studio/);
  assert.deepEqual(await api(path + '/builds'), []);
  await page.reload();
  await button('Edit recipe').waitFor();
  await page.setViewportSize({ width: 1250, height: 900 });
  if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/draft.png', fullPage: true });
  await click('Edit recipe');
  await click('Edit studio');
  assert(await page.getByLabel('Resolve dependencies with NuGet').isChecked());
  assert.equal(await page.getByLabel('Target framework').inputValue(), 'net10.0');
  await click('Cancel');
  await click('Review dependencies');
  await page.getByText('Resolution failed for studio').waitFor({ timeout: 60000 });
  const shared = execFileSync('python3', ['-c',
    'from test_studio import package_fixture; import sys; sys.stdout.buffer.write(package_fixture("Example.Shared"))'], { cwd: __dirname });
  await api('package-sources/' + source.id + '/packages', shared);
  await click('Find missing packages');
  await button('Approve resolution').waitFor({ timeout: 60000 });
  assert(await button('Save draft').isEnabled());
  assert.deepEqual(await read(), draft);
  await click('Approve resolution');
  await page.setViewportSize({ width: 1250, height: 900 });
  if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/review.png', fullPage: true });
  await click('Save changes');
  await button('Edit recipe').waitFor();
  const saved = await read();
  const [second] = saved.additionalImages;
  assert(!saved.isDraft);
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
  await click('Edit studio');
  assert.equal(await image.inputValue(), 'studio');
  page.once('dialog', dialog => dialog.accept());
  await click('Cancel');
  await button('Review build').waitFor();
  assert.deepEqual(await read(), saved);
  await click('Review build');
  await button('Build 2 images').waitFor();

  // A rejected build leaves this page open. Its unsaved-change guard must stay active.
  await page.route(origin + '/api/' + path + '/builds', route =>
    route.fulfill({ status: 409, json: { error: 'Queue unavailable.' } }), { times: 1 });
  await click('Build 2 images');
  await page.getByText('Queue unavailable.').waitFor();

  // Refresh from build review. The new approval belongs to the recipe and needs an explicit save.
  await click('Resolve again');
  await page.getByText(/Unsaved changes/).waitFor();
  await button('Approve resolution').or(button('Find missing packages')).waitFor({ timeout: 60000 });
  if (await button('Find missing packages').isVisible()) await click('Find missing packages');
  await button('Approve resolution').waitFor({ timeout: 60000 });
  await click('Approve resolution');
  await button('Save changes').waitFor();
  assert(await button('Build 2 images').isHidden());
  assert.deepEqual(await read(), saved);
  await click('Back');
  let prompted = false;
  page.once('dialog', async dialog => {
    prompted = /Discard unsaved recipe changes/.test(dialog.message());
    await dialog.dismiss();
  });
  await click('Cancel');
  assert(prompted, 'Queue failure must not disable unsaved change protection.');
  page.once('dialog', dialog => dialog.accept());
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
      [['backend', settings.baseImage, [settings.package.id]], ['studio', base.reference, ['Example.Shared', pin.id]]]);
    if (process.env.SHOTS) await page.screenshot({ path: process.env.SHOTS + '/build.png', fullPage: true });
  }

  // Save directly from the editor, without retrying resolution or losing the other image's approval.
  if (build) await page.goto(origin + '/#/recipes/' + original.id);
  else await page.reload();
  await click('Edit studio');
  await image.fill('draft-studio');
  const dialog = page.waitForEvent('dialog');
  await page.evaluate(() => { location.hash = '#/recipes'; });
  const warning = await dialog;
  assert.match(warning.message(), /Discard unsaved recipe changes/);
  await warning.dismiss();
  await page.waitForURL('**/#/recipes/' + original.id);
  assert.equal(await image.inputValue(), 'draft-studio');
  await image.fill('studio');
  await click('Edit backend');
  assert.match(await button('Edit studio').innerText(), /Approved/);
  await page.locator('summary').filter({ hasText: 'Packages to bake' }).click();
  await page.getByLabel('Resolve dependencies with NuGet').check();
  await page.getByLabel('Target framework').fill('net9.0');
  await click('Save draft');
  await button('Review dependencies').waitFor();
  const partial = await read();
  assert(partial.isDraft);
  assert.equal(partial.pendingTargetFramework, 'net9.0');
  assert.equal(partial.additionalImages[0].dependencyReviewId, second.dependencyReviewId);
  await assert.rejects(api(path + '/builds', {}), /draft.*backend/);
  if (build) assert.equal((await api(path + '/builds'))[0].status, 'Verified');
  assert.deepEqual(errors, []);
  console.log('Passed single-image upgrade, draft save, build guards, recovery, independent approvals, validation, removal, cancellation and reload.');
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage({ colorScheme: 'dark', viewport: { width: 1250, height: 900 } }),
      process.argv[2], process.argv.includes('--build'));
  } finally { await browser.close(); }
})();
