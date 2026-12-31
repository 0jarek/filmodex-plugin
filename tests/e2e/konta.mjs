// Łączenie kont w prawdziwej przeglądarce: zwykły użytkownik na komputerze i telefonie oraz administrator na stronie ustawień.
import { start, sleep } from './przegladarka.mjs';
const [base, cdp, outDir, fake, first, second] = process.argv.slice(2);
const short = second === 'podsciezka';
const { open, popup, login, signIn, view, has, click, fits, expect, dialogs, finish } = await start(base, cdp, outDir);
const portal = body => fetch(fake + '/_test/set', { method: 'POST', body: JSON.stringify(body) });
const state = () => fetch(fake + '/_test/state').then(r => r.json());
const code = `document.querySelector('#code').textContent`;
const page = '/Filmodex/polacz';

console.log('1. zalogowany w przeglądarce');
const user = short ? 'jan' : 'ola';
const one = await open({ mobile: false }); await login(one, user);
await one.go(page); await one.until('konto rozpoznane', `${view('ready')} && document.querySelector('[data-view=ready] .name').textContent === '${user}'`);
await one.shot('polacz-1-gotowe');
await one.js(click('make')); await one.until('kod', `${view('code')} && /^[2-9A-Z]{5}-[2-9A-Z]{5}$/.test(${code})`); await one.shot('polacz-2-kod');
expect('kodu nie ma w adresie', !(await one.js('location.href')).includes(await one.js(code)));
await portal({ enterCode: { code: await one.js(code), accountRef: first } });
await one.until('potwierdzenie z nazwą konta portalu', `${view('linked')} && /Portal (Ola|Jan)/.test(document.querySelector('#accountName').textContent)`); await one.shot('polacz-3-polaczone');
await one.go(page); await one.until('po powrocie nadal połączone', view('linked'));
expect('strona nie zmieniła nazwy urządzenia tej sesji', await one.js(`fetch('${base}/Sessions', { headers: { Authorization: 'MediaBrowser Token="' + JSON.parse(localStorage.jellyfin_credentials).Servers[0].AccessToken + '"' } }).then(r => r.json()).then(s => s.every(x => x.Client !== 'Filmodex' && x.DeviceName !== 'Filmodex'))`));
await one.go('/web/'); await one.until('sesja w Jellyfinie dalej działa', `!!window.ApiClient && ApiClient.getCurrentUser().then(u => u.Name === '${user}')`);

const admin = await open({ mobile: false }); await login(admin, 'admin', 'admin-test');
const settings = async () => { await admin.go('/web/#/configurationpage?name=Filmodex'); await admin.until('strona ustawień z powiązaniami', `document.querySelector('#fxLinks') && !document.querySelector('#fxLinks').hidden`); };
await settings();
await admin.until('adres strony dla użytkowników', `document.querySelector('#fxLinkPage').href === '${base}/Filmodex/polacz'`);

if (!short) {
  console.log('2. telefon bez logowania, po angielsku, ciemny motyw');
  const phone = await open({ dark: true, lang: 'en' }); await phone.go(page);
  await phone.until('wybór sposobu', `${view('login')} && !document.querySelector('#quickPart').hidden && ${has('Sign in to Jellyfin')}`); await phone.shot('polacz-4-logowanie-en');
  expect('strona mieści się na telefonie, link do logowania', await fits(phone) && await phone.js(`document.querySelector('#signIn').href`) === base + '/web/');
  await phone.js(click('signIn')); const tab = await popup(phone, { lang: 'en' }); await signIn(tab, 'ewa');
  await phone.until('po zalogowaniu w drugiej karcie konto rozpoznane samo', `${view('ready')} && ${has('ewa')}`);
  await phone.js(click('other')); await phone.until('„to nie moje konto” wraca do wyboru', view('login'));
  await phone.js(click('language')); await phone.until('zmiana języka', has('Zaloguj się w Jellyfinie'));

  console.log('3. Szybkie połączenie');
  const quick = await open(); await quick.go(page); await quick.until('strona', `${view('login')} && !document.querySelector('#quickPart').hidden`);
  await quick.js(click('quick')); await quick.until('kod Szybkiego połączenia', `${view('quick')} && /^\\d{6}$/.test(document.querySelector('#quickCode').textContent)`); await quick.shot('polacz-5-szybkie');
  const jan = await open({ mobile: false }); await login(jan, 'jan');
  const approve = value => jan.js(`ApiClient.ajax({ type: 'POST', url: ApiClient.getUrl('QuickConnect/Authorize', { code: '${value}' }) }).then(() => 1)`);
  await approve(await quick.js(`document.querySelector('#quickCode').textContent`));
  await quick.until('od razu kod do portalu', `${view('code')} && document.querySelector('[data-view=code] .name').textContent === 'jan' && ${code}.length === 11`);
  expect('kod mieści się na telefonie', await fits(quick)); await quick.shot('polacz-6-kod-telefon');
  const devices = () => admin.js(`ApiClient.getJSON(ApiClient.getUrl('Devices')).then(r => r.Items.filter(d => d.Id.startsWith('filmodex-polacz-')).length)`);
  await sleep(500); expect('tymczasowa sesja zamknięta', await devices() === 0);
  await portal({ enterCode: { code: await quick.js(code), accountRef: second } });
  await quick.until('potwierdzenie dociera bez sesji', view('linked'));
  const gone = await open(); await gone.go(page); await gone.until('strona', `${view('login')} && !document.querySelector('#quickPart').hidden`);
  await gone.js(click('quick')); await gone.until('kod', `/^\\d{6}$/.test(document.querySelector('#quickCode').textContent)`);
  const late = await gone.js(`document.querySelector('#quickCode').textContent`); await gone.close(); await approve(late);
  expect('zatwierdzenie po zamknięciu karty zostawia sesję do posprzątania', await devices() === 1);

  console.log('4. administrator');
  await settings();
  await admin.until('obie pary z nazwami', `${has('ola ↔ Portal Ola')} && ${has('jan ↔ Portal Jan')}`); await admin.shot('ustawienia-powiazania');
  const button = name => `[...document.querySelectorAll('#fxLinkList .fxLink')].find(r => r.innerText.includes('${name}')).querySelector('button').click()`;
  dialogs.length = 0; dialogs.accept = false; await admin.js(button('ola')); await sleep(1000);
  expect('rezygnacja w pytaniu niczego nie rozłącza', Object.values((await state()).links).some(l => l.account === first && l.state === 'active') && /ola.*Portal Ola/.test(dialogs[0]), dialogs);
  dialogs.accept = true; await admin.js(button('ola')); await admin.until('rozłączone', `!${has('ola ↔')} && ${has('Konta rozłączone.')}`);
  await admin.until('konto portalu znów wolne', `[...document.querySelector('#fxAccount').options].some(o => o.text === 'Portal Ola')`);
  await admin.js(`(() => { for (const [id, text] of [['fxUser', 'ewa'], ['fxAccount', 'Portal Ola']]) { const s = document.querySelector('#' + id); s.value = [...s.options].find(o => o.text === text).value; } })()`);
  dialogs.length = 0; await admin.js(click('fxLink')); await admin.until('połączone przez administratora', has('ewa ↔ Portal Ola'));
  expect('pytanie ma obie nazwy', dialogs.length === 1 && dialogs[0].includes('ewa') && dialogs[0].includes('Portal Ola'), dialogs);
  await admin.js(click('fxLang')); await admin.until('wersja angielska', `${has('Linked accounts')} && ${has('Unlink')}`); await admin.shot('ustawienia-powiazania-en');
}
finish();
console.log('KONTA OK'); process.exit(0);
