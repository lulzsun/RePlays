// Which device the user last acted with, so the focus ring can be shown only when it is doing
// some work. Gamepad.js clears the flag too, since a pad reports through neither of these.
document.addEventListener('pointerdown', function () {
  document.documentElement.classList.add('using-pointer');
}, true);

document.addEventListener('keydown', function () {
  document.documentElement.classList.remove('using-pointer');
}, true);

window.addEventListener('load', async function () {
  // English is what every other language falls back on, so it is always there; the language the
  // user picked is fetched once the server says which it is (see applyPreferences)
  const response = await fetch('/static/locales/en.json');

  i18next.init({
    lng: "en",
    fallbackLng: "en",
    debug: true,
    // a text that is not a key (a game's name, a modal's title) is shown as it is, colons included
    nsSeparator: false,
    resources: { en: { translation: await response.json() } }
  }, function (err, t) {
    if (err) return console.error(err, t);

    window.$t = t;
    window.$sn = SpatialNavigation;

    // Initialize
    $sn.init();

    // Define navigable elements (anchors and elements with "focusable" class).
    $sn.add('sidebar', {
      id: 'sidebar',
      selector: '#sidebar .focusable'
    });

    document.addEventListener('sn:focused', function (e) {
      e.target.scrollIntoView({
        behavior: 'smooth',
        block: 'center',
        inline: 'center'
      });
    });

    $sn.set({
      navigableFilter: function (elem) {
        // An open menu floats over the rest of the page, and spatial navigation only compares
        // geometry, so a control painted underneath it can be the nearest candidate. While a
        // dropdown is open its own entries are the only thing to move between.
        const openDropdown = document.querySelector('details.dropdown[open]');
        if (openDropdown !== null && !openDropdown.contains(elem)) return false;

        // A closed daisyUI dropdown keeps its menu in the layout (visibility: hidden), which the
        // size check in isNavigable() does not catch, so filter those items out explicitly.
        if (typeof elem.checkVisibility !== 'function') return true;
        return elem.checkVisibility({ visibilityProperty: true });
      }
    });

    // Nothing native dismisses an open <details>, so give the keyboard the usual way out; the
    // summary keeps focus, which is where the user was before opening it.
    document.addEventListener('keydown', function (e) {
      if (e.key !== 'Escape') return;
      const openDropdown = document.querySelector('details.dropdown[open]');
      if (openDropdown === null) return;

      openDropdown.open = false;
      openDropdown.querySelector('summary').focus();
      e.stopPropagation();
    });

    // Make the *currently existing* navigable elements focusable.
    $sn.makeFocusable();

    Gamepad.init();

    initialize();
  });
});

// What the general settings decide about the whole interface. The server calls this with the
// saved values when the interface loads, and again whenever they are changed.
async function applyPreferences(theme, language) {
  // without a theme of its own daisyUI follows the system's
  if (theme === 'light' || theme === 'dark') document.documentElement.setAttribute('data-theme', theme);
  else document.documentElement.removeAttribute('data-theme');

  if (language === i18next.language) return;
  if (!i18next.hasResourceBundle(language, 'translation')) {
    const response = await fetch(`/static/locales/${language}.json`);
    i18next.addResourceBundle(language, 'translation', await response.json());
  }
  await i18next.changeLanguage(language);
  // what is on screen was translated as it was swapped in, so it is asked to do that again
  document.querySelectorAll('[hx-ext~="i18n"]').forEach(element => htmx.trigger(element, 'i18n'));
}

// Ticks or unticks every video of a page when told which, and counts the ticked ones either way.
function selectVideos(type, checked) {
  const videos = [...document.querySelectorAll(`#${type}List input[name=video]`)];
  if (checked !== undefined) videos.forEach(video => video.checked = checked);
  document.getElementById(`${type}-selected`).textContent = videos.filter(video => video.checked).length;
}

// Settings tabs with conditional sections are re-rendered by the server after a save, so that
// the markup always matches the model. Only the generic 'PUT /settings' needs this; the dedicated
// settings routes already respond with the re-rendered tab.
function shouldRefreshSettingsTab(event) {
  const config = event.detail && event.detail.requestConfig;
  if (config === undefined || event.detail.successful !== true) return false;
  return config.verb === 'put' && config.path === '/settings';
}

// The daisyUI menu is only the desktop face of a Dropdown's <select>: picking an entry writes the value
// through and lets the select raise the request, so both faces go down the same htmx path.
function dropdownItemPicked(item) {
  const dropdown = item.closest('.dropdown');
  const select = dropdown.querySelector('select');

  select.value = item.value;
  dropdownLabelPicked(select.nextElementSibling, item);
  htmx.trigger(select, 'change');

  // collapsing the <details> hides the item that was focused, so hand focus back to the button
  dropdown.open = false;
  dropdown.querySelector('summary').focus();
}

// The label of a Dropdown shows the entry that was picked. It takes the entry's key along with
// its text, as a label is translated from its key again whenever the language changes; an entry
// without one is shown as it is, which is also what translating its text comes to.
function dropdownLabelPicked(label, entry) {
  label.innerText = entry.textContent;
  label.setAttribute('hx-t', entry.getAttribute('hx-t') ?? entry.textContent);
}

const handlePopState = function (e) {
  let url = window.location.pathname;
  // the entry the interface was loaded on has no state, only its address
  if (e !== undefined && e.state) url = e.state;
  switch (url) {
    case "/clips":
      showClips(false);
      break;
    case "/sessions":
    default:
      if (url.startsWith("/player/")) {
        playPauseVideo(decodeURIComponent(url.replace('/player/', '')));
      } else {
        showSessions(false);
      }
      break;
  }
}

window.addEventListener('popstate', handlePopState);

function showSessions(e) {
  if (document.getElementById('sessions-nav').checked) {
    return;
  }
  document.getElementById('sessions-nav').checked = true;
  document.getElementById('sidebar').classList.toggle('-translate-x-full');
  playPauseVideo();
  if (e === undefined || e !== false) window.history.pushState('/sessions', '/sessions', '/sessions');
}

function showClips(e) {
  if (document.getElementById('clips-nav').checked) {
    return;
  }
  document.getElementById('clips-nav').checked = true;
  document.getElementById('sidebar').classList.toggle('-translate-x-full');
  playPauseVideo();
  if (e === undefined || e !== false) window.history.pushState('/clips', '/clips', '/clips');
}

function showSettings() {
  document.getElementById('settings-nav').checked = true;
  document.getElementById('settings-dialog').classList.remove('hidden');
  $sn.focus('settingsPage');
}

function initialize() {
  const newDiv = document.createElement('div');

  newDiv.setAttribute('hx-get', '/initialize');
  if (window.location.pathname === '/')
    newDiv.setAttribute('hx-replace-url', '/sessions');
  newDiv.setAttribute('hx-trigger', 'load');

  document.body.appendChild(newDiv);
  htmx.process(newDiv);

  // only the app's own window listens for this; a browser on the same address has no webview
  if (window.chrome !== undefined && window.chrome.webview !== undefined) {
    window.chrome.webview.postMessage("Initialize");
  }
}
