// Wspólne dla testów stron użytkownika w prawdziwej przeglądarce.
import { writeFileSync } from 'node:fs';
export const sleep = ms => new Promise(r => setTimeout(r, ms));
export async function start(base, cdp, outDir) {
const errors = [], hosts = new Set(), sent = [];
async function connect(url, listen = () => {}) {
  const ws = new WebSocket(url); await new Promise((ok, bad) => { ws.onopen = ok; ws.onerror = bad; });
  let n = 0; const waiting = new Map();
  const send = (method, params = {}) => new Promise((ok, bad) => { waiting.set(++n, m => m.error ? bad(new Error(m.error.message)) : ok(m.result)); ws.send(JSON.stringify({ id: n, method, params })); });
  ws.onmessage = e => { const m = JSON.parse(e.data); waiting.get(m.id)?.(m); waiting.delete(m.id); if (m.method) listen(m, send); };
  return send;
}
let version;
for (let i = 0; i < 40 && !version; i++, await sleep(500)) version = await fetch(cdp + '/json/version').then(r => r.json()).catch(() => null);
const browser = await connect(version.webSocketDebuggerUrl);
const dialogs = Object.assign([], { accept: true });
// Każde okno ma osobny kontekst, czyli osobne logowanie, jak dwa różne urządzenia.
async function attach(targetId, browserContextId, { mobile = true, dark = false, lang = 'pl', script = '' } = {}) {
  const send = await connect(`${cdp.replace('http', 'ws')}/devtools/page/${targetId}`, (m, reply) => {
    if (m.method === 'Page.javascriptDialogOpening') { dialogs.push(m.params.message); reply('Page.handleJavaScriptDialog', { accept: dialogs.accept }); }
    if (m.method === 'Runtime.exceptionThrown') errors.push(m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text);
    if (m.method === 'Network.requestWillBeSent' && m.params.documentURL?.match(/\/Filmodex\/polacz/)) { hosts.add(new URL(m.params.request.url).host); sent.push(JSON.stringify(m.params.request)); }
  });
  await send('Page.enable'); await send('Runtime.enable'); await send('Network.enable');
  await send('Emulation.setDeviceMetricsOverride', { width: mobile ? 360 : 1200, height: mobile ? 740 : 1300, deviceScaleFactor: 1, mobile });
  await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: dark ? 'dark' : 'light' }] });
  await send('Emulation.setLocaleOverride', { locale: lang }).catch(() => {}); // karta otwarta przez stronę ma już język pierwszej
  await send('Page.addScriptToEvaluateOnNewDocument', { source: `localStorage.getItem('filmodex-lang') || localStorage.setItem('filmodex-lang', '${lang}');` + script });
  const js = async expression => { const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true }); if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text); return r.result.value; };
  const until = async (what, x, t = 30000) => {
    for (const e = Date.now() + t; Date.now() < e; await sleep(250)) if (await js(x).catch(() => false)) return console.log('  ok:', what);
    throw new Error(`nie doczekano: ${what} | ${(await js('location.href + " " + document.body.innerText.slice(0, 700)')).replace(/\s+/g, ' ')} | ${errors.join(' ; ').slice(0, 800)}`);
  };
  const shot = async name => writeFileSync(`${outDir}/${name}.png`, Buffer.from((await send('Page.captureScreenshot')).data, 'base64'));
  const close = () => browser('Target.closeTarget', { targetId });
  return { js, until, shot, close, send, targetId, browserContextId, go: url => send('Page.navigate', { url: base + url }) };
}
async function open(options) {
  const { browserContextId } = await browser('Target.createBrowserContext');
  const { targetId } = await browser('Target.createTarget', { url: 'about:blank', browserContextId });
  return attach(targetId, browserContextId, options);
}
/** Karta otwarta przez stronę w tym samym oknie. */
async function popup(w, options) {
  for (let i = 0; i < 40; i++, await sleep(250)) {
    const t = (await browser('Target.getTargets')).targetInfos.find(t => t.type === 'page' && t.browserContextId === w.browserContextId && t.targetId !== w.targetId);
    if (t) return attach(t.targetId, w.browserContextId, options);
  }
  throw new Error('strona nie otworzyła karty');
}
const login = async (w, name, password = name + '-haslo') => { await w.go('/web/'); await w.until(`${name}: Jellyfin otwarty`, '!!window.ApiClient'); await w.js(`ApiClient.authenticateUserByName('${name}','${password}').then(() => 1)`); await sleep(1500); };
/** Logowanie zwykłym formularzem Jellyfina. */
const signIn = async (w, name) => {
  await w.until('nowa karta z logowaniem Jellyfina', `!!window.ApiClient && location.hash.includes('login') && !!document.querySelector('.manualLoginForm:not(.hide) #txtManualName')`); await sleep(1500);
  await w.js(`(() => { document.querySelector('#txtManualName').value = '${name}'; document.querySelector('#txtManualPassword').value = '${name}-haslo'; document.querySelector('.manualLoginForm button[type=submit]').click(); })()`);
};
const view = name => `document.querySelector('[data-view=${name}]') && !document.querySelector('[data-view=${name}]').hidden`;
const has = part => `document.body.innerText.includes(${JSON.stringify(part)})`;
const click = id => `document.querySelector('#${id}').click()`;
const fits = w => w.js('document.documentElement.scrollWidth <= innerWidth');
const expect = (what, ok, details = '') => { if (!ok) throw new Error(`${what}: ${JSON.stringify(details)}`); console.log('  ok:', what); };
const finish = () => {
  const own = errors.filter(e => /filmodex|polacz|fx[A-Z]/i.test(e));
  expect('bez błędów skryptów i bez obcych adresów', !own.length && [...hosts].every(h => h === new URL(base).host), [own, [...hosts]]);
};
return { open, popup, login, signIn, view, has, click, fits, expect, dialogs, sent, finish };
}
