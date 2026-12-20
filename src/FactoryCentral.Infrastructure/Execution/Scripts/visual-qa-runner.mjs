import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);

const configPath = process.argv[2];
if (!configPath || !fs.existsSync(configPath)) {
  console.error('Usage: node visual-qa-runner.mjs <config.json>');
  process.exit(2);
}

const cfg = JSON.parse(fs.readFileSync(configPath, 'utf8'));
const sha256 = (buf) => crypto.createHash('sha256').update(buf).digest('hex');

if (!cfg.independentReview || !cfg.reviewerId || !cfg.workerId || cfg.reviewerId === cfg.workerId) {
  console.error('BLOCKED: Visual QA requires independent reviewerId !== workerId.');
  process.exit(1);
}

function resolvePlaywright(explicitPath) {
  if (explicitPath && fs.existsSync(explicitPath)) return require(explicitPath);
  try { return require('playwright'); } catch {}
  try { return require('playwright-core'); } catch {}
  const localAppData = process.env.LOCALAPPDATA || '';
  if (localAppData) {
    const npxDir = path.join(localAppData, 'npm-cache', '_npx');
    if (fs.existsSync(npxDir)) {
      for (const entry of fs.readdirSync(npxDir)) {
        const pw = path.join(npxDir, entry, 'node_modules', 'playwright');
        if (fs.existsSync(pw)) return require(pw);
      }
    }
  }
  if (fs.existsSync('/tmp/pw-runner/node_modules/playwright')) {
    return require('/tmp/pw-runner/node_modules/playwright');
  }
  throw new Error('Playwright module could not be located on host.');
}

function resolveBrowserExecutable(explicitExe) {
  if (explicitExe && fs.existsSync(explicitExe)) return explicitExe;
  const candidates = [];
  const localAppData = process.env.LOCALAPPDATA || '';
  if (localAppData) {
    const msPw = path.join(localAppData, 'ms-playwright');
    if (fs.existsSync(msPw)) {
      for (const dir of fs.readdirSync(msPw).filter(d => d.startsWith('chromium-') && !d.includes('headless')).sort().reverse()) {
        candidates.push(path.join(msPw, dir, 'chrome-win64', 'chrome.exe'));
        candidates.push(path.join(msPw, dir, 'chrome-linux', 'chrome'));
      }
    }
  }
  candidates.push('C:/Program Files/Google/Chrome/Application/chrome.exe');
  candidates.push('C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe');
  candidates.push('/usr/bin/chromium', '/usr/bin/chromium-browser', '/usr/bin/google-chrome');
  return candidates.find(p => fs.existsSync(p));
}

async function tryApiJson(baseUrl, method, urlPath, body, token) {
  const headers = { 'Content-Type': 'application/json' };
  if (token) headers['Authorization'] = `Bearer ${token}`;
  const resp = await fetch(`${baseUrl}${urlPath}`, {
    method,
    headers,
    body: body !== undefined ? JSON.stringify(body) : undefined
  });
  const text = await resp.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch {}
  return { ok: resp.ok, status: resp.status, json, text };
}

/**
 * Generic authentication session initializer driven entirely by spec.auth metadata
 * and runtime form discovery (never hard-coded to any application).
 */
async function resolveGenericAuthSession(browser, baseUrl, spec) {
  const authMode = spec?.auth?.mode || 'optional_guest';
  if (authMode === 'none') return null;

  const suffix = (cfg.captureRunId || 'qa000000').slice(0, 8);
  const username = `qa_${suffix}`;
  const email = `qa.${suffix}@qa.example.test`;
  const password = `QaPass!${suffix}#9`;

  const regEndpoints = Array.isArray(spec?.auth?.registerEndpoints)
    ? spec.auth.registerEndpoints
    : ['/api/auth/register', '/api/v1/auth/register', '/api/users/register'];
  const loginEndpoints = Array.isArray(spec?.auth?.loginEndpoints)
    ? spec.auth.loginEndpoints
    : ['/api/auth/login', '/api/v1/auth/login', '/api/users/login'];

  for (const ep of regEndpoints) {
    try {
      const res = await tryApiJson(baseUrl, 'POST', ep, {
        username,
        email,
        password,
        displayName: `QA Reviewer ${suffix}`
      });
      if (res.ok && (res.json?.accessToken || res.json?.token || res.json?.user)) {
        return {
          token: res.json.accessToken || res.json.token || null,
          user: res.json.user || null,
          credentials: { username, email, password }
        };
      }
    } catch {}
  }

  for (const ep of loginEndpoints) {
    try {
      const res = await tryApiJson(baseUrl, 'POST', ep, {
        identifier: username,
        email,
        username,
        password
      });
      if (res.ok && (res.json?.accessToken || res.json?.token || res.json?.user)) {
        return {
          token: res.json.accessToken || res.json.token || null,
          user: res.json.user || null,
          credentials: { username, email, password }
        };
      }
    } catch {}
  }

  return null;
}

async function applyThemeAndAuth(page, theme, authSession) {
  await page.emulateMedia({ colorScheme: theme === 'dark' ? 'dark' : 'light' });
  await page.addInitScript(({ t, sess }) => {
    try {
      localStorage.setItem('theme', t);
      localStorage.setItem('color-theme', t);
      localStorage.setItem('sm_theme', t);
      if (sess?.token) {
        localStorage.setItem('token', sess.token);
        localStorage.setItem('accessToken', sess.token);
        localStorage.setItem('auth_token', sess.token);
        localStorage.setItem('sm_token', sess.token);
        if (sess.user) {
          localStorage.setItem('user', JSON.stringify(sess.user));
          localStorage.setItem('sm_user', JSON.stringify(sess.user));
        }
      }
    } catch {}
    const applyRoot = () => {
      if (!document.documentElement) return;
      document.documentElement.setAttribute('data-theme', t);
      document.documentElement.classList.toggle('dark', t === 'dark');
    };
    if (document.documentElement) applyRoot();
    else document.addEventListener('DOMContentLoaded', applyRoot, { once: true });
  }, { t: theme, sess: authSession });
}

function normalizeRegions(spec) {
  const defaultRegions = [
    { id: 'header', selectors: ["[data-design-region='header']", 'header', "[role='banner']", '.app-header', '.top-bar'], required: true },
    { id: 'navigation', selectors: ["[data-design-region='navigation']", 'nav', "[role='navigation']", '.sidebar', '.nav-rail', '.tabs'], required: true },
    { id: 'content', selectors: ["[data-design-region='content']", 'main', "[role='main']", '.main-content', '.workspace'], required: true },
    { id: 'primaryCard', selectors: ["[data-design-region='primaryCard']", 'main article', 'main section', 'main table', 'main .card', "main [class*='card']", 'main form'], required: false }
  ];

  if (!Array.isArray(spec?.regions) || spec.regions.length === 0) return defaultRegions;

  return spec.regions.map(r => {
    if (typeof r === 'string') {
      const def = defaultRegions.find(d => d.id === r);
      return def || { id: r, selectors: [`[data-design-region='${r}']`, `.${r}`], required: false };
    }
    return {
      id: r.id || 'region',
      selectors: Array.isArray(r.selectors) && r.selectors.length > 0 ? r.selectors : [`[data-design-region='${r.id}']`],
      required: Boolean(r.required),
      minViewportWidth: Number.isFinite(r.minViewportWidth) ? r.minViewportWidth : 0
    };
  });
}

function buildUnifiedCases(spec, verifier) {
  if (verifier && typeof verifier.matrix === 'function') {
    return verifier.matrix(spec).map(c => ({
      ...c,
      id: c.state,
      label: c.state,
      path: c.path || (c.state.startsWith('/') ? c.state : '/'),
      fallbackPaths: ['/'],
      required: true,
      authRequired: !String(c.state).startsWith('guest-')
    }));
  }

  const viewports = Array.isArray(spec?.viewports) && spec.viewports.length > 0
    ? spec.viewports.map(v => ({
        name: v.name || `${v.width}x${v.height}`,
        width: Number(v.width) || 1440,
        height: Number(v.height) || 900
      }))
    : [
        { name: 'desktop', width: 1440, height: 900 },
        { name: 'tablet', width: 768, height: 1024 },
        { name: 'mobile', width: 375, height: 812 }
      ];

  const themes = Array.isArray(spec?.themes) && spec.themes.length > 0 ? spec.themes : ['light', 'dark'];
  const screens = Array.isArray(spec?.screens) && spec.screens.length > 0
    ? spec.screens.map(s => typeof s === 'string'
        ? { id: s, label: s, path: s.startsWith('/') ? s : `/${s}`, fallbackPaths: ['/'], required: true, authRequired: false }
        : {
            id: s.id || 'home',
            label: s.label || s.id || 'Home',
            path: s.path || '/',
            fallbackPaths: Array.isArray(s.fallbackPaths) ? s.fallbackPaths : ['/'],
            required: s.required !== false,
            authRequired: Boolean(s.authRequired)
          })
    : [{ id: 'home', label: 'Home', path: '/', fallbackPaths: ['/'], required: true, authRequired: false }];

  const refImgs = Array.isArray(cfg?.referenceImages) ? cfg.referenceImages : [];
  const hasExplicitScreensSpec = Array.isArray(spec?.screens) && spec.screens.length > 0 && Boolean(cfg?.specPath);
  const manifestCases = !hasExplicitScreensSpec && refImgs.length > 0;
  if (manifestCases) {
    return refImgs.map((img, i) => ({
      key: `${img.screenId}/${img.assetId || i}/${img.width || 1440}x${img.height || 900}/${img.theme || 'light'}/${img.state || 'default'}`,
      id: img.screenId || 'home',
      state: img.state || 'default',
      label: img.screenId || 'Home',
      path: img.route || (img.screenId === 'home' ? '/' : `/${img.screenId}`),
      fallbackPaths: ['/'],
      width: Number(img.width) || 1440,
      height: Number(img.height) || 900,
      theme: img.theme || 'light',
      reference: i === 0,
      required: img.required !== false,
      authRequired: false,
      refImage: img
    }));
  }

  const cases = [];
  screens.forEach((scr, idx) => {
    if (scr.required || idx === 0) {
      for (const vp of viewports) {
        for (const theme of themes) {
          cases.push({
            key: `${scr.id}/${vp.width}x${vp.height}/${theme}`,
            id: scr.id,
            state: scr.id,
            label: scr.label,
            path: scr.path,
            fallbackPaths: scr.fallbackPaths,
            width: vp.width,
            height: vp.height,
            theme,
            reference: idx === 0,
            required: scr.required,
            authRequired: scr.authRequired
          });
        }
      }
    } else {
      const desktopVp = viewports[0];
      const mobileVp = viewports[viewports.length - 1];
      cases.push({
        key: `${scr.id}/${mobileVp.width}x${mobileVp.height}/${themes[0]}`,
        id: scr.id,
        state: scr.id,
        label: scr.label,
        path: scr.path,
        fallbackPaths: scr.fallbackPaths,
        width: mobileVp.width,
        height: mobileVp.height,
        theme: themes[0],
        reference: false,
        required: false,
        authRequired: scr.authRequired
      });
      cases.push({
        key: `${scr.id}/${desktopVp.width}x${desktopVp.height}/${themes[themes.length - 1]}`,
        id: scr.id,
        state: scr.id,
        label: scr.label,
        path: scr.path,
        fallbackPaths: scr.fallbackPaths,
        width: desktopVp.width,
        height: desktopVp.height,
        theme: themes[themes.length - 1],
        reference: false,
        required: false,
        authRequired: scr.authRequired
      });
    }
  });

  return cases;
}

async function measureRegionsAndTokens(page, regions, viewportWidth) {
  return await page.evaluate(({ regList, w }) => {
    const boxes = {};
    for (const r of regList) {
      let found = null;
      for (const sel of r.selectors) {
        try {
          const el = document.querySelector(sel);
          if (!el) continue;
          const rect = el.getBoundingClientRect();
          if (rect.width > 0 && rect.height > 0) {
            found = {
              x: Math.round(rect.x),
              y: Math.round(rect.y),
              width: Math.round(rect.width),
              height: Math.round(rect.height)
            };
            break;
          }
        } catch {}
      }
      boxes[r.id] = found;
    }

    const docEl = document.documentElement;
    const body = document.body;
    const bodyStyle = body ? getComputedStyle(body) : null;
    const rootStyle = docEl ? getComputedStyle(docEl) : null;
    const h1 = document.querySelector('h1');
    const brokenImgs = Array.from(document.querySelectorAll('img'))
      .filter(img => img.complete && img.naturalWidth === 0).length;
    const interactiveEls = Array.from(document.querySelectorAll('a, button, input, select, textarea'));
    const tinyControls = interactiveEls.filter(el => {
      const rect = el.getBoundingClientRect();
      return rect.width > 0 && rect.height > 0 && (rect.width < 16 || rect.height < 16);
    }).length;

    const textSample = (body?.innerText || '').trim();
    const hasGenericErrorBanner = /\b(Unable to load|Failed to load|Cannot GET \/|Internal Server Error|Unhandled exception)\b/i.test(textSample);

    // Check overlap between top header and main content when both exist
    let headerMainOverlap = false;
    if (boxes.header && boxes.content) {
      const headerBottom = boxes.header.y + boxes.header.height;
      // Intentional sticky overlap only flagged if main starts high above bottom AND width spans collision
      if (boxes.content.y + 4 < boxes.header.y && boxes.content.height > boxes.header.height) {
        headerMainOverlap = true;
      } else if (boxes.header.y <= 5 && boxes.content.y >= 0 && boxes.content.y < headerBottom - 12 &&
                 getComputedStyle(document.querySelector('header') || document.body).position === 'fixed') {
        headerMainOverlap = true;
      }
    }

    return {
      boxes,
      overflowPx: Math.max(0, Math.round((docEl?.scrollWidth || w) - window.innerWidth)),
      bodyTextLen: textSample.length,
      bodyBg: bodyStyle?.backgroundColor || rootStyle?.backgroundColor || '',
      bodyColor: bodyStyle?.color || '',
      fontSizePx: bodyStyle ? parseFloat(bodyStyle.fontSize || '14') : 14,
      h1Text: h1 ? (h1.innerText || '').trim() : '',
      brokenImgs,
      tinyControls,
      hasGenericErrorBanner,
      headerMainOverlap,
      renderedElements: document.querySelectorAll('header, nav, main, article, section, form, table, .card, button, h1, h2').length,
      themeAttr: docEl?.getAttribute('data-theme') || (docEl?.classList.contains('dark') ? 'dark' : 'light')
    };
  }, { regList: regions, w: viewportWidth });
}

async function navigateToScreen(page, baseUrl, c) {
  const candidates = [c.path, ...(c.fallbackPaths || ['/'])].filter(Boolean);
  let lastRespStatus = 200;

  for (const p of candidates) {
    const targetUrl = `${baseUrl}${p.startsWith('/') ? p : '/' + p}`;
    const resp = await page.goto(targetUrl, { waitUntil: 'networkidle', timeout: 20000 }).catch(() => null);
    lastRespStatus = resp ? resp.status() : 0;
    await page.waitForTimeout(250);
    const bodyText = await page.evaluate(() => (document.body?.innerText || '').trim());
    if (lastRespStatus < 400 && !/Cannot GET/i.test(bodyText) && bodyText.length > 0) {
      break;
    }
  }

  // If still on home and case specifies a secondary label, try clicking matching SPA navigation button/link
  if (c.label && c.path && c.path !== '/') {
    try {
      const currentPath = new URL(page.url()).pathname;
      if (currentPath === '/' || !currentPath.toLowerCase().includes(c.id.toLowerCase())) {
        const navBtn = page.locator(`nav a:has-text("${c.label}"), nav button:has-text("${c.label}"), header a:has-text("${c.label}"), [role="tab"]:has-text("${c.label}")`).first();
        if (await navBtn.count() && await navBtn.isVisible()) {
          await navBtn.click();
          await page.waitForTimeout(300);
        }
      }
    } catch {}
  }

  return lastRespStatus;
}

async function tryToggleThemeViaUi(page, targetTheme) {
  const isAlready = await page.evaluate((t) => {
    const doc = document.documentElement;
    return doc.getAttribute('data-theme') === t || (t === 'dark' && doc.classList.contains('dark')) || (t === 'light' && !doc.classList.contains('dark') && doc.getAttribute('data-theme') !== 'dark');
  }, targetTheme);
  if (isAlready) return;

  const btn = page.locator('[aria-label*="theme" i], [id*="theme" i], button:has-text("Dark"), button:has-text("Light"), button:has-text("Theme")').first();
  if (await btn.count() && await btn.isVisible()) {
    await btn.click().catch(() => {});
    await page.waitForTimeout(150);
  }
}

async function runInteractiveChecks(browser, baseUrl, spec, authSession, deviations, overallIssues, globalApiFailures) {
  const interactions = Array.isArray(spec?.interactions) ? spec.interactions : [];
  if (interactions.length === 0) return { passed: true, exercised: [] };

  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 });
  const page = await ctx.newPage();
  const intErrors = [];
  const exercised = [];

  page.on('console', m => { if (m.type() === 'error') intErrors.push(`console: ${m.text()}`); });
  page.on('pageerror', e => intErrors.push(`pageerror: ${e.message}`));
  page.on('response', r => { if (r.status() >= 500) intErrors.push(`HTTP ${r.status()} ${r.url()}`); });

  try {
    await applyThemeAndAuth(page, 'light', authSession);
    await page.goto(baseUrl, { waitUntil: 'networkidle', timeout: 20000 }).catch(() => {});
    await page.waitForTimeout(300);

    for (const inter of interactions) {
      if (inter.type === 'navigation') {
        const navLinks = page.locator('nav a, nav button, header a[href^="/"], [role="tab"]');
        const count = await navLinks.count();
        if (count > 1) {
          const second = navLinks.nth(1);
          if (await second.isVisible()) {
            await second.click().catch(() => {});
            await page.waitForTimeout(250);
            exercised.push(inter.id || 'navigation');
          }
        }
      } else if (inter.type === 'toggle_theme') {
        const toggle = page.locator('[aria-label*="theme" i], [id*="theme" i], button:has-text("Dark"), button:has-text("Theme")').first();
        if (await toggle.count() && await toggle.isVisible()) {
          await toggle.click().catch(() => {});
          await page.waitForTimeout(200);
          exercised.push(inter.id || 'toggle_theme');
        }
      } else if (inter.type === 'search_filter') {
        const searchInput = page.locator('input[type="search"], input[placeholder*="search" i], input[aria-label*="search" i]').first();
        if (await searchInput.count() && await searchInput.isVisible()) {
          await searchInput.fill('qa');
          await page.waitForTimeout(200);
          exercised.push(inter.id || 'search_filter');
        }
      } else if (inter.type === 'create_item') {
        const form = page.locator('main form').first();
        if (await form.count() && await form.isVisible()) {
          const input = form.locator('input[type="text"], textarea, input:not([type])').first();
          const submit = form.locator('button[type="submit"], button.primary, button:has-text("Add"), button:has-text("Create"), button:has-text("Post"), button:has-text("Save")').first();
          if (await input.count() && await submit.count() && await submit.isEnabled()) {
            const probeText = `QA Verify ${(cfg.captureRunId || 'item').slice(0, 6)}`;
            await input.fill(probeText);
            await submit.click().catch(() => {});
            await page.waitForTimeout(350);
            exercised.push(inter.id || 'create_item');
          }
        }
      }
    }

    if (intErrors.length > 0) {
      globalApiFailures.push(...intErrors);
      overallIssues.push(`Interactive workflow errors: ${intErrors.slice(0, 5).join('; ')}`);
      deviations.push({
        code: 'DEV-INTERACTION-ERR',
        severity: 'High',
        screen: 'interactive',
        viewport: '1440x900',
        theme: 'light',
        criterion: 'Interactive Workflows',
        detail: intErrors.slice(0, 3).join('; ')
      });
    }
  } finally {
    await ctx.close();
  }

  return { passed: intErrors.length === 0, exercised };
}

async function run() {
  const { chromium } = resolvePlaywright(cfg.playwrightPath);
  const exe = resolveBrowserExecutable(cfg.browserExecutablePath);

  const hasDesignSpec = Boolean(cfg.specPath && fs.existsSync(cfg.specPath));
  const hasReferenceHtml = Boolean(cfg.referencePath && fs.existsSync(cfg.referencePath) &&
    cfg.referencePath.toLowerCase().endsWith('.html'));
  const hasExternalVerifier = Boolean(cfg.verifierScriptPath && fs.existsSync(cfg.verifierScriptPath));
  const refImages = Array.isArray(cfg.referenceImages) ? cfg.referenceImages : [];
  const thresholds = cfg.thresholds || { maxMeanPixelDiffRatio: 0.45, minLuminanceVariance: 4.0, minStructuralSimilarity: 0.50 };

  const specBytes = hasDesignSpec ? fs.readFileSync(cfg.specPath) : Buffer.from('{}');
  const referenceBytes = hasReferenceHtml ? fs.readFileSync(cfg.referencePath) : Buffer.from('');
  const spec = hasDesignSpec ? JSON.parse(specBytes.toString('utf8')) : {
    schemaVersion: '1.0',
    id: cfg.targetId || 'web-app',
    tolerancePx: 8,
    themes: ['light', 'dark'],
    viewports: [{ width: 375, height: 812 }, { width: 1440, height: 900 }],
    screens: [{ id: 'home', label: 'Home', path: '/', required: true }],
    checks: ['no_console_errors', 'no_api_5xx_errors', 'no_horizontal_overflow', 'non_blank_rendered_dom']
  };
  const verifier = hasExternalVerifier ? require(cfg.verifierScriptPath) : null;
  const regions = normalizeRegions(spec);
  const tolerancePx = Number.isFinite(spec.tolerancePx) ? spec.tolerancePx : 8;

  fs.mkdirSync(cfg.artifactDir, { recursive: true });

  const browser = await chromium.launch({
    headless: true,
    ...(exe ? { executablePath: exe } : {}),
    args: ['--no-sandbox', '--disable-dev-shm-usage']
  });

  const authSession = await resolveGenericAuthSession(browser, cfg.appUrl, spec);
  const cases = buildUnifiedCases(spec, verifier);
  const captures = [];
  const manifest = [];
  const screenResults = [];
  const globalConsoleErrors = [];
  const globalApiFailures = [];
  const overallIssues = [];
  const deviations = [];
  const refGeometryCache = new Map();
  const themeBodyBgByScreen = new Map();
  let imagesCompared = 0;

  async function compareScreenshotToReference(actualPngPath, refImgMeta, safeName) {
    if (!refImgMeta || !refImgMeta.localPath || !fs.existsSync(refImgMeta.localPath)) return null;
    const actualBuf = fs.readFileSync(actualPngPath);
    const refBuf = fs.readFileSync(refImgMeta.localPath);
    const refMime = refImgMeta.mediaType || 'image/png';
    const actualB64 = `data:image/png;base64,${actualBuf.toString('base64')}`;
    const refB64 = `data:${refMime};base64,${refBuf.toString('base64')}`;
    const cmpPage = await browser.newPage();
    try {
      const metrics = await cmpPage.evaluate(async ({ aSrc, rSrc }) => {
        const loadImg = (src) => new Promise((resolve, reject) => {
          const im = new Image();
          im.onload = () => resolve(im);
          im.onerror = () => reject(new Error('Image decode failed'));
          im.src = src;
        });
        const [aImg, rImg] = await Promise.all([loadImg(aSrc), loadImg(rSrc)]);
        const gw = 64, gh = 48;
        const sample = (im) => {
          const cv = document.createElement('canvas');
          cv.width = gw; cv.height = gh;
          const ctx = cv.getContext('2d');
          ctx.drawImage(im, 0, 0, gw, gh);
          return ctx.getImageData(0, 0, gw, gh).data;
        };
        const aData = sample(aImg);
        const rData = sample(rImg);
        let diffSum = 0, lumaDiffSum = 0, aLumaSum = 0, aLumaSq = 0, rLumaSum = 0;
        const n = gw * gh;
        for (let i = 0; i < n; i++) {
          const idx = i * 4;
          const ar = aData[idx], ag = aData[idx + 1], ab = aData[idx + 2];
          const rr = rData[idx], rg = rData[idx + 1], rb = rData[idx + 2];
          diffSum += (Math.abs(ar - rr) + Math.abs(ag - rg) + Math.abs(ab - rb)) / (3 * 255);
          const aL = 0.299 * ar + 0.587 * ag + 0.114 * ab;
          const rL = 0.299 * rr + 0.587 * rg + 0.114 * rb;
          lumaDiffSum += Math.abs(aL - rL) / 255;
          aLumaSum += aL;
          aLumaSq += aL * aL;
          rLumaSum += rL;
        }
        const aMean = aLumaSum / n;
        const rMean = rLumaSum / n;
        const aVar = Math.max(0, (aLumaSq / n) - (aMean * aMean));
        const aStd = Math.sqrt(aVar);

        // Render side-by-side comparison strip
        const outW = 640, outH = 220;
        const outCv = document.createElement('canvas');
        outCv.width = outW * 2; outCv.height = outH;
        const octx = outCv.getContext('2d');
        octx.fillStyle = '#111827';
        octx.fillRect(0, 0, outCv.width, outCv.height);
        octx.drawImage(rImg, 0, 20, outW, outH - 20);
        octx.drawImage(aImg, outW, 20, outW, outH - 20);
        octx.fillStyle = '#e5e7eb';
        octx.font = 'bold 12px sans-serif';
        octx.fillText('APPROVED REFERENCE', 8, 14);
        octx.fillText('ACTUAL APPLICATION', outW + 8, 14);
        const sideBySide = outCv.toDataURL('image/png').split(',')[1];

        return {
          actualWidth: aImg.naturalWidth,
          actualHeight: aImg.naturalHeight,
          refWidth: rImg.naturalWidth,
          refHeight: rImg.naturalHeight,
          meanPixelDiffRatio: Number((diffSum / n).toFixed(4)),
          structuralSimilarity: Number((1 - (lumaDiffSum / n)).toFixed(4)),
          actualLuminanceStd: Number(aStd.toFixed(2)),
          actualMeanLuminance: Number(aMean.toFixed(2)),
          refMeanLuminance: Number(rMean.toFixed(2)),
          sideBySideB64: sideBySide
        };
      }, { aSrc: actualB64, rSrc: refB64 });

      const cmpName = `compare_${safeName}.png`;
      fs.writeFileSync(path.join(cfg.artifactDir, cmpName), Buffer.from(metrics.sideBySideB64, 'base64'));
      return { ...metrics, comparisonFileName: cmpName, sideBySideB64: undefined };
    } finally {
      await cmpPage.close();
    }
  }

  try {
    // 1. Measure reference HTML baseline geometry in memory (never written to manifest as actual evidence!)
    if (hasReferenceHtml) {
      const refPage = await browser.newPage({ deviceScaleFactor: 1 });
      try {
        for (const c of cases) {
          const cacheKey = `${c.width}x${c.height}/${c.theme}`;
          if (refGeometryCache.has(cacheKey)) continue;
          await refPage.setViewportSize({ width: c.width, height: c.height });
          await refPage.goto(`file://${path.resolve(cfg.referencePath)}?view=${encodeURIComponent(c.id)}&theme=${encodeURIComponent(c.theme)}`, {
            waitUntil: 'load'
          });
          await refPage.waitForTimeout(100);
          const refMetrics = await measureRegionsAndTokens(refPage, regions, c.width);
          refGeometryCache.set(cacheKey, refMetrics);
        }
      } finally {
        await refPage.close();
      }
    }

    // 2. Capture & audit real running application screenshots across every required case
    for (const c of cases) {
      const safeName = c.key.replace(/[^a-zA-Z0-9_-]/g, '_');
      const actualFileName = `actual_${safeName}.png`;
      const actualPath = path.join(cfg.artifactDir, actualFileName);
      const caseConsoleErrors = [];
      const caseApiFailures = [];
      const caseIssues = [];
      const checksList = Array.isArray(spec.checks) && spec.checks.length > 0
        ? spec.checks
        : ['no_console_errors', 'no_api_5xx_errors', 'no_horizontal_overflow', 'non_blank_rendered_dom'];
      const checksObj = Object.fromEntries(checksList.map(k => [k, true]));

      const ctx = await browser.newContext({ viewport: { width: c.width, height: c.height }, deviceScaleFactor: 1 });
      const page = await ctx.newPage();

      await applyThemeAndAuth(page, c.theme, c.authRequired === false && authSession === null ? null : authSession);

      page.on('console', msg => {
        if (msg.type() === 'error') caseConsoleErrors.push(`${c.key}: ${msg.text()}`);
      });
      page.on('pageerror', err => caseConsoleErrors.push(`${c.key} pageerror: ${err.message}`));
      page.on('response', resp => {
        const st = resp.status();
        if (st >= 500 || (st === 404 && resp.url().includes('/api/'))) {
          caseApiFailures.push(`${c.key}: ${st} ${resp.url()}`);
        }
      });

      await navigateToScreen(page, cfg.appUrl, c);
      await tryToggleThemeViaUi(page, c.theme);
      await page.waitForTimeout(250);

      const metrics = await measureRegionsAndTokens(page, regions, c.width);
      const refMetrics = refGeometryCache.get(`${c.width}x${c.height}/${c.theme}`);

      if (metrics.bodyTextLen < 12 || metrics.renderedElements < 2) {
        checksObj.non_blank_rendered_dom = false;
        caseIssues.push(`Rendered page looks blank or skeletal (textLen=${metrics.bodyTextLen}, elements=${metrics.renderedElements}).`);
        deviations.push({
          code: 'DEV-BLANK-UI',
          severity: 'Critical',
          screen: c.id,
          viewport: `${c.width}x${c.height}`,
          theme: c.theme,
          criterion: 'Rendered Application UI',
          detail: caseIssues[caseIssues.length - 1]
        });
      }

      if (metrics.overflowPx > 2) {
        checksObj.no_horizontal_overflow = false;
        caseIssues.push(`Horizontal overflow detected (${metrics.overflowPx}px).`);
        deviations.push({
          code: 'DEV-OVERFLOW',
          severity: 'High',
          screen: c.id,
          viewport: `${c.width}x${c.height}`,
          theme: c.theme,
          criterion: 'Responsive Layout',
          detail: `Horizontal overflow of ${metrics.overflowPx}px at ${c.width}x${c.height}`
        });
      }

      if (metrics.brokenImgs > 0) {
        checksObj.zero_broken_images = false;
        caseIssues.push(`${metrics.brokenImgs} broken image(s) detected (naturalWidth === 0).`);
        deviations.push({
          code: 'DEV-BROKEN-MEDIA',
          severity: 'High',
          screen: c.id,
          viewport: `${c.width}x${c.height}`,
          theme: c.theme,
          criterion: 'Media Integrity',
          detail: `${metrics.brokenImgs} broken image element(s)`
        });
      }

      if (metrics.hasGenericErrorBanner) {
        checksObj.state_coverage = false;
        caseIssues.push('Error alert/banner text detected on rendered view.');
        deviations.push({
          code: 'DEV-ERROR-BANNER',
          severity: 'Critical',
          screen: c.id,
          viewport: `${c.width}x${c.height}`,
          theme: c.theme,
          criterion: 'Functional & API Health',
          detail: 'Rendered page contains error alert text (e.g. Unable to load / Failed to load / 500).'
        });
      }

      if (metrics.headerMainOverlap) {
        checksObj.region_hierarchy = false;
        caseIssues.push('Header overlaps primary content container.');
        deviations.push({
          code: 'DEV-REGION-OVERLAP',
          severity: 'High',
          screen: c.id,
          viewport: `${c.width}x${c.height}`,
          theme: c.theme,
          criterion: 'Layout Hierarchy',
          detail: 'Header overlaps main workspace region.'
        });
      }

      if (metrics.fontSizePx < 11) {
        checksObj.typography_readability = false;
        caseIssues.push(`Body font size too small (${metrics.fontSizePx}px < 11px).`);
      }

      // Verify required semantic regions exist & compute structural geometry delta against reference
      let maxDelta = 0;
      const geometryEntries = [];
      for (const r of regions) {
        if (c.width < (r.minViewportWidth || 0)) continue;
        const a = metrics.boxes[r.id];
        const t = refMetrics?.boxes?.[r.id] || null;

        if (r.required && (!a || a.width < 40 || a.height < 16)) {
          checksObj.region_hierarchy = false;
          caseIssues.push(`Required layout region '${r.id}' is missing or collapsed (${JSON.stringify(a)}).`);
          deviations.push({
            code: `DEV-MISSING-${r.id.toUpperCase()}`,
            severity: 'High',
            screen: c.id,
            viewport: `${c.width}x${c.height}`,
            theme: c.theme,
            criterion: `Region Presence (${r.id})`,
            detail: `Required region '${r.id}' missing or collapsed in ${c.key}`
          });
        }

        if (a && t) {
          const dx = Math.abs(a.x - t.x);
          const dy = Math.abs(a.y - t.y);
          const dw = Math.abs(a.width - t.width);
          const dMax = hasExternalVerifier ? Math.max(dx, dy, dw, Math.abs(a.height - t.height)) : Math.max(dx, dy);
          maxDelta = Math.max(maxDelta, dMax);
          geometryEntries.push({ region: r.id, actual: a, target: t });
        }
      }

      // Track light vs dark theme surface background color when both modes are required
      const screenVpKey = `${c.id}/${c.width}x${c.height}`;
      const themeMap = themeBodyBgByScreen.get(screenVpKey) || {};
      themeMap[c.theme] = metrics.bodyBg;
      themeBodyBgByScreen.set(screenVpKey, themeMap);

      if (caseConsoleErrors.length > 0) {
        checksObj.no_console_errors = false;
        caseIssues.push(...caseConsoleErrors);
        globalConsoleErrors.push(...caseConsoleErrors);
      }
      if (caseApiFailures.length > 0) {
        checksObj.no_api_5xx_errors = false;
        caseIssues.push(...caseApiFailures);
        globalApiFailures.push(...caseApiFailures);
      }

      const buf = await page.screenshot({ path: actualPath, fullPage: false, animations: 'disabled' });
      const actualSha = sha256(buf);

      // Compare against approved reference image if one matches this screen/theme/state/viewport
      let imgCmp = null;
      const matchedRefImg = c.refImage || refImages.find(ri =>
        (ri.screenId || '').toLowerCase() === String(c.id || '').toLowerCase() &&
        (ri.theme || 'light').toLowerCase() === String(c.theme || 'light').toLowerCase() &&
        (ri.state || 'default').toLowerCase() === String(c.state || 'default').toLowerCase()
      ) || refImages.find(ri =>
        (ri.screenId || '').toLowerCase() === String(c.id || '').toLowerCase() &&
        (ri.theme || 'light').toLowerCase() === String(c.theme || 'light').toLowerCase()
      ) || refImages.find(ri => (ri.screenId || '').toLowerCase() === String(c.id || '').toLowerCase()) || null;

      if (matchedRefImg) {
        imgCmp = await compareScreenshotToReference(actualPath, matchedRefImg, safeName);
        if (imgCmp) {
          imagesCompared++;
          const minStd = Number(thresholds.minLuminanceVariance) || 4.0;
          const maxDiff = Number(thresholds.maxMeanPixelDiffRatio) || 0.45;
          const minSim = Number(thresholds.minStructuralSimilarity) || 0.50;
          if (imgCmp.actualLuminanceStd < minStd) {
            const msg = `Screenshot for '${c.key}' lacks visual detail / is flat or blank (lumaStd=${imgCmp.actualLuminanceStd} < ${minStd}).`;
            caseIssues.push(msg);
            deviations.push({
              code: 'DEV-BLANK-UI', severity: 'Critical', screen: c.id,
              viewport: `${c.width}x${c.height}`, theme: c.theme, criterion: 'Approved Visual Fidelity', detail: msg
            });
          } else if (Math.abs(imgCmp.actualMeanLuminance - imgCmp.refMeanLuminance) > 125 &&
              ((imgCmp.refMeanLuminance < 85 && imgCmp.actualMeanLuminance > 195) ||
               (imgCmp.refMeanLuminance > 195 && imgCmp.actualMeanLuminance < 85))) {
            const msg = `Theme/surface luminance mismatch vs approved image '${matchedRefImg.assetId}' (refMean=${imgCmp.refMeanLuminance}, actualMean=${imgCmp.actualMeanLuminance}).`;
            caseIssues.push(msg);
            deviations.push({
              code: 'DEV-THEME-MISMATCH', severity: 'High', screen: c.id,
              viewport: `${c.width}x${c.height}`, theme: c.theme, criterion: 'Theme & Surface Fidelity', detail: msg
            });
          } else if (imgCmp.meanPixelDiffRatio > maxDiff && imgCmp.structuralSimilarity < minSim) {
            const msg = `Rendered screenshot diverges significantly from approved design '${matchedRefImg.assetId}' (diffRatio=${imgCmp.meanPixelDiffRatio} > ${maxDiff}, similarity=${imgCmp.structuralSimilarity} < ${minSim}).`;
            caseIssues.push(msg);
            deviations.push({
              code: 'DEV-IMAGE-MISMATCH', severity: 'High', screen: c.id,
              viewport: `${c.width}x${c.height}`, theme: c.theme, criterion: 'Approved Image Similarity', detail: msg
            });
          }
        }
      }

      const passed = caseIssues.length === 0 && buf.length >= 250;

      if (!passed) overallIssues.push(...caseIssues);

      captures.push({
        caseId: c.key,
        screenId: c.id,
        state: c.state,
        viewport: { width: c.width, height: c.height },
        theme: c.theme,
        actualScreenshotPath: actualFileName,
        actualScreenshotSha256: actualSha,
        referenceAssetId: matchedRefImg?.assetId || null,
        referenceImagePath: matchedRefImg?.archiveRelativePath || null,
        imageComparison: imgCmp,
        geometry: geometryEntries,
        checks: checksObj,
        consoleErrors: caseConsoleErrors,
        apiFailures: caseApiFailures,
        issues: caseIssues
      });

      screenResults.push({
        screenId: c.id,
        caseId: c.key,
        passed,
        viewport: `${c.width}x${c.height}`,
        theme: c.theme,
        state: c.state,
        actualFile: actualFileName,
        comparisonFile: imgCmp?.comparisonFileName || null,
        meanPixelDiffRatio: imgCmp?.meanPixelDiffRatio ?? null,
        structuralSimilarity: imgCmp?.structuralSimilarity ?? null,
        issues: caseIssues
      });

      manifest.push({
        caseId: c.key,
        screenId: c.id,
        state: c.state,
        viewport: `${c.width}x${c.height}`,
        theme: c.theme,
        fileName: actualFileName,
        sha256: actualSha,
        passed,
        maxGeometryDeltaPx: maxDelta,
        imagesCompared: imgCmp ? 1 : 0,
        meanPixelDiffRatio: imgCmp?.meanPixelDiffRatio ?? null,
        structuralSimilarity: imgCmp?.structuralSimilarity ?? null,
        comparisonFileName: imgCmp?.comparisonFileName || null,
        consoleErrorCount: caseConsoleErrors.length,
        apiFailureCount: caseApiFailures.length,
        overflowPx: metrics.overflowPx,
        error: caseIssues.length > 0 ? caseIssues.join(' | ') : null
      });

      await ctx.close();
    }

    // Check theme token differentiation when multiple themes are required
    if (Array.isArray(spec.themes) && spec.themes.includes('light') && spec.themes.includes('dark')) {
      for (const [screenVpKey, map] of themeBodyBgByScreen.entries()) {
        if (map.light && map.dark && map.light === map.dark) {
          const msg = `Light & Dark themes rendered identical body background '${map.light}' on ${screenVpKey}.`;
          overallIssues.push(msg);
          deviations.push({
            code: 'DEV-THEME-IGNORED',
            severity: 'High',
            screen: screenVpKey.split('/')[0],
            viewport: screenVpKey.split('/')[1] || 'desktop',
            theme: 'dark',
            criterion: 'Light & Dark Theme Support',
            detail: msg
          });
        }
      }
    }

    // 3. Exercise real interactive browser workflows
    await runInteractiveChecks(browser, cfg.appUrl, spec, authSession, deviations, overallIssues, globalApiFailures);
  } finally {
    await browser.close();
  }

  const contextObj = {
    headSha: cfg.headSha,
    baseSha: cfg.baseSha,
    payloadHash: cfg.payloadHash,
    specSha256: cfg.specSha256,
    referenceSha256: cfg.referenceSha256,
    requirementId: cfg.requirementId,
    designArtifactId: cfg.designArtifactId || null,
    artifactSource: cfg.artifactSource || null,
    taskId: cfg.taskId,
    captureRunId: cfg.captureRunId,
    reviewerId: cfg.reviewerId,
    workerId: cfg.workerId,
    independentReview: true
  };

  const receipt = {
    schemaVersion: '1.0',
    headSha: cfg.headSha,
    baseSha: cfg.baseSha,
    payloadHash: cfg.payloadHash,
    specSha256: cfg.specSha256,
    referenceSha256: cfg.referenceSha256,
    requirementId: cfg.requirementId,
    designArtifactId: cfg.designArtifactId || null,
    taskId: cfg.taskId,
    captureRunId: cfg.captureRunId,
    reviewerId: cfg.reviewerId,
    verdict: overallIssues.length === 0 ? 'PASS' : 'NEED_FIX',
    issues: overallIssues,
    deviations,
    captures
  };

  fs.writeFileSync(path.join(cfg.artifactDir, 'receipt.json'), JSON.stringify(receipt, null, 2));
  fs.writeFileSync(path.join(cfg.artifactDir, 'context.json'), JSON.stringify(contextObj, null, 2));
  fs.writeFileSync(path.join(cfg.artifactDir, 'manifest.json'), JSON.stringify(manifest, null, 2));

  let verifierResult = null;
  let verifierError = null;
  if (verifier && typeof verifier.verify === 'function') {
    try {
      verifierResult = verifier.verify({
        spec,
        specBytes,
        referenceBytes,
        receipt,
        context: contextObj,
        artifactDir: cfg.artifactDir
      });
    } catch (err) {
      verifierError = err.message;
      overallIssues.push(`External visual verifier failed: ${err.message}`);
    }
  }

  const blockingDevs = deviations.filter(d => d.severity === 'Critical' || d.severity === 'High');
  const passedCases = manifest.filter(m => m.passed).length;
  const failedCases = cases.length - passedCases;
  const passedOverall = !verifierError && failedCases === 0 && overallIssues.length === 0 && blockingDevs.length === 0;

  const expectedScreensList = Array.isArray(cfg.boundScreens) && cfg.boundScreens.length > 0
    ? cfg.boundScreens.filter(s => s.required !== false).map(s => s.screenId)
    : Array.from(new Set(cases.filter(c => c.required !== false).map(c => c.id)));
  const verifiedScreensSet = new Set(
    expectedScreensList.filter(sid => {
      const matches = screenResults.filter(sr => String(sr.screenId || '').toLowerCase() === String(sid).toLowerCase());
      return matches.length > 0 && matches.every(sr => sr.passed);
    })
  );

  const resultSummary = {
    verdict: passedOverall ? 'PASS' : 'NEED_FIX',
    totalCases: cases.length,
    passedCases,
    failedCases,
    screensExpected: expectedScreensList.length,
    screensVerified: verifiedScreensSet.size,
    imagesCompared,
    screenResults,
    multimodalComparison: {
      imagesCompared,
      thresholds,
      referenceImageCount: refImages.length
    },
    verifierResult,
    verifierError,
    visualChecks: {
      hasDesignSpec,
      hasReferenceHtml,
      hasReferenceImages: refImages.length > 0,
      usedExternalVerifier: Boolean(verifier),
      tolerancePx,
      blockingDeviationCount: blockingDevs.length
    },
    deviations: deviations.slice(0, 40),
    issues: overallIssues.slice(0, 30),
    consoleErrors: globalConsoleErrors.slice(0, 30),
    apiFailures: globalApiFailures.slice(0, 30),
    manifest
  };

  console.log(JSON.stringify(resultSummary, null, 2));
  if (!passedOverall) {
    process.exitCode = 1;
  }
}

run().catch(err => {
  console.error(err?.stack || String(err));
  process.exit(1);
});
