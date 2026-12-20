// Opt-in browser check against the paired Elsa Core + User Tasks application.
// Reuse the installed mappings and preview a new preset without saving anything.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

(async () => {
  const origin = process.argv[2];
  assert.match(origin || '', /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(15000);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    const host = page.getByRole('combobox', { name: 'Filter by host' });
    const search = page.getByLabel('Search features');
    await page.goto(origin + '/#/explore/features');
    for (const [target, feature] of [['server', 'UserTasksRuntime'],
      ['server', 'WorkflowsRuntimeKernelUserTasksApi'], ['studio', 'UserTasksStudio']]) {
      await host.selectOption(target);
      await search.fill(feature);
      await page.locator('.feature-row').filter({ hasText: feature }).locator('input').check();
    }
    await page.getByRole('button', { name: /Review selection/ }).click();
    await page.getByLabel('Capability name').fill('Reusing the task catalog');
    await page.getByText('Plan validated', { exact: true }).waitFor();
    await page.getByText('0 new · 3 reused').waitFor();
    const changes = page.locator('.host-impact');
    const server = await changes.filter({ hasText: 'Backend' }).innerText();
    const studio = await changes.filter({ hasText: 'Elsa Studio' }).innerText();
    assert.match(server, /Elsa.UserTasks.dll/);
    assert.match(server, /WorkflowsRuntimeUserTaskArchiveEntityFrameworkCore/);
    assert.doesNotMatch(server, /UserTasksStudio/);
    assert.match(studio, /Elsa.Studio.UserTasks/);
    assert.match(studio, /UserTasksStudio/);
    assert.doesNotMatch(studio, /UserTasksRuntime/);

    await page.goto(origin + '/#/presets/new');
    const select = page.getByRole('checkbox', { name: /^User Tasks/ });
    const original = page.getByText('2 packages · 8 features · Unchanged', { exact: true });
    await original.waitFor();
    await select.check();
    await page.getByText('158 packages · 48 features including dependencies').waitFor();
    await page.getByText('3 packages · 9 features including dependencies').waitFor();
    await select.uncheck();
    await original.waitFor();
    assert.deepEqual(errors, []);
    console.log('Feature selection across hosts, reuse and one-toggle preset preview passed.');
  } finally {
    await browser.close();
  }
})();
