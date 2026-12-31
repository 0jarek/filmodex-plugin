// Przechodzi stronę ustawień w prawdziwej przeglądarce jak administrator: połączenie, wybór bibliotek, język, rotacja, odłączenie.
import { writeFileSync } from 'node:fs';
const [base, cdp, portal, outDir] = process.argv.slice(2);
const sleep = ms => new Promise(r => setTimeout(r, ms));
let tab;
for (let i = 0; i < 40 && !tab; i++, await sleep(500)) tab = await fetch(`${cdp}/json/new?about:blank`, { method: 'PUT' }).then(r => r.json()).catch(() => null);
const ws = new WebSocket(tab.webSocketDebuggerUrl);
await new Promise((ok, bad) => { ws.onopen = ok; ws.onerror = bad; });
let n = 0; const waiting = new Map(); const errors = [];
ws.onmessage = e => {
  const m = JSON.parse(e.data);
  if (waiting.has(m.id)) { waiting.get(m.id)(m); waiting.delete(m.id); }
  if (m.method === 'Page.javascriptDialogOpening') send('Page.handleJavaScriptDialog', { accept: true });
  if (m.method === 'Runtime.exceptionThrown') errors.push(m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text);
};
const send = (method, params = {}) => new Promise((ok, bad) => { waiting.set(++n, m => m.error ? bad(new Error(m.error.message)) : ok(m.result)); ws.send(JSON.stringify({ id: n, method, params })); });
const js = async expression => { const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails)); return r.result.value; };
const until = async (what, x, t = 40000) => {
  for (const e = Date.now() + t; Date.now() < e; await sleep(250)) if (await js(x).catch(() => false)) { console.log('  ok:', what); return; }
  throw new Error('nie doczekano: ' + what + ' | błędy skryptów: ' + errors.join(' ; ').slice(0, 1500) + ' | biblioteki: ' + await js(`document.querySelector('#fxLibs')?.outerHTML.slice(0, 1500)`) + ' | ' + await js('document.body.innerText.slice(0, 900)'));
};
const shot = async name => writeFileSync(`${outDir}/${name}.png`, Buffer.from((await send('Page.captureScreenshot', { captureBeyondViewport: true })).data, 'base64'));
const text = part => `document.querySelector('#FilmodexPage').innerText.includes(${JSON.stringify(part)})`;
const click = id => js(`document.querySelector('#${id}').click(); 1`);
const set = (id, value) => js(`document.querySelector('#${id}').value = ${JSON.stringify(value)}; 1`);

await send('Page.enable'); await send('Runtime.enable');
await send('Emulation.setDeviceMetricsOverride', { width: 1300, height: 1250, deviceScaleFactor: 1, mobile: false });
await send('Page.navigate', { url: base + '/web/' });
await until('panel Jellyfina', '!!window.ApiClient && !!window.Dashboard');
await js(`localStorage.setItem('filmodex-lang', 'pl'); ApiClient.authenticateUserByName('admin','admin-test').then(()=>'ok')`);
await send('Page.navigate', { url: base + '/web/#/configurationpage?name=Filmodex' });
await until('formularz połączenia', `!document.querySelector('#fxConnect').hidden && ${text('Połącz z portalem')}`);
await shot('1-polaczenie');

await set('fxUrl', portal); await set('fxCode', 'ZLY-KOD'); await set('fxName', 'Serwer testowy');
await js(`document.querySelector('#fxForm button').click(); 1`);
await until('zły kod daje czytelny błąd', text('Kod jest nieprawidłowy'));
await set('fxCode', 'KOD-1');
await js(`document.querySelector('#fxForm button').click(); 1`);
await until('połączono', `!document.querySelector('#fxConnected').hidden && ${text('Połączono.')}`);
if (await js(`[...document.querySelectorAll('#fxLibs input')].some(b => b.checked)`)) throw new Error('biblioteka zaznaczona domyślnie');
await js(`document.querySelectorAll('#fxLibs input').forEach(b => b.click()); 1`);
await until('rodzaj i liczby przy bibliotekach', ['Filmy PL (filmy)', 'Filmy: 1', 'Seriale (seriale)', 'Seriale: 1, Odcinki: 2, Odcinki bez serialu: 1'].map(text).join(' && '));
await click('fxSaveLibs');
await until('zapisano biblioteki', text('Zapisano.'));
await until('pusty folder jest wyjaśniony', text('Folder jest pusty.'));
await shot('2-pusta-biblioteka');
await js(`[...document.querySelectorAll('#fxLibs button')].find(b => b.textContent.includes('celowo pusty')).click(); 1`);
await until('potwierdzenie pustego folderu', `!${text('Folder jest pusty.')}`);
await until('film w portalu', `/Kopie w portalu\\s+1/.test(document.querySelector('#fxState').innerText)`);
await until('strona mówi, dlaczego nie ma seriali', text('Portal nie przyjmuje jeszcze seriali') + ' && ' + text('Odcinki bez serialu nie trafią do portalu'));
await fetch(process.env.ATRAPA + '/_test/set', { method: 'POST', body: JSON.stringify({ itemTypes: ['movie', 'series', 'episode'] }) });
await click('fxCheck');
await until('seriale w portalu, komunikat znika', `/Seriale w portalu\\s+1/.test(document.querySelector('#fxState').innerText) && /Kopie w portalu\\s+2/.test(document.querySelector('#fxState').innerText) && !${text('nie przyjmuje jeszcze seriali')}`);
await until('pełna synchronizacja zakończona', `!/synchronizacja\\s+jeszcze nie było/.test(document.querySelector('#fxState').innerText) && !${text('Trwa pełna')}`);
await shot('3-polaczono-pl');
await click('fxLang');
await until('wersja angielska', text('Run full sync now') + ' && ' + text('Disconnect from portal'));
await shot('4-polaczono-en');
await click('fxRotate');
await until('rotacja sekretu', text('Secret changed.'));
await click('fxDisconnect');
await until('odłączono', `!document.querySelector('#fxConnect').hidden && ${text('Disconnected from the portal.')}`);

// Zgoda dla biblioteki mieszanej i nieczytelny serial: podstawiamy odpowiedź serwera, bo te stany sprawdzają inne grupy.
await js(`(() => {
  const real = ApiClient.ajax.bind(ApiClient); window.fxPosts = [];
  ApiClient.ajax = o => {
    if (o.type === 'POST') { window.fxPosts.push(o.url); if (o.url.includes('ConfirmSeries')) { return Promise.resolve({}); } }
    return real(o).then(v => v && v.Libraries ? { ...v, Connected: true, State: 'active', PortalSeries: true, BlockedSeries: ['Serial <b>X</b>'], Libraries: v.Libraries.map(l => ({ ...l, Kind: 'Mixed', Selected: true, NeedsSeriesConfirm: true })) } : v);
  }; })(); 1`);
await until('prośba o zgodę na seriale', text('Send series too') + ' && ' + text('cannot be read: Serial <b>X</b>.'));
await js(`[...document.querySelectorAll('#fxLibs button')].find(b => b.textContent === 'Send series too').click(); 1`);
await until('przycisk wysyła zgodę', `window.fxPosts.some(u => /Libraries\\/[0-9a-f-]{36}\\/ConfirmSeries$/.test(u))`);
await shot('5-zgoda-en');
const own = errors.filter(e => /filmodex|fx[A-Z]/i.test(e));
if (own.length) throw new Error('błędy skryptu strony: ' + own.join('\n'));
console.log('STRONA OK'); process.exit(0);
