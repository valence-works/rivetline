// Run against a local Studio. The browser simulates a hosted build without starting a worker.
// node tests/test_studio_output.cjs http://127.0.0.1:5187
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(7500);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const workspace = { id: 'example', name: 'Rivetline Test', role: 'Owner' };
  const settings = { application: null, templates: { canManage: true } };
  const edition = { id: 'hello', name: 'Hello Azure', platform: 'linux/amd64' };
  const createdAt = new Date().toISOString();
  const build = { id: 'test', edition, createdAt, status: 'Running', output: [] };
  const add = (step, target) => build.output.push({ step, target, at: new Date().toISOString() });
  ['Queued', 'Dispatching', 'WaitingForWorker'].forEach(step => add(step));
  await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
  await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [workspace] }));
  await page.route(origin + '/api/w/example/**', route => {
    const path = new URL(route.request().url()).pathname.slice('/api/w/example/'.length);
    const json = { settings, editions: [edition], builds: [build], 'builds/test': build }[path] ?? [];
    return route.fulfill({ json });
  });
  await page.goto(origin + '/#/builds/test');
  const summary = page.locator('.build-output summary');
  const log = page.getByRole('log');
  await summary.waitFor();
  assert.equal(await log.count(), 0);
  await summary.press('Enter');
  await log.getByText('Waiting for the Azure worker to start').waitFor();
  add('WorkerStarted');
  await log.getByText('Azure worker started').waitFor();
  assert.ok(await summary.evaluate(el => document.activeElement === el));
  for (let i = 0; i < 24; i++) add('Assembly', 'image-' + i);
  await log.getByText(/image-23/).waitFor();
  await page.waitForFunction(() => {
    const el = document.querySelector('.build-log');
    return el.scrollTop > 0 && el.scrollHeight - el.clientHeight - el.scrollTop < 3;
  });
  await log.evaluate(el => { el.scrollTop = 0; });
  add('ArtifactVerification', 'image-23');
  await log.getByText(/Verifying the OCI archive/).waitFor();
  assert.equal(await log.evaluate(el => el.scrollTop), 0);
  build.status = 'Failed';
  build.failure = { category: 'Integrity', diagnostic: 'Unable to verify the archive.' };
  build.output.push({ step: 'Failed', at: createdAt, exitCode: 7 });
  await log.getByText(/Build failed · Integrity · Exit code 7/).waitFor();
  await page.getByRole('button', { name: 'Copy output' }).click();
  assert.match(await page.evaluate(() => navigator.clipboard.readText()), /Exit code 7/);
  await summary.click();
  assert.equal(await log.count(), 0);
  delete build.output;
  await page.reload();
  // Reopening a failed build brings its diagnostic into view without an extra click.
  await page.getByText('Only the last status is available for this build.').waitFor();
  assert.equal(await log.locator('.build-line').count(), 2);
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  assert.deepEqual(errors, []);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const [width, colorScheme] of [[956, 'dark'], [390, 'light']]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme,
        permissions: ['clipboard-read', 'clipboard-write'] });
      await verify(page, process.argv[2]);
      await page.close();
    }
    console.log('Passed expandable hosted output, polling, scrolling, copy, failure and older records.');
  } finally { await browser.close(); }
})();
