// Opt-in. Runs trusted local Core Server images and updates their latest validation results.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

const [, , origin, ready, failing] = process.argv;
assert(ready && /^http:\/\/(127\.0\.0\.1|localhost):\d+$/.test(origin),
  'Usage: node tests/test_studio_runtime.cjs http://127.0.0.1:5187 READY_BUILD_ID [FAILING_BUILD_ID]');

async function verify(page, id, expected) {
  const path = '/api/builds/' + id;
  const read = async () => (await page.request.get(origin + path)).json();
  const before = await read();
  assert.equal(before.status, 'Verified');
  assert.equal(before.edition.composition.preset, process.env.RIVETLINE_TEST_PRESET || 'elsa-core');
  if (expected === 'Passed') {
    await page.goto(origin + '/#/recipes/' + before.edition.id);
    await page.getByRole('button', { name: 'Review build' }).click();
    for (const target of before.receipt.targets)
      await page.getByText(target.packages.length + ' packages', { exact: true }).first().waitFor();
    assert(!/object HTML/.test(await page.locator('#view').innerText()));
    await page.getByRole('button', { name: 'Back' }).click();
    await page.locator('#view a[href="#/builds/' + id + '"]').click();
    for (const target of before.receipt.targets) {
      const inventory = page.locator('.panel').filter({ hasText: target.imageManifestDigest }).locator('details');
      const summary = inventory.locator('summary');
      await summary.waitFor();
      assert.equal(await inventory.evaluate(el => el.open), false);
      assert.equal(await summary.innerText(), target.packages.length + ' packages');
      await summary.click();
      assert.deepEqual(await inventory.locator('.pilot-list p').allTextContents(),
        target.packages.map(pkg => pkg.id + ' ' + pkg.version));
    }
  } else {
    await page.goto(origin + '/#/builds/' + id);
  }
  const panel = page.locator('.panel').filter({ hasText: 'Runtime validation' });
  const queued = page.waitForResponse(r => r.url() === origin + path + '/validate-runtime');
  await panel.getByRole('button', { name: before.runtimeValidation ? 'Run again' : 'Validate runtime' }).click();
  const accepted = await queued;
  assert.equal(accepted.status(), 202);
  const check = await accepted.json();
  assert.notEqual(check.id, before.runtimeValidation?.id);
  assert.equal(check.imageManifestDigest, before.receipt.targets.find(t => t.name === 'server').imageManifestDigest);
  const duplicate = await page.request.post(origin + path + '/validate-runtime',
    { headers: { 'X-Rivetline-Studio': '1' }, data: {} });
  assert.equal(duplicate.status(), 400);
  await panel.getByText(/^(Running|Queued)$/).waitFor();
  await page.reload();
  await panel.getByText(expected, { exact: true }).waitFor({ timeout: 110000 });
  await page.getByText('Verified', { exact: true }).waitFor();
  const after = await read();
  assert.equal(after.status, 'Verified');
  assert.deepEqual(after.receipt, before.receipt);
  assert.equal(after.runtimeValidation.id, check.id);
  assert.equal(after.runtimeValidation.status, expected);
  assert.match(after.runtimeValidation.message, expected === 'Passed' ? /HTTP 200/ : /activation failed.*503/);
  assert.doesNotMatch(JSON.stringify(after.runtimeValidation), /Password|SigningKey|EncryptionKey|Check1!/i);
  await page.goto(origin + '/#/builds');
  await page.locator('tr').filter({ has: page.locator('a[href="#/builds/' + id + '"]') })
    .getByText('Runtime · ' + expected).waitFor();
  console.log(id, expected, after.runtimeValidation.message);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage();
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await verify(page, ready, 'Passed');
    if (failing) await verify(page, failing, 'Failed');
    assert.deepEqual(errors, []);
  } finally { await browser.close(); }
})();
