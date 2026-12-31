(function () {
  'use strict';
  var T = {
    pl: {
      title: 'Połącz konto z portalem', unavailable: 'Łączenie kont nie jest teraz dostępne na tym serwerze. Spróbuj później albo zapytaj administratora.',
      loginHelp: 'Najpierw potwierdź, które konto Jellyfina jest Twoje.', signInBack: 'Otworzy się nowa karta. Po zalogowaniu wróć tutaj.', or: 'albo',
      quick: 'Użyj Szybkiego połączenia', quickHelp: 'Dla osób zalogowanych w aplikacji Jellyfin na telefonie lub innym urządzeniu.',
      quickEnter: 'W aplikacji Jellyfin, w której jesteś już zalogowany, otwórz ustawienia swojego konta, wybierz „Szybkie połączenie” i wpisz:', quickWait: 'Czekam na potwierdzenie. Nie zamykaj tej strony.', cancel: 'Anuluj',
      intro: 'Portal pokaże, co oglądasz, co masz za sobą i co lubisz, jeśli połączysz z nim swoje konto Jellyfin. Będzie też mógł zmieniać Twoje ulubione w Jellyfinie i nic więcej.', account: 'Konto Jellyfin:', make: 'Pokaż kod', other: 'To nie moje konto',
      whatTitle: 'Co zobaczy i co może portal?', what: 'Portal zobaczy, które filmy i odcinki masz obejrzane, kiedy, w którym miejscu przerwano oglądanie i jakie masz ulubione filmy i seriale. Może zmieniać Twoje ulubione w Jellyfinie i nic więcej. Portal nie dostaje Twojego hasła, nazwy konta Jellyfina ani nazw urządzeń. Rozłączysz się w portalu w każdej chwili.',
      codeHelp: 'Wpisz ten kod w portalu, na stronie swojego konta:', copy: 'Kopiuj kod', copied: 'Skopiowano', portal: 'Otwórz portal', codeWait: 'Kod działa 10 minut i tylko raz. Gdy go wpiszesz, zobaczysz tu potwierdzenie.',
      linked: 'Konta są połączone', portalAccount: 'Konto w portalu:', linkedHelp: 'Historia oglądania i ulubione pojawią się w portalu w ciągu kilku minut. Rozłączyć konta możesz w portalu. Tę stronę możesz zamknąć.',
      expired: 'Kod wygasł albo został zastąpiony nowym.', again: 'Pokaż nowy kod',
      e_too_many_codes: 'Za dużo kodów w krótkim czasie. Spróbuj ponownie za godzinę.', e_already_linked: 'To konto jest już połączone.', e_quick: 'Szybkie połączenie nie zostało potwierdzone. Spróbuj jeszcze raz.'
    },
    en: {
      title: 'Link your account to the portal', unavailable: 'Account linking is not available on this server right now. Try again later or ask the administrator.',
      loginHelp: 'First confirm which Jellyfin account is yours.', signInBack: 'A new tab will open. Come back here after you sign in.', or: 'or',
      quick: 'Use Quick Connect', quickHelp: 'For people signed in to a Jellyfin app on a phone or another device.',
      quickEnter: 'In a Jellyfin app where you are already signed in, open your account settings, choose “Quick Connect” and enter:', quickWait: 'Waiting for confirmation. Keep this page open.', cancel: 'Cancel',
      intro: 'Link your Jellyfin account and the portal will show what you are watching, what you have finished and what you like. It will also be able to change your favorites in Jellyfin, and nothing else.', account: 'Jellyfin account:', make: 'Show the code', other: 'This is not my account',
      whatTitle: 'What will the portal see and do?', what: 'The portal will see which movies and episodes you have watched, when, where you stopped, and your favorite movies and series. It can change your favorites in Jellyfin and nothing else. The portal does not get your password, your Jellyfin account name or device names. You can unlink in the portal at any time.',
      codeHelp: 'Enter this code in the portal, on your account page:', copy: 'Copy the code', copied: 'Copied', portal: 'Open the portal', codeWait: 'The code works for 10 minutes and only once. After you enter it, the confirmation appears here.',
      linked: 'The accounts are linked', portalAccount: 'Portal account:', linkedHelp: 'Your watch history and favorites will appear in the portal within a few minutes. You can unlink the accounts in the portal. You can close this page.',
      expired: 'The code has expired or was replaced by a new one.', again: 'Show a new code',
      e_too_many_codes: 'Too many codes in a short time. Try again in an hour.', e_already_linked: 'This account is already linked.', e_quick: 'Quick Connect was not confirmed. Try again.'
    }
  };
  var F = window.Filmodex, $ = F.$, call = F.call, show = F.show, problem = F.problem, session = F.session, page = F.page;

  // Losowy identyfikator tej jednej strony. Po tym początku plugin poznaje i zamyka porzuconą sesję.
  F.setDevice('filmodex-polacz-' + Array.from(crypto.getRandomValues(new Uint8Array(12)), function (b) { return ('0' + b.toString(16)).slice(-2); }).join(''));
  var timer = null, ticket = null, attempt = 0, refused = null;

  function names(value) { document.querySelectorAll('.name').forEach(function (e) { e.textContent = value; }); }

  /** Zamyka tymczasową sesję. Wolno wołać wiele razy. */
  function close(keepalive) {
    if (!session.temporary) { return Promise.resolve(); }
    var done = call('POST', '/Sessions/Logout', null, keepalive).catch(function () { });
    session.token = null; session.temporary = false;
    return done;
  }

  function stop() { clearTimeout(timer); timer = null; attempt++; }

  function login(message) {
    stop();
    return close().then(function () {
      session.token = null;
      show('login', message);
      return call('GET', '/QuickConnect/Enabled');
    }).then(function (on) { $('quickPart').hidden = on !== true; }, function () { $('quickPart').hidden = true; });
  }

  function start() {
    stop();
    return F.savedSession().then(function (saved) {
      if (!saved) { return login(); }
      session.token = saved.token; session.temporary = false;
      return own().then(function (state) { if (state) { show('ready'); } }, function (e) {
        if (e.status === 401 || e.status === 403) { return login(); }
        throw e;
      });
    }).catch(function (e) { show('failed', problem(e)); });
  }

  /** Pobiera stan własnego konta. Zwraca fałsz, gdy nie ma już nic do zrobienia. */
  function own() {
    return call('GET', '/Filmodex/polacz/stan').then(function (state) {
      names(state.UserName);
      if (/^https?:\/\//i.test(state.PortalUrl || '')) { $('portal').href = state.PortalUrl; $('portal').hidden = false; } else { $('portal').hidden = true; }
      if (!state.Available) { show('unavailable'); return false; }
      if (state.Linked) { $('portalAccount').hidden = true; show('linked'); return false; }
      return true;
    });
  }

  function makeCode() {
    $('make').disabled = true;
    return call('POST', '/Filmodex/polacz/kod').then(function (r) {
      ticket = r.Ticket;
      $('code').textContent = r.Code;
      show('code');
      stop();
      timer = setTimeout(check, 3000);
    }).finally(function () { $('make').disabled = false; });
  }

  function check() {
    clearTimeout(timer); timer = null;
    var now = attempt;
    call('POST', '/Filmodex/polacz/sprawdz', { Ticket: ticket }).then(function (r) {
      if (now !== attempt || page.view !== 'code') { return; }
      if (r.State === 'active') {
        $('accountName').textContent = r.AccountName || '';
        $('portalAccount').hidden = !r.AccountName;
        return show('linked');
      }
      if (r.State === 'expired') { return show('expired'); }
      timer = setTimeout(check, 3000);
    }, function () { if (now === attempt && page.view === 'code') { timer = setTimeout(check, 3000); } });
  }

  function quick() {
    stop();
    session.token = null; session.temporary = false;
    var now = attempt;
    call('POST', '/QuickConnect/Initiate').then(function (q) {
      if (now !== attempt) { return; }
      $('quickCode').textContent = q.Code;
      show('quick');
      (function wait() {
        call('GET', '/QuickConnect/Connect?secret=' + encodeURIComponent(q.Secret)).then(function (s) {
          if (now !== attempt) { return; }
          if (!s.Authenticated) { timer = setTimeout(wait, 2000); return; }
          return call('POST', '/Users/AuthenticateWithQuickConnect', { Secret: q.Secret }).then(function (r) {
            session.token = r.AccessToken; session.temporary = true;
            if (now !== attempt) { return close(); }
            // Sesja żyje tylko do wydania kodu.
            return own().then(function (state) { return state && makeCode(); }).then(function () { return close(); }, function (e) { return close().then(function () { throw e; }); });
          });
        }).catch(function (e) { if (now === attempt ) { login(e && e.code ? problem(e) : e && e.status ? 'e_quick' : 'e_network'); } });
      })();
    }).catch(function (e) { login(problem(e)); });
  }

  $('quick').addEventListener('click', quick);
  $('quickCancel').addEventListener('click', function () { login(); });
  $('other').addEventListener('click', function () { refused = session.token; login(); });
  $('again').addEventListener('click', start);
  $('make').addEventListener('click', function () {
    makeCode().catch(function (e) { if (e.status === 401 || e.status === 403) { login(); } else { show('ready', problem(e)); } });
  });
  if (navigator.clipboard) {
    $('copy').hidden = false;
    $('copy').addEventListener('click', function () {
      navigator.clipboard.writeText($('code').textContent).then(function () {
        $('copy').textContent = F.text('copied');
        setTimeout(function () { $('copy').textContent = F.text('copy'); }, 2000);
      }, function () { });
    });
  }
  addEventListener('pagehide', function () { close(true); });

  F.start(T, start, function () {
    if (page.view === 'login') { F.savedSession().then(function (saved) { if (saved && saved.token !== refused && page.view === 'login') { start(); } }, function () { }); }
    if (page.view === 'code' && timer) { check(); }
  });
})();
