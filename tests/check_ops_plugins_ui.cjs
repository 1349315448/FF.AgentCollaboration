const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const [base, release, signaling] = process.argv.slice(2);

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH, headless: true, args: ['--disable-gpu'] });
  try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
    await page.route(/\/api\/quota\//, route => route.fulfill({ json: { supported: false } }));
    await page.goto(base);
    await page.locator('#connection[data-state=online]').waitFor();
    await page.locator('#open-settings').click();
    await page.getByRole('button', { name: '插件管理', exact: true }).click();
    const settings = page.locator('.plugin-settings:visible');
    const examples = [
      [release, '工作台版本发布', 'GITHUB_TOKEN'],
      [signaling, '信令服务器更新', 'SIGNALING_TLS_SHA256（选填）'],
    ];
    for (const [zip, name, marker] of examples) {
      await settings.getByLabel('选择插件 ZIP').setInputFiles(zip);
      const dialog = page.locator('.plugin-dialog[open]');
      await dialog.getByRole('heading', { name: '预览安装 · ' + name }).waitFor();
      assert.equal(await dialog.getByLabel('导入方式').inputValue(), 'platform');
      const preview = await dialog.innerText();
      assert.ok(preview.includes(marker));
      assert.ok(preview.includes('1.0.1'));
      if (zip === signaling) assert.doesNotMatch(preview, /SIGNALING_TLS_CA/);
      await dialog.getByRole('button', { name: '安装到平台', exact: true }).click();
      await dialog.waitFor({ state: 'detached' });
      await settings.getByText(name, { exact: true }).waitFor();
    }
    assert.equal(await settings.getByText(/仅安装/).count(), 2);
    console.log('PASS browser imported both actual ZIPs through the single preview dialog');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
