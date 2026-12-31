// Which device the user last acted with: 'pointer', 'keys' or 'pad'. The interface follows it back
// and forth: without a cursor the stylesheet shows the focus ring and the controls footer (see
// extras.css), and a dropdown opens as a sheet instead of a menu. Gamepad.js reports the pad.
function setInputMode(mode) {
  if (document.documentElement.dataset.input !== mode) document.documentElement.dataset.input = mode;
}

// Whether a video card has the focus, for the footer to offer the card's own buttons. The
// stylesheet could tell with :has(:focus), at the price described at the top of extras.css.
for (const type of ['focusin', 'focusout']) {
  document.addEventListener(type, function (e) {
    document.documentElement.toggleAttribute('data-on-video', type === 'focusin' && e.target.closest('.video-card') !== null);
  });
}

setInputMode('pointer');

document.addEventListener('pointerdown', () => setInputMode('pointer'), true);

document.addEventListener('pointermove', function (e) {
  // a page that scrolls or changes under a resting cursor raises this too, without any movement
  if (e.movementX !== 0 || e.movementY !== 0) setInputMode('pointer');
}, true);

document.addEventListener('keydown', function (e) {
  // the photo viewer has these keys to itself while it is up
  const photoKey = { ArrowLeft: 'left', ArrowRight: 'right', ArrowUp: 'up', ArrowDown: 'down', PageUp: 'previous', PageDown: 'next', '+': 'zoomIn', '=': 'zoomIn', '-': 'zoomOut', '0': 'reset', o: 'show', O: 'show', Delete: 'delete' }[e.key];
  if (photoKey !== undefined && !e.ctrlKey && !e.altKey && !e.metaKey && photoControl(photoKey)) {
    if (e.isTrusted && (e.key.startsWith('Arrow') || e.key.startsWith('Page'))) setInputMode('keys');
    e.preventDefault();
    e.stopPropagation();
    return;
  }

  const navigating = ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Tab', 'Enter', 'Escape'].includes(e.key);
  // In the player the arrows seek and set the volume (see playerControl in video_editor.js) and
  // Escape closes it: shortcuts like its other keys, which someone with a mouse in hand uses as
  // well. Enter is not one, as it opens the options, which are then gone through by the arrows.
  const focused = document.activeElement;
  const shortcut = (e.key.startsWith('Arrow') || e.key === 'Escape') && document.getElementById('player-nav')?.checked
    && (focused === null || focused === document.body || focused.closest('#playerElement') !== null)
    && document.querySelector('dialog[open], #settings-nav:checked, #playerElement details[open]') === null;
  // typing is done on the keyboard whatever the user gets around with
  if (navigating && !shortcut && e.isTrusted) setInputMode('keys');

  if (e.key === 'Escape') {
    if (goBack()) e.preventDefault();
  }
  // the keys of a video card, which do nothing anywhere else
  else if (!e.ctrlKey && !e.altKey && !e.metaKey && videoAction({ s: 'select', f: 'filter', o: 'options' }[e.key.toLowerCase()], 'keys')) {
    e.preventDefault();
  }
  // OK is Enter wherever the focus is, and the browser only gives a checkbox the space bar
  else if (e.key === 'Enter' && e.target.matches('input[type=checkbox]')) {
    e.target.click();
    e.preventDefault();
  }
  // in a field these move the caret (or a slider's thumb) rather than the focus
  else if ((e.key === 'ArrowLeft' || e.key === 'ArrowRight') && e.target.matches('input:not([type=checkbox]), textarea')) {
    e.stopPropagation();
  }
}, true);

// Back (Escape, or B on a pad) leaves whatever is innermost. Says whether there was anything to leave.
function goBack() {
  const dialog = [...document.querySelectorAll('dialog[open]')].pop();
  const dropdown = document.querySelector('details.dropdown[open]');

  if (dialog !== undefined) dialog.close();
  else if (dropdown !== null) {
    // the summary gets the focus, which is where the user was before opening it
    dropdown.open = false;
    dropdown.querySelector('summary').focus();
  }
  else if (document.getElementById('settings-nav').checked) hideSettings();
  else if (document.getElementById('player-nav').checked) window.history.back();
  else if (document.getElementById('viewer-nav').checked) photoControl('close');
  else {
    // on the page of videos that is showing, it lets go of the ones that are ticked
    const type = ['sessions', 'clips', 'photos'].find(type => document.getElementById(type + '-nav').checked);
    if (document.querySelector(`#${type}List input[name=video]:checked`) === null) return false;
    selectVideos(type, false);
  }
  return true;
}

// A row of a modal that was replaced or removed took the focus with it. Without a cursor it goes
// to the row given, or to the one that was next to the removed one, or to the modal's last button.
let modalRowNext = null;
function focusModalRow(row) {
  const next = row ?? modalRowNext;
  modalRowNext = null;
  // once the swap is done with: the old row still has the focus while its script runs
  setTimeout(() => {
    const dialog = [...document.querySelectorAll('dialog[open]')].pop();
    const lost = document.activeElement === document.body || document.activeElement === dialog;
    if (document.documentElement.dataset.input === 'pointer' || !lost) return;
    $sn.makeFocusable();
    const target = (next?.isConnected ? next.querySelector('.focusable') : null) ?? [...(dialog?.querySelectorAll('.focusable') ?? [])].pop();
    target?.focus();
  }, 50);
}

// Without a cursor a video card is a single stop, as in a console's album, and what its tick and
// its menu do is on buttons instead: S, F and O on the keyboard, X, Y and + on a pad. Says whether
// a card had the focus for the button to act on.
function videoAction(action, mode) {
  const card = document.activeElement.closest('.video-card');
  if (action === undefined || card === null) return false;

  const type = card.parentElement.id.replace('List', '');
  const video = card.querySelector('input[name=video]');
  // before anything opens, so that it opens as a sheet
  setInputMode(mode);

  if (action === 'select') video.click();
  else if (action === 'filter') document.getElementById(type + '-game-summary').click();
  else if (action === 'options') {
    const sheet = document.getElementById(type + '-options');
    sheet.querySelector('input').value = video.value;
    sheet.querySelector('h3').textContent = video.value;
    // the card the sheet is about, for its delete to show as busy
    document.querySelectorAll('.video-card[data-options]').forEach(other => delete other.dataset.options);
    card.dataset.options = '';
    sheet.showModal();
    sheet.querySelector('button').focus();
  }
  return true;
}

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

    // The bar across the top is one section, so that a move along it goes by where things are:
    // the filters of the page that is up, the stop of a recording, the bell, the refresh.
    $sn.add('topBar', {
      id: 'topBar',
      selector: '#top-bar .focusable',
      enterTo: 'last-focused'
    });

    $sn.add('modals', {
      id: 'modals',
      selector: '#modal-container .focusable',
      restrict: 'self-only'
    });

    // A click focuses as well, and what the cursor is on is in view already: the list would
    // slide from under it between the press and the release.
    document.addEventListener('sn:focused', function (e) {
      if (document.documentElement.dataset.input === 'pointer') return;
      e.target.scrollIntoView({
        behavior: 'smooth',
        block: 'center',
        inline: 'center'
      });
    });

    $sn.set({ navigableFilter: isNavigable });

    // The settings and a modal's fields are a list of rows, but the controls at the end of the
    // rows do not line up as one: a field or a slider is not straight below a button, and going
    // by geometry alone steps over it. So up and down take such rows in the order they are in.
    // Not a form whose rows do line up (data-grid), where up and down keep to their column.
    document.addEventListener('sn:willmove', function (e) {
      const list = e.target.closest('#settings-form [role=tabpanel], #modal-container form:not([data-grid])');
      if (list === null || (e.detail.direction !== 'up' && e.detail.direction !== 'down')) return;

      const rows = [...list.querySelectorAll('.focusable')].filter(isNavigable);
      const next = rows[rows.indexOf(e.target) + (e.detail.direction === 'down' ? 1 : -1)];
      // off either end it is geometry again that says where to
      if (next === undefined) return;

      e.preventDefault();
      next.focus();
    });

    // Make the *currently existing* navigable elements focusable.
    $sn.makeFocusable();

    Gamepad.init();

    initialize();
  });
});

// What is open decides what can be moved to, and finding that out means searching the whole page.
// A move asks about every candidate, a thousand of them on a full page of videos, so the answer is
// kept for the rest of the move, which is over by the time the microtask runs.
let navigationScope = null;

// What can be moved to without a cursor, on top of spatial navigation's own checks.
function isNavigable(elem) {
  if (navigationScope === null) {
    navigationScope = {
      dialog: [...document.querySelectorAll('dialog[open]')].pop(),
      dropdown: document.querySelector('details.dropdown[open]'),
      pointer: document.documentElement.dataset.input === 'pointer'
    };
    queueMicrotask(() => navigationScope = null);
  }

  // what a setting has switched off is in sight, but not for use
  if (elem.closest('[inert]') !== null) return false;

  // A modal is all there is to move around in while it is up: the topmost one, when one has
  // opened another.
  if (navigationScope.dialog !== undefined && !navigationScope.dialog.contains(elem)) return false;

  // An open menu floats over the rest of the page, and spatial navigation only compares
  // geometry, so a control painted underneath it can be the nearest candidate. While a
  // dropdown is open its own entries are the only thing to move between.
  // The bell's entries are the notifications, which hang beside it rather than inside it.
  if (navigationScope.dropdown !== null) {
    return navigationScope.dropdown.contains(elem)
      || (navigationScope.dropdown.id === 'toast-menu' && elem.closest('#toast-list') !== null);
  }

  // a video card is one stop without a cursor; see videoAction for its tick and its menu
  if (!navigationScope.pointer && elem.matches('.video-card > input, .video-card summary')) return false;

  // A closed daisyUI dropdown keeps its menu in the layout, which the library's size check does
  // not catch. Most candidates are such entries, so they are ruled out before the costlier check.
  if (elem.closest('details:not([open]) > :not(summary)') !== null) return false;
  if (typeof elem.checkVisibility !== 'function') return true;
  return elem.checkVisibility({ visibilityProperty: true });
}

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

// A Dropdown opens as its sheet rather than its menu, on the entry that is in use, without a cursor
// and in a window narrower than Tailwind's lg, which is the same line the layout changes at.
function dropdownOpened(event, summary) {
  if (document.documentElement.dataset.input === 'pointer' && matchMedia('(min-width: 1024px)').matches) return;

  const sheet = summary.closest('details').nextElementSibling;
  event.preventDefault();
  sheet.showModal();
  sheet.querySelector('[aria-checked=true]')?.focus();
}

// The menu and the sheet are only faces of a Dropdown's <select>: picking an entry in either writes
// the value through and lets the select raise the request, so every face goes down the same htmx path.
function dropdownItemPicked(item) {
  const sheet = item.closest('dialog');
  const dropdown = sheet !== null ? sheet.previousElementSibling : item.closest('.dropdown');
  const select = dropdown.querySelector('select');

  select.value = item.value;
  dropdownLabelPicked(select.nextElementSibling, item);
  // the sheet ticks the entry in use, also when nothing renders the dropdown again
  for (const entry of dropdown.nextElementSibling.querySelectorAll('button')) entry.ariaChecked = entry.value === item.value;
  htmx.trigger(select, 'change');

  // a dialog hands the focus back by itself; collapsing the <details> hides the item that had it
  if (sheet !== null) return sheet.close();
  dropdown.open = false;
  dropdown.querySelector('summary').focus();
}

// The field the stepper sheet is up for, what it held when the sheet opened, and which way and
// for how long a direction has been held.
const stepper = { input: null, initial: '', last: 0, streak: 0, sign: 0 };

// OK on a number field or a slider of the settings, from a pad, which cannot type and whose
// directions move the focus: the sheet steps its value instead. Says whether there was such a
// field to open it for.
function stepperOpened(input) {
  const sheet = document.getElementById('stepper');
  if (sheet === null || !(input instanceof HTMLInputElement) || (input.type !== 'number' && input.type !== 'range')) return false;
  if (input.closest('#settings-dialog') === null) return false;

  stepper.input = input;
  stepper.initial = input.value;
  sheet.querySelector('h3').textContent = (input.closest('.label') ?? input.parentElement).querySelector('.label-text')?.textContent ?? '';
  // a field has its unit beside it; a slider, which has its value there, names it
  sheet.querySelector('output + span').textContent = input.dataset.unit ?? input.nextElementSibling?.textContent ?? '';
  stepperShown();
  sheet.returnValue = '';
  sheet.showModal();
  sheet.querySelector('button').focus();
  return true;
}

// an empty field shows what it stands for, which is its placeholder (no limit)
function stepperShown() {
  const sheet = document.getElementById('stepper');
  const empty = stepper.input.value === '';
  sheet.querySelector('output').textContent = empty ? stepper.input.placeholder : stepper.input.value;
  sheet.querySelector('output + span').hidden = empty;
}

// Steps the field within its limits. Below its minimum a field that may be empty becomes so.
function stepperStep(delta) {
  const input = stepper.input;
  const min = input.min === '' ? -Infinity : Number(input.min);
  const max = input.max === '' ? Infinity : Number(input.max);
  let value;

  if (input.value === '') {
    if (delta < 0) return;
    value = Number.isFinite(min) ? min : 0;
  }
  // a held direction goes by tens, from one round number to the next
  else if (Math.abs(delta) > 1) value = delta > 0 ? Math.floor(Number(input.value) / delta + 1) * delta : Math.ceil(Number(input.value) / -delta - 1) * -delta;
  else value = Number(input.value) + delta;

  if (value < min) value = input.placeholder !== '' ? '' : min;
  input.value = value === '' ? '' : Math.min(value, max);
  // a slider shows its value beside itself, which follows it by this
  input.dispatchEvent(new Event('input', { bubbles: true }));
  stepperShown();
}

// The directions step the field while the sheet is up, up and right for more, and faster once
// held. Says whether it took the direction.
function stepperControl(direction) {
  const sign = { up: 1, right: 1, down: -1, left: -1 }[direction];
  if (document.getElementById('stepper')?.open !== true || sign === undefined) return false;

  // a stick reports every poll, which is twice as often as a held button repeats
  const now = performance.now();
  if (now - stepper.last < 90) return true;
  stepper.streak = now - stepper.last < 250 && sign === stepper.sign ? stepper.streak + 1 : 0;
  stepper.last = now;
  stepper.sign = sign;
  stepperStep(sign * (stepper.streak >= 15 ? 10 : 1));
  return true;
}

// OK saves the field on change like one that was typed in, once for all the steps. Anything else
// that closes the sheet is Back, which puts the field back as it was.
function stepperClosed() {
  const input = stepper.input;
  stepper.input = null;
  if (input === null || !input.isConnected || input.value === stepper.initial) return;

  if (document.getElementById('stepper').returnValue === 'ok') return htmx.trigger(input, 'change');
  input.value = stepper.initial;
  input.dispatchEvent(new Event('input', { bubbles: true }));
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
  if (e !== undefined && typeof e.state === 'string') url = e.state;
  switch (url) {
    case "/clips":
      showClips(false);
      break;
    case "/photos":
      showPhotos(false);
      break;
    case "/sessions":
    default:
      if (url.startsWith("/player/")) {
        playPauseVideo(decodeURIComponent(url.replace('/player/', '')), false);
      } else {
        showSessions(false);
      }
      break;
  }
}

window.addEventListener('popstate', handlePopState);

function showSessions(e) {
  // in a narrow window the settings are one of the strip's pages, which its other buttons leave
  document.getElementById('settings-nav').checked = false;
  if (document.getElementById('sessions-nav').checked) {
    return;
  }
  document.getElementById('sessions-nav').checked = true;
  playPauseVideo();
  if (e === undefined || e !== false) window.history.pushState('/sessions', '/sessions', '/sessions');
}

function showClips(e) {
  document.getElementById('settings-nav').checked = false;
  if (document.getElementById('clips-nav').checked) {
    return;
  }
  document.getElementById('clips-nav').checked = true;
  playPauseVideo();
  if (e === undefined || e !== false) window.history.pushState('/clips', '/clips', '/clips');
}

function showPhotos(e) {
  document.getElementById('settings-nav').checked = false;
  if (document.getElementById('photos-nav').checked) {
    return;
  }
  document.getElementById('photos-nav').checked = true;
  playPauseVideo();
  if (e === undefined || e !== false) window.history.pushState('/photos', '/photos', '/photos');
}

// The photo viewer (see #viewer-page in App.razor): how far the picture is zoomed in, and how far
// it is moved off the middle, in pixels.
const photoView = { scale: 1, x: 0, y: 0, path: '' };

// The pictures of the photos page, in its order: what the viewer steps through.
function photoCards() {
  return [...document.querySelectorAll('#photosList .video-card')].map(card => ({
    path: card.querySelector('input[name=video]').value,
    src: card.querySelector(':scope > button').dataset.src,
    button: card.querySelector(':scope > button')
  }));
}

function applyPhotoView() {
  const stage = document.getElementById('photoStageElement'), image = stage.querySelector('img');
  // no further than its edges: a picture smaller than the window stays in the middle
  const reach = (size, room) => Math.max(0, (size * photoView.scale - room) / 2);
  const reachX = reach(image.offsetWidth, stage.clientWidth), reachY = reach(image.offsetHeight, stage.clientHeight);
  photoView.x = Math.max(-reachX, Math.min(reachX, photoView.x));
  photoView.y = Math.max(-reachY, Math.min(reachY, photoView.y));
  image.style.transform = `translate(${photoView.x}px, ${photoView.y}px) scale(${photoView.scale})`;
  document.getElementById('photoZoomElement').textContent = Math.round(photoView.scale * 100) + '%';
}

// Zooms by a factor, keeping in place the point that is (x, y) from the middle of the picture's room.
function zoomPhoto(factor, x = 0, y = 0) {
  const scale = Math.max(1, Math.min(8, photoView.scale * factor));
  photoView.x = x - (x - photoView.x) * scale / photoView.scale;
  photoView.y = y - (y - photoView.y) * scale / photoView.scale;
  photoView.scale = scale;
  applyPhotoView();
}

// Opens a picture of the photos page in the viewer, which takes the page's place.
function showPhoto(src) {
  const photos = photoCards(), index = photos.findIndex(photo => photo.src === src);
  if (index === -1) return;
  photoView.path = photos[index].path;
  document.querySelector('#photoStageElement img').src = src;
  document.getElementById('photoCountElement').textContent = `${index + 1} / ${photos.length}`;
  document.getElementById('photoNameElement').textContent = photoView.path;
  Object.assign(photoView, { scale: 1, x: 0, y: 0 });
  applyPhotoView();
  document.getElementById('viewer-nav').checked = true;
  // the card that opened it is out of sight now, and would have the next key to itself
  document.activeElement?.blur();
}

// What the viewer's bar, the keys and a pad do in it. Says whether the viewer was the one to ask,
// whatever was asked of it, like playerControl: it is not while a modal or the settings are up.
// A direction moves a picture that is zoomed in, and goes on to the one beside it otherwise.
function photoControl(action) {
  if (!document.getElementById('viewer-nav')?.checked || document.querySelector('dialog[open], #settings-nav:checked') !== null) return false;
  if (photoView.scale === 1 && (action === 'left' || action === 'right')) action = action === 'left' ? 'previous' : 'next';

  const photos = photoCards(), index = photos.findIndex(photo => photo.path === photoView.path);
  const close = () => {
    document.getElementById('photos-nav').checked = true;
    // back on the card it was opened from, or the one that it was left on
    if (document.documentElement.dataset.input !== 'pointer') (photoCards()[Math.max(index, 0)]?.button ?? document.querySelector('#sidebar [data-page=photos]')).focus();
  };

  switch (action) {
    case 'previous':
    case 'next': {
      const photo = photos[index + (action === 'next' ? 1 : -1)];
      if (photo !== undefined) showPhoto(photo.src);
      break;
    }
    case 'zoomIn':
      zoomPhoto(1.5);
      break;
    case 'zoomOut':
      zoomPhoto(1 / 1.5);
      break;
    case 'reset':
      zoomPhoto(0);
      break;
    case 'left':
    case 'right':
    case 'up':
    case 'down':
      // the picture goes the other way: the window is what moves over it
      photoView.x += { left: 100, right: -100 }[action] ?? 0;
      photoView.y += { up: 100, down: -100 }[action] ?? 0;
      applyPhotoView();
      break;
    case 'show':
      htmx.ajax('POST', '/videos/show', { target: document.body, values: { video: photoView.path }, swap: 'none' });
      break;
    case 'delete':
      // the answer is the list without it, after which the viewer moves on to the picture
      // that took its place, or shuts with the last one gone
      htmx.ajax('POST', '/videos/delete', { target: document.body, values: { video: photoView.path }, swap: 'none' }).then(() => {
        const left = photoCards(), next = left[Math.min(index, left.length - 1)];
        if (next !== undefined) showPhoto(next.src);
        else close();
      });
      break;
    case 'close':
      close();
      break;
  }
  return true;
}

// The mouse in the viewer: the wheel zooms on where it points, a drag moves the picture, and a
// double click zooms in or back out.
{
  const onStage = e => e.target instanceof Element ? e.target.closest('#photoStageElement') : null;
  const fromMiddle = (stage, e) => {
    const box = stage.getBoundingClientRect();
    return [e.clientX - box.left - box.width / 2, e.clientY - box.top - box.height / 2];
  };

  document.addEventListener('wheel', function (e) {
    const stage = onStage(e);
    if (stage === null) return;
    e.preventDefault();
    zoomPhoto(e.deltaY < 0 ? 1.25 : 1 / 1.25, ...fromMiddle(stage, e));
  }, { passive: false });

  let drag = null;
  document.addEventListener('pointerdown', function (e) {
    if (onStage(e) === null || e.target.tagName !== 'IMG' || e.button !== 0) return;
    drag = { x: e.clientX - photoView.x, y: e.clientY - photoView.y };
    e.target.setPointerCapture(e.pointerId);
  });
  document.addEventListener('pointermove', function (e) {
    if (drag === null) return;
    photoView.x = e.clientX - drag.x;
    photoView.y = e.clientY - drag.y;
    applyPhotoView();
  });
  for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => drag = null);

  document.addEventListener('dblclick', function (e) {
    const stage = onStage(e);
    if (stage === null) return;
    if (photoView.scale > 1) zoomPhoto(0);
    else zoomPhoto(2.5, ...fromMiddle(stage, e));
  });
}

function showSettings() {
  document.getElementById('settings-nav').checked = true;
  document.getElementById('settings-dialog').classList.remove('hidden');
  $sn.focus('settingsPage');
}

function hideSettings() {
  document.getElementById('settings-nav').checked = false;
  // the focus was on something that is out of sight now
  $sn.focus('sidebar');
}

function initialize() {
  const newDiv = document.createElement('div');

  newDiv.setAttribute('hx-get', '/initialize');
  newDiv.setAttribute('hx-trigger', 'load');
  // The address is set by hand, like the ones of the other pages. An entry that htmx puts in the
  // history is one it restores from a snapshot of the page when the user comes back to it, which
  // leaves every script holding elements that are no longer there.
  if (window.location.pathname === '/') window.history.replaceState('/sessions', '', '/sessions');

  document.body.appendChild(newDiv);
  htmx.process(newDiv);

  // only the app's own window listens for this; a browser on the same address has no webview
  if (window.chrome !== undefined && window.chrome.webview !== undefined) {
    window.chrome.webview.postMessage("Initialize");
  }
}
