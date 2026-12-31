// Zgody na http:// i na niesprawdzony certyfikat w prawdziwej przeglądarce: pola, ostrzeżenia, cofnięcie, zmiana adresu.
import { writeFileSync } from 'node:fs';
const [base, cdp, http, https, outDir] = process.argv.slice(2);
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
const set = (id, value) => js(`(() => { const i = document.querySelector('#${id}'); i.value = ${JSON.stringify(value)}; i.dispatchEvent(new Event('input')); })(); 1`);
const shown = id => `!document.querySelector('#${id}').hidden`;
const submit = id => js(`document.querySelector('#${id} button[type=submit]').click(); 1`);
const sent = async () => (await (await fetch(http + '/_test/requests')).json()).length;
const titles = async () => Object.values((await (await fetch(http + '/_test/state')).json()).copies).map(c => c.title);
const same = (what, a, b) => { if (JSON.stringify(a) !== JSON.stringify(b)) throw new Error(`${what}: ${JSON.stringify(a)} zamiast ${JSON.stringify(b)}`); console.log('  ok:', what); };

await send('Page.enable'); await send('Runtime.enable');
await send('Emulation.setDeviceMetricsOverride', { width: 1300, height: 1250, deviceScaleFactor: 1, mobile: false });
await send('Page.navigate', { url: base + '/web/' });
await until('panel Jellyfina', '!!window.ApiClient && !!window.Dashboard');
await js(`localStorage.setItem('filmodex-lang', 'pl'); ApiClient.authenticateUserByName('admin','admin-test').then(()=>'ok')`);
await send('Page.navigate', { url: base + '/web/#/configurationpage?name=Filmodex' });
await until('formularz połączenia', `!document.querySelector('#fxConnect').hidden && ${text('Połącz z portalem')}`);

// Pole widać tylko tam, gdzie coś zmienia.
await set('fxUrl', 'http://localhost:9099'); await until('localhost bez pól', `!(${shown('fxHttpRow')}) && !(${shown('fxCertRow')})`);
await set('fxUrl', https); await until('https: tylko certyfikat', `!(${shown('fxHttpRow')}) && ${shown('fxCertRow')}`);
await click('fxCert');
await set('fxUrl', http); await until('http: tylko szyfrowanie, stara zgoda skasowana', `${shown('fxHttpRow')} && !(${shown('fxCertRow')}) && !document.querySelector('#fxCert').checked && !document.querySelector('#fxHttp').checked`);
await shot('1-http');

await set('fxCode', 'KOD-1'); await set('fxName', 'Serwer testowy'); await submit('fxForm');
await until('bez zgody jest wyjaśnienie', text('Ten adres nie jest szyfrowany'));
same('bez zgody nic nie wyszło', await sent(), 0);
await click('fxHttp'); await submit('fxForm');
await until('połączono po http', `!document.querySelector('#fxConnected').hidden && ${text('Połączenie z portalem nie jest szyfrowane.')}`);
await js(`document.querySelectorAll('#fxLibs input').forEach(b => b.click()); 1`);
await click('fxSaveLibs');
await until('film w portalu', `/Kopie w portalu\\s+1/.test(document.querySelector('#fxState').innerText)`);
same('portal ma film', await titles(), ['Film']);
await shot('2-polaczono-pl');
await click('fxLang'); await until('ostrzeżenie po angielsku', text('The connection to the portal is not encrypted.') + ' && ' + text('I understand the risk, use an unencrypted connection (http://)')); await shot('3-polaczono-en'); await click('fxLang');

await click('fxNewHttp'); await submit('fxAddress');
await until('cofnięta zgoda zatrzymuje', text('plugin nic pod niego nie wysyła') + ` && !(${text('Połączenie z portalem nie jest szyfrowane.')})`);
const before = await sent();
await click('fxCheck'); await click('fxSync'); await sleep(12000);
same('po cofnięciu nic nie wychodzi', await sent(), before);

await set('fxNewUrl', https); await until('nowy adres: pole certyfikatu, niezaznaczone', `${shown('fxNewCertRow')} && !(${shown('fxNewHttpRow')}) && !document.querySelector('#fxNewCert').checked`);
await submit('fxAddress'); await until('nieznany certyfikat', text('Certyfikat portalu jest nieprawidłowy'));
await sleep(6000);
same('odświeżanie strony nie kasuje wpisanego adresu', await js(`document.querySelector('#fxNewUrl').value`), https);
await click('fxNewCert'); await submit('fxAddress');
await until('połączono bez sprawdzania certyfikatu', text('Plugin nie sprawdza certyfikatu portalu.') + ` && /Portal\\s+https/.test(document.querySelector('#fxState').innerText) && document.querySelector('#fxNewCert').checked`);
await until('stan aktywny', text('aktywne'));
await shot('4-certyfikat-pl');
const own = errors.filter(e => /filmodex|fx[A-Z]/i.test(e));
if (own.length) throw new Error('błędy skryptu strony: ' + own.join('\n'));
console.log('ZGODY OK'); process.exit(0);
