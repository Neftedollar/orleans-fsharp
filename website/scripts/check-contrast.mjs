// Run against the built site, including the splash page's distinct styles.
import { preview } from 'astro';
import axe from 'axe-core';
import { chromium } from 'playwright';
import assert from 'node:assert/strict';

const server = await preview({ server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' });
const failures = [];
const cases = [
  ['', 393], ['', 1366], ['getting-started/', 393], ['functional-grains/contracts/', 1366],
  ['rolling-updates/', 393], ['streaming/', 1366], ['event-sourcing/', 393],
];
let browser;
try {
  browser = await chromium.launch({ channel: process.env.CHROME_CHANNEL });
  for (const colorScheme of ['light', 'dark']) {
    const page = await browser.newPage({ colorScheme, reducedMotion: 'reduce' });
    for (const [path, width] of cases) {
      const label = colorScheme + ' /' + path + ' (' + width + 'px)';
      await page.setViewportSize({ width, height: 852 });
      const response = await page.goto('http://127.0.0.1:' + server.port + '/orleans-fsharp/' + path);
      assert.equal(response.status(), 200, label);
      assert.equal(await page.locator('html').getAttribute('data-theme'), colorScheme, label);
      await page.addScriptTag({ content: axe.source });
      const result = await page.evaluate(async () => {
        await document.fonts.ready;
        const { violations } = await window.axe.run({ runOnly: ['color-contrast'] });
        const problems = violations.flatMap(v => v.nodes.map(n => n.target + ': ' + n.failureSummary));
        // axe may skip text on gradients or outside the horizontal scrollport.
        // Require solid code surfaces and measure every distinct syntax colour,
        // including translucent comments. Canvas converts theme OKLCH to sRGB.
        const ctx = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
        function luminance() {
          const [r, g, b] = Array.from(ctx.getImageData(0, 0, 1, 1).data, byte => {
            const x = byte / 255;
            return x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4;
          });
          return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }
        const blocks = document.querySelectorAll('main pre');
        const inline = document.querySelectorAll('main :not(pre) > code');
        for (const el of [...blocks, ...inline]) {
          const { backgroundColor, backgroundImage } = getComputedStyle(el);
          const colors = new Set([el, ...el.querySelectorAll('code, span')].map(n => getComputedStyle(n).color));
          for (const color of colors) {
            ctx.clearRect(0, 0, 1, 1);
            ctx.fillStyle = backgroundColor;
            ctx.fillRect(0, 0, 1, 1);
            if (backgroundImage !== 'none' || ctx.getImageData(0, 0, 1, 1).data[3] !== 255) {
              problems.push(el.tagName + ' needs an opaque, solid background');
              break;
            }
            const bg = luminance();
            ctx.fillStyle = color;
            ctx.fillRect(0, 0, 1, 1);
            const fg = luminance();
            const ratio = (Math.max(bg, fg) + 0.05) / (Math.min(bg, fg) + 0.05);
            if (ratio < 4.5) problems.push(color + ' on ' + backgroundColor + ': ' + ratio.toFixed(2));
          }
        }
        return { blocks: blocks.length, inline: inline.length, problems: [...new Set(problems)] };
      });
      assert(result.blocks && result.inline, label + ' missing code samples');
      console.log(label, result.blocks, 'blocks,', result.inline, 'inline');
      for (const problem of result.problems) failures.push(label + ' ' + problem);
    }
    await page.close();
  }
} finally {
  await browser?.close();
  await server.stop();
}

if (failures.length) {
  console.error(failures.join('\n'));
  process.exitCode = 1;
}
