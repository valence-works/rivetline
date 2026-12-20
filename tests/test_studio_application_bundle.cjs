// Opt-in. Use a disposable generic worker with only the trusted planner mounted.
// The Elsa fixture installs into that workspace. No build runs unless --build is supplied.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

(async () => {
  const [, , url, file] = process.argv;
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1300, height: 920 } });
  page.setDefaultTimeout(20000);
  const api = async path => {
    const response = await page.request.get(url + '/api/' + path);
    assert.ok(response.ok(), path);
    return response.json();
  };
  const button = name => page.getByRole('button', { name, exact: true });
  const screenshot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png', fullPage: true });
  };
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  try {
    assert.equal((await api('settings')).application, null);
    await page.goto(url + '/#/recipes/new');
    await page.getByText('Hello sample').waitFor();
    assert.doesNotMatch(await page.locator('#view').innerText(), /elsa/i);
    await page.goto(url + '/#/explore/features');
    const importLink = page.getByRole('link', { name: 'Import application', exact: true });
    await importLink.waitFor();
    assert.doesNotMatch(await page.locator('#view').innerText(), /elsa/i);
    await importLink.click();
    const picker = page.getByLabel('Application bundle', { exact: true });
    await picker.waitFor();
    await screenshot('import');
    await picker.setInputFiles(file);
    await button('Review bundle').click();
    await button('Install application').waitFor({ timeout: 90000 });
    assert.ok(await button('Install application').isDisabled());
    assert.equal((await api('settings')).application, null);
    assert.deepEqual(await api('presets'), []);
    const { pending } = await api('application-bundles');
    const invalid = await page.request.post(url + '/api/application-bundles/install', {
      headers: { 'X-Rivetline-Studio': '1' }, data: { ...pending.confirmation, sha256: 'changed' }
    });
    assert.equal(invalid.status(), 400);
    await page.reload();
    await button('Install application').waitFor();
    await screenshot('review');
    await page.locator('.bundle-hosts summary').first().click();
    await page.getByText(/elsa-foundation-host@sha256/).first().waitFor();
    await page.locator('#theme-switch').click();
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    await screenshot('review-mobile');
    await page.setViewportSize({ width: 1300, height: 920 });
    await page.getByRole('checkbox', { name: /I trust/ }).check();
    await button('Install application').click();
    await page.getByText('Installed', { exact: true }).waitFor();
    await screenshot('installed');
    const { installed } = await api('application-bundles');
    const authored = process.argv.includes('--authored');
    assert.equal(installed.variants.length, authored ? 1 : 2);
    if (authored) {
      assert.deepEqual(installed.variants[0].targets.map(t => t.packages), [156, 2]);
      assert.deepEqual(installed.contributions, ['Recurring workflow starts', 'Timer activity']);
      assert.deepEqual(await api('package-sources'), []);
    }
    assert.equal(installed.capability, 'Scheduling');
    if (!authored) assert.equal((await api('host-pairs'))[0].registered, true);
    assert.ok((await api('presets')).some(item => item.composition.includeReference));
    if (installed.templates.includes('Clean Foundation starter')) {
      const options = await api('application-bundles/authoring');
      const starter = options.templates.find(item => item.choice.name === 'Clean Foundation starter');
      assert.ok(starter.choice.recommended);
      const clean = (await api('presets')).find(item => 'preset:' + item.key === starter.source.key);
      assert.equal(clean.composition.hostPair, 'elsa-foundation');
      assert.equal(clean.composition.includeReference, false);
      if (installed.additionalCapabilities?.includes('Timer only'))
        assert.ok(options.includedLibrary.includes('capability:acme.timer@1.0.0'));
    }
    await page.goto(url + '/#/explore/features');
    await page.getByLabel('Search features').waitFor();
    assert.equal(await importLink.count(), 0);
    await page.getByRole('link', { name: 'Application', exact: true }).click();
    for (const extended of authored ? [true, false] : [true]) {
      if (!extended) await page.goto(url + '/#/applications');
      await page.getByRole('link', { name: 'Create recipe' }).click();
      await page.getByText(extended ? 'Elsa Core + Scheduling' : 'Elsa Core', { exact: true }).click();
      await screenshot('templates');
      await button('Continue').click();
      await page.getByLabel('Recipe name').fill((extended ? 'Scheduling' : 'Core') + ' from application bundle');
      assert.equal(await page.locator('.pilot-choice input').first().isChecked(), extended);
      await button('Review recipe').click();
      await button('Save recipe').waitFor();
      await screenshot('composition');
      await button('Save recipe').click();
      await button('Review build').waitFor();
      if (process.argv.includes('--build')) {
        await button('Review build').click();
        await button('Approve and build').click();
        await page.waitForURL(/builds\/[0-9a-f-]{36}$/);
        const id = page.url().split('/').at(-1);
        console.log('Build', id);
        for (let i = 0; i < 180; i++) {
          const job = await api('builds/' + id);
          if (!['Running', 'Queued'].includes(job.status)) {
            assert.equal(job.status, 'Verified', JSON.stringify(job.failure));
            assert.deepEqual(job.receipt.targets.map(t => t.name).sort(), ['server', 'studio']);
            if (authored) assert.deepEqual(job.receipt.targets.map(t => t.packages.length), [extended ? 157 : 156, 2]);
            console.log(job.receipt.targets.map(t => [t.name, t.packages.length, t.imageManifestDigest]));
            break;
          }
          assert.ok(i < 179, 'Build timeout');
          await page.waitForTimeout(1500);
        }
      }
    }
    assert.deepEqual(errors, []);
    console.log('Passed generic installation, review, import, presets and guided recipe.');
  } catch (error) {
    console.error(errors, (await page.locator('#view').innerText()).slice(0, 900));
    throw error;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
