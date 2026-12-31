/** Części wspólne stron dla zwykłego użytkownika: język, wygląd, sesja Jellyfina i wybór właściwego serwera. */
window.Filmodex = (function () {
  'use strict';
  var T = {
    pl: {
      loading: 'Chwileczkę…', retry: 'Spróbuj ponownie', signIn: 'Zaloguj się w Jellyfinie',
      e_portal: 'Portal teraz nie odpowiada. Spróbuj za chwilę.', e_network: 'Nie udało się połączyć z Jellyfinem. Sprawdź połączenie i spróbuj ponownie.'
    },
    en: {
      loading: 'One moment…', retry: 'Try again', signIn: 'Sign in to Jellyfin',
      e_portal: 'The portal is not responding right now. Try again in a moment.', e_network: 'Could not reach Jellyfin. Check your connection and try again.'
    }
  };
  // Jellyfin może działać pod podścieżką, np. /jellyfin/Filmodex/polacz.
  var root = location.pathname.replace(/\/filmodex\/polacz$/i, '');
  var $ = function (id) { return document.getElementById(id); };
  var stored = function (key) { try { return localStorage.getItem(key); } catch (e) { return null; } };
  var lang = stored('filmodex-lang') || (/^pl/i.test(navigator.language) ? 'pl' : 'en');
  if (!T[lang]) { lang = 'en'; }

  var session = { token: null, temporary: false }; // temporary: z Szybkiego połączenia, trzeba ją zamknąć
  var device = '';
  var page = { view: 'loading', error: null };

  // Przy sesji z przeglądarki podajemy sam token: Jellyfin zapisałby nasze dane jako nazwę tamtego urządzenia.
  function headers() {
    var own = 'Client="Filmodex", Device="Filmodex", DeviceId="' + device + '", Version="1"', auth = session.token ? 'Token="' + encodeURIComponent(session.token) + '"' : '';
    return { Authorization: 'MediaBrowser ' + (session.token && !session.temporary ? auth : own + (auth && ', ' + auth)), 'Content-Type': 'application/json' };
  }

  function call(method, path, body, keepalive) {
    return fetch(root + path, { method: method, headers: headers(), body: body ? JSON.stringify(body) : undefined, keepalive: !!keepalive, credentials: 'omit', cache: 'no-store' }).then(function (r) {
      if (r.ok) { return r.status === 204 ? null : r.json(); }
      return r.json().catch(function () { return {}; }).then(function (e) { throw { status: r.status, code: e && e.error }; });
    });
  }

  function render() {
    document.documentElement.lang = lang;
    document.title = T[lang].title + ' – Filmodex';
    document.querySelectorAll('[data-t]').forEach(function (e) { e.textContent = T[lang][e.dataset.t]; });
    document.querySelectorAll('[data-view]').forEach(function (e) { e.hidden = e.dataset.view !== page.view; });
    $('language').textContent = lang === 'pl' ? 'English' : 'Polski';
    $('error').hidden = !page.error;
    $('error').textContent = page.error ? T[lang][page.error] : '';
    // Do tej chwili strona jest pusta, żeby natychmiastowe przejście nie migało.
    document.body.classList.add('ready');
  }

  function show(name, problem) { page.view = name; page.error = problem || null; render(); }

  function problem(e) {
    if (!e || !e.status) { return 'e_network'; }
    return T.pl['e_' + e.code] ? 'e_' + e.code : 'e_portal';
  }

  // Lista Jellyfina może zawierać też inne serwery. Ich tokenów nie wolno tu wysłać.
  /** Token i ID tego serwera z sesji zapisanej przez Jellyfin Web albo null. */
  function savedSession() {
    return call('GET', '/System/Info/Public').then(function (info) {
      var servers = [];
      try { servers = JSON.parse(stored('jellyfin_credentials')).Servers || []; } catch (e) { servers = []; }
      var server = servers.filter(function (s) { return s.AccessToken && s.Id === info.Id; })[0];
      return server ? { token: server.AccessToken, serverId: info.Id } : null;
    });
  }

  /** Wspólny start strony. onReturn: ktoś wrócił na kartę albo zalogował się w innej. */
  function start(texts, run, onReturn) {
    ['pl', 'en'].forEach(function (l) { Object.assign(T[l], texts[l]); });
    $('language').addEventListener('click', function () {
      lang = lang === 'pl' ? 'en' : 'pl';
      try { localStorage.setItem('filmodex-lang', lang); } catch (e) { /* tylko wygoda */ }
      render();
    });
    $('signIn').href = root + '/web/';
    $('retry').addEventListener('click', run);
    document.addEventListener('visibilitychange', function () { if (!document.hidden) { onReturn(); } });
    addEventListener('storage', function (e) { if (e.key === 'jellyfin_credentials') { onReturn(); } });
    // Strona wyjęta z pamięci przeglądarki po „Wstecz” ma nieaktualny stan.
    addEventListener('pageshow', function (e) { if (e.persisted) { run(); } });
    run();
  }

  return {
    root: root, $: $, session: session, page: page, call: call, show: show, problem: problem, savedSession: savedSession, start: start,
    text: function (key) { return T[lang][key]; },
    setDevice: function (id) { device = id; }
  };
})();
