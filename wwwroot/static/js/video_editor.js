const playerElement = document.getElementById('playerElement');
const videoElement = playerElement.querySelector('video');
const timelineElement = document.getElementById('timelineElement');
const seekWindowElement = document.getElementById('seekWindowElement');
const seekBarElement = document.getElementById('seekBarElement');
const contextMenuElement = document.getElementById('contextMenuElement');
const audioLanesElement = document.getElementById('audioLanesElement');

const ZOOMS = [
  100, 110, 125, 150, 175, 200, 250, 300, 400, 500, 1000, 2000, 3000, 4000, 5000, 7500, 10000,
];

let videoPath = '';        // the video being played, as its path inside the plays folder
let currentZoom = 0;
let drag = null;           // what the mouse has hold of on the timeline: the seek bar or a clip
let contextTarget = null;  // the clip or bookmark that the context menu was opened on
let opener = null;         // the card the video was opened from, which gets the focus back
let audioMix = null;       // the audio tracks playing apart, while sections change their levels
const unlockedBookmarks = new Set();  // the times of the bookmarks that can be dragged

// Opens a video in the player, or leaves the player when there is none to open. It gets its own
// entry in the history, so that Back returns to the page it was opened from, unless the history
// is what opened it.
const playPauseVideo = function (src, push = true) {
  if (videoPath !== '') cleanUp();
  if (src === undefined) return;

  // the address may name the server that the videos come from
  const address = src.match(/^(.*:\/\/[^\/]+)\/+(.*)/);
  videoPath = (address ? address[2] : src).replace(/^\/+/, '');
  const encodedPath = videoPath.split('/').map(encodeURIComponent).join('/');
  if (push) window.history.pushState('/player/' + encodedPath, '', '/player/' + encodedPath);
  videoElement.src = (address ? address[1] : '') + '/' + encodedPath;

  init();
  document.getElementById('player-nav').checked = true;
}

const init = function () {
  // whatever opened the video is out of sight now, and must not keep the keyboard
  opener = document.activeElement;
  opener.blur();

  videoElement.load();
  videoElement.play().catch(() => { });
  setPlaybackRate(document.querySelector('#playbackRateElement + ul button[value="1"]'));

  // The server knows the rest of this video: its bookmarks, and whether it is clipped or uploaded.
  // Its answer swaps itself into place, so the target that htmx insists on is left as it is.
  htmx.ajax('GET', '/videos/player', { target: playerElement, swap: 'none', values: { video: videoPath } });

  for (const clip of JSON.parse(localStorage.getItem('clips') || '{}')[videoPath] || []) {
    addClip(clip.start, clip.duration);
  }

  applyBookmarkFilter();

  document.addEventListener('keydown', handleOnKeyDown, true);
  document.addEventListener('mousedown', handleOnMouseDown);
  document.addEventListener('mousemove', handleOnMouseMove);
  document.addEventListener('mouseup', handleOnMouseUp);
  document.addEventListener('contextmenu', handleOnContextMenu);

  zoom(0);
}

const cleanUp = function () {
  document.removeEventListener('keydown', handleOnKeyDown, true);
  document.removeEventListener('mousedown', handleOnMouseDown);
  document.removeEventListener('mousemove', handleOnMouseMove);
  document.removeEventListener('mouseup', handleOnMouseUp);
  document.removeEventListener('contextmenu', handleOnContextMenu);

  // someone getting around without a cursor carries on from the video they had opened, or from
  // its list when that has been rendered again since (which saving a clip does)
  if (opener !== null && opener.isConnected) opener.focus();
  else if (document.documentElement.dataset.input !== 'pointer') {
    $sn.focus(document.querySelector('[name=page-tabs]:checked').id.replace('-nav', 'List'));
  }
  opener = null;

  // without a source the player lets go of the file, so that it can be deleted or compressed
  videoElement.pause();
  videoElement.removeAttribute('src');
  videoElement.load();

  // the timeline goes back to being nobody's; the clips stay in localStorage for the next time
  getClips().forEach(clip => clip.remove());
  stopAudioMix();
  audioLanesElement.replaceChildren();
  delete playerElement.dataset.audioTracks;
  document.getElementById('bookmarksElement').replaceChildren();
  document.getElementById('waveformElement').replaceChildren();
  document.getElementById('videoActionsElement').replaceChildren();
  document.getElementById('videoOptionsElement').replaceChildren();
  delete playerElement.dataset.clips;
  delete playerElement.dataset.manyClips;
  unlockedBookmarks.clear();
  delete playerElement.dataset.overlay;
  delete playerElement.dataset.buffering;
  contextMenuElement.classList.add('hidden');

  videoPath = '';
  drag = null;
  currentZoom = 0;
  zoom(0);
}

const secondsToHHMMSS = function (seconds) {
  const time = new Date((seconds || 0) * 1000).toISOString();
  return seconds >= 3600 ? time.substr(11, 8).replace(/^0+/, '') : time.substr(14, 5);
}

// Whether the video is waiting on its file: opening it, seeking in it, or having played past what
// has loaded. The spinner over the video shows by this. A video can call itself ready before
// there is anything to see, so it also counts as waiting until its first frame is on screen, and
// for as long as it stands still where it should be playing.
let framePending = false;
let stillTicks = 0, stillTime = 0;
const updateBuffering = function () {
  const video = videoElement;
  // a browser that holds off loading until play is pressed (a phone) is not waiting on anything
  const idle = video.paused && video.networkState === HTMLMediaElement.NETWORK_IDLE;
  const waiting = video.hasAttribute('src') && video.error === null &&
    (video.seeking || (!idle && (framePending || video.readyState < 2)) ||
      (!video.paused && !video.ended && (video.readyState < 3 || stillTicks >= 2)));
  if (waiting) playerElement.dataset.buffering = '';
  else delete playerElement.dataset.buffering;
}
videoElement.addEventListener('loadstart', () => {
  framePending = 'requestVideoFrameCallback' in videoElement;
  if (framePending) videoElement.requestVideoFrameCallback(() => { framePending = false; updateBuffering(); });
});
for (const type of ['loadstart', 'loadeddata', 'waiting', 'seeking', 'seeked', 'canplay', 'playing', 'pause', 'ended', 'error', 'emptied', 'suspend']) {
  videoElement.addEventListener(type, updateBuffering);
}
setInterval(() => {
  const still = !videoElement.paused && !videoElement.ended && videoElement.currentTime === stillTime;
  stillTime = videoElement.currentTime;
  const was = stillTicks >= 2;
  stillTicks = still ? stillTicks + 1 : 0;
  if (was !== stillTicks >= 2) updateBuffering();
}, 250);

const handleVideoPlaying = function () {
  const time = videoElement.currentTime, duration = videoElement.duration || 0;
  placeSeekBar(`${duration ? (time / duration) * 100 : 0}%`);
  const text = `${secondsToHHMMSS(time)} / ${secondsToHHMMSS(duration)}`;
  document.getElementById('timeElement').textContent = text;
  document.getElementById('overlayTimeElement').textContent = text;
  Object.assign(document.getElementById('overlaySeekElement'), { max: duration, value: time });

  // playing the clips is playing the video and skipping whatever lies between them
  if ('playingClips' in playerElement.dataset) {
    const segments = getClipSegments();
    if (!segments.some(segment => time >= segment.start && time < segment.start + segment.duration)) {
      const next = segments.find(segment => segment.start > time);
      if (next !== undefined) videoElement.currentTime = next.start;
      else videoElement.pause();
    }
  }
}

// The overlay of a phone held on its side (see PlayerPage) shows for a moment after each tap, and
// for as long as the video is paused.
let overlayTimer = null;
const showOverlay = function () {
  clearTimeout(overlayTimer);
  playerElement.dataset.overlay = '';
  overlayTimer = setTimeout(() => { if (!videoElement.paused) delete playerElement.dataset.overlay; }, 2500);
}

// The seek bar has a thinner twin across the audio tracks, which goes wherever it does.
const placeSeekBar = function (position) {
  seekBarElement.style.left = `calc(${position} - 3px)`;
  document.getElementById('audioSeekElement').style.left = `calc(${position} - 1px)`;
}

// Where the mouse is along the timeline, in pixels from its start and kept inside of it.
const timelinePosition = function (e, offset = 0) {
  const position = e.clientX - seekWindowElement.getBoundingClientRect().left - offset;
  return Math.min(Math.max(position, 0), seekWindowElement.clientWidth);
}

const mouseSeek = function (e) {
  if (!videoElement.duration) return;
  const position = timelinePosition(e);
  videoElement.currentTime = (position / seekWindowElement.clientWidth) * videoElement.duration;
  placeSeekBar(`${position}px`);
}

// Takes an entry of the speed menu or of the speed sheet, which are the same list twice.
const setPlaybackRate = function (button) {
  videoElement.playbackRate = button.value;
  document.getElementById('playbackRateElement').textContent = button.textContent;
  // the sheet ticks the speed in use
  for (const entry of document.querySelectorAll('#playerSpeedElement button')) entry.ariaChecked = entry.value === button.value;
}

// Opens one of the player's sheets, on the entry that is in use when the sheet ticks one.
const showSheet = function (sheet) {
  sheet.showModal();
  (sheet.querySelector('[aria-checked=true]') ?? sheet.querySelector('button')).focus();
}

const zoom = function (direction) {
  currentZoom = Math.min(Math.max(currentZoom + direction, 0), ZOOMS.length - 1);
  // the ruler and the seek window are what grow; the timeline scrolls over them
  seekWindowElement.previousElementSibling.style.width = `calc(${ZOOMS[currentZoom]}% - 12px)`;
  seekWindowElement.style.width = `calc(${ZOOMS[currentZoom]}% - 12px)`;
  document.getElementById('audioTracksElement').style.width = `calc(${ZOOMS[currentZoom]}% - 12px)`;
  document.getElementById('zoomElement').textContent = `${ZOOMS[currentZoom]}%`;
  if (direction !== 0) seekBarElement.scrollIntoView({ block: 'nearest', inline: 'center' });
}

// Clips only exist in here until they are saved. The elements on the timeline are the clips,
// placed and sized in percent of the video, and localStorage keeps them for the next visit.
const getClips = function () {
  return [...seekWindowElement.querySelectorAll('.clip')];
}

// The clips as the server takes them: in seconds, and in the order they play.
const getClipSegments = function () {
  const duration = videoElement.duration || 0;
  return getClips()
    .map(clip => ({ start: (parseFloat(clip.style.left) / 100) * duration, duration: (parseFloat(clip.style.width) / 100) * duration }))
    .sort((a, b) => a.start - b.start);
}

const addClip = function (start, duration) {
  if (start === undefined) {
    // a new clip is the ten seconds after wherever the video is
    if (!videoElement.duration) return;
    duration = Math.min(10 / videoElement.duration, 1) * 100;
    start = Math.min((videoElement.currentTime / videoElement.duration) * 100, 100 - duration);
  }

  const clip = document.getElementById('clipTemplate').content.firstElementChild.cloneNode(true);
  clip.style.left = `${start}%`;
  clip.style.width = `${duration}%`;
  seekWindowElement.appendChild(clip);
  clipsChanged();
}

const clipsChanged = function () {
  const clips = getClips().map(clip => ({ start: parseFloat(clip.style.left), duration: parseFloat(clip.style.width) }));
  const stored = JSON.parse(localStorage.getItem('clips') || '{}');
  if (clips.length > 0) stored[videoPath] = clips;
  else delete stored[videoPath];
  localStorage.setItem('clips', JSON.stringify(stored));

  // what is only of use with a clip on the timeline shows itself by this
  playerElement.toggleAttribute('data-clips', clips.length > 0);
  playerElement.toggleAttribute('data-many-clips', clips.length > 1);
  document.getElementById('clipsLabelElement').textContent = clips.length;
}

// The audio tracks are out of sight until their button is pressed, which the next video remembers.
const applyAudioTracks = function () {
  const shown = localStorage.getItem('audioTracks') === 'shown';
  playerElement.toggleAttribute('data-audio-tracks', shown && audioLanesElement.querySelector('.audio-track') !== null);
  document.getElementById('audioTracksButtonElement').ariaPressed = shown;
}

const toggleAudioTracks = function () {
  localStorage.setItem('audioTracks', localStorage.getItem('audioTracks') === 'shown' ? 'hidden' : 'shown');
  applyAudioTracks();
}

// The sections of the audio tracks that play at another level than recorded. Like the clips they
// are elements, on the lane of their track, placed and sized in percent of the video and kept in
// localStorage; their level is in percent as well, 0 being silent and 100 as recorded.
const getAudioSectionElements = function () {
  return [...audioLanesElement.querySelectorAll('.audio-section')];
}

// The sections as the server takes them: in seconds, with 1 for the level as recorded.
const getAudioSections = function () {
  const duration = videoElement.duration || 0;
  return getAudioSectionElements().map(section => ({
    track: Number(section.parentElement.dataset.track),
    start: (parseFloat(section.style.left) / 100) * duration,
    duration: (parseFloat(section.style.width) / 100) * duration,
    level: Number(section.dataset.level) / 100
  }));
}

const addAudioSection = function (track, start, duration, level = 100) {
  const lane = audioLanesElement.querySelector(`.audio-track[data-track="${track}"]`);
  if (lane === null) return;
  if (start === undefined) {
    // a new section is the ten seconds after wherever the video is, as loud as recorded until told otherwise
    if (!videoElement.duration) return;
    duration = Math.min(10 / videoElement.duration, 1) * 100;
    start = Math.min((videoElement.currentTime / videoElement.duration) * 100, 100 - duration);
  }

  const section = document.getElementById('audioSectionTemplate').content.firstElementChild.cloneNode(true);
  section.style.left = `${start}%`;
  section.style.width = `${duration}%`;
  section.dataset.level = level;
  section.querySelector('span').textContent = `${level}%`;
  lane.appendChild(section);
  audioSectionsChanged();
}

const audioSectionsChanged = function () {
  const sections = getAudioSectionElements().map(section => ({
    track: Number(section.parentElement.dataset.track), start: parseFloat(section.style.left),
    duration: parseFloat(section.style.width), level: Number(section.dataset.level)
  }));
  const stored = JSON.parse(localStorage.getItem('audioSections') || '{}');
  if (sections.length > 0) stored[videoPath] = sections;
  else delete stored[videoPath];
  localStorage.setItem('audioSections', JSON.stringify(stored));

  if (sections.length > 0) startAudioMix();
  else stopAudioMix();
}

// The lanes come with the server's answer to opening a video. Once they are in place, they get
// the sections that the video was left with and show themselves if they were left showing.
const restoreAudioSections = function () {
  const sections = JSON.parse(localStorage.getItem('audioSections') || '{}')[videoPath] || [];
  getAudioSectionElements().forEach(section => section.remove());
  for (const section of sections) addAudioSection(section.track, section.start, section.duration, section.level);
  applyAudioTracks();
}

document.body.addEventListener('htmx:oobAfterSwap', e => {
  if (e.detail.target === audioLanesElement) restoreAudioSections();
  if (e.detail.target.id === 'bookmarksElement') restoreBookmarkLocks();
});

// The level menu's slider, which is the context menu's while it is opened on a section.
const setAudioLevel = function (level, section = contextTarget) {
  if (section === null || !section.classList.contains('audio-section')) return;
  section.dataset.level = level;
  section.querySelector('span').textContent = `${level}%`;
  if (section === contextTarget) {
    document.querySelector('#audioLevelElement input').value = level;
    document.querySelector('#audioLevelElement span:last-child').textContent = `${level}%`;
  }
  audioSectionsChanged();
}

// The wheel over a section turns its level up and down, where it zooms anywhere else in the player.
audioLanesElement.addEventListener('wheel', e => {
  const section = e.target.closest('.audio-section');
  if (section === null || e.deltaY === 0) return;
  e.preventDefault();
  e.stopPropagation();
  setAudioLevel(Math.min(Math.max(Number(section.dataset.level) + (e.deltaY < 0 ? 5 : -5), 0), 200), section);
}, { passive: false });

const showContextMenu = function (target, x, y) {
  contextTarget = target;
  const section = target.classList.contains('audio-section');
  document.getElementById('audioLevelElement').classList.toggle('hidden', !section);
  if (section) {
    document.querySelector('#audioLevelElement input').value = target.dataset.level;
    document.querySelector('#audioLevelElement span:last-child').textContent = `${target.dataset.level}%`;
  }
  const bookmark = target.classList.contains('bookmark'), unlocked = 'unlocked' in target.dataset;
  document.getElementById('bookmarkUnlockElement').classList.toggle('hidden', !bookmark || unlocked);
  document.getElementById('bookmarkLockElement').classList.toggle('hidden', !bookmark || !unlocked);
  contextMenuElement.classList.remove('hidden');
  // kept on the page, as the timeline is at its bottom
  contextMenuElement.style.left = `${Math.min(x, window.innerWidth - contextMenuElement.offsetWidth - 4)}px`;
  contextMenuElement.style.top = `${Math.min(y, window.innerHeight - contextMenuElement.offsetHeight - 4)}px`;
}

// A video plays the mix of its audio tracks, which is of no use for hearing a section: while
// there are any, the video is muted and its tracks play beside it, each at the level that its
// sections give it. They follow the video on every frame, as nothing else keeps them together.
// The server has to take the tracks out of the video first, which takes minutes for a long one:
// until all of them can play, the video keeps its own sound and the player says that it is loading.
const startAudioMix = function () {
  if (audioMix !== null) return;
  const context = new AudioContext();
  audioMix = { context, tracks: [] };
  const mix = audioMix;
  for (const lane of audioLanesElement.querySelectorAll('.audio-track')) {
    const track = Number(lane.dataset.track);
    const element = new Audio(`/videos/audio?video=${encodeURIComponent(videoPath)}&track=${track}`);
    element.preload = 'auto';
    // without one of its tracks the mix is not the video's sound anymore
    element.onerror = () => { if (audioMix === mix) stopAudioMix(); };
    const gain = context.createGain();
    context.createMediaElementSource(element).connect(gain).connect(context.destination);
    mix.tracks.push({ track, element, gain, lane });
  }
  playerElement.dataset.audioLoading = '';

  const follow = function () {
    if (audioMix !== mix) return;
    if (!mix.ready) {
      // each lane says whether its own track is still to come
      for (const { element, lane } of mix.tracks) lane.toggleAttribute('data-loading', element.readyState < 2);
      if (!mix.tracks.every(({ element }) => element.readyState >= 2)) return requestAnimationFrame(follow);
      mix.ready = true;
      videoElement.muted = true;
      delete playerElement.dataset.audioLoading;
    }
    const time = videoElement.currentTime, duration = videoElement.duration || 0;
    const playing = !videoElement.paused && !videoElement.seeking && videoElement.readyState > 2;
    const sections = getAudioSections();
    if (playing && context.state === 'suspended') context.resume();
    for (const { track, element, gain } of mix.tracks) {
      if (element.playbackRate !== videoElement.playbackRate) element.playbackRate = videoElement.playbackRate;
      if (Math.abs(element.currentTime - time) > (playing ? 0.15 : 0.01)) element.currentTime = time;
      if (playing && element.paused) element.play().catch(() => { });
      else if (!playing && !element.paused) element.pause();
      gain.gain.value = sections
        .filter(section => section.track === track && time >= section.start && time < section.start + section.duration)
        .reduce((level, section) => level * section.level, videoElement.volume);
    }
    requestAnimationFrame(follow);
  }
  follow();
}

const stopAudioMix = function () {
  if (audioMix === null) return;
  for (const { element, lane } of audioMix.tracks) {
    lane.removeAttribute('data-loading');
    element.pause();
    element.removeAttribute('src');
    element.load();
  }
  audioMix.context.close();
  audioMix = null;
  videoElement.muted = false;
  delete playerElement.dataset.audioLoading;
}

// The kinds of bookmark that the timeline leaves out, which is the assists until told otherwise.
const hiddenBookmarkTypes = function () {
  return JSON.parse(localStorage.getItem('hiddenBookmarks') || '["Assist"]');
}

// The player names the hidden kinds, which is what hides their bookmarks (see extras.css), and
// the filter's entries tick the rest.
const applyBookmarkFilter = function () {
  const hidden = hiddenBookmarkTypes();
  playerElement.dataset.hiddenBookmarks = hidden.join(' ');
  for (const entry of document.querySelectorAll('.bookmark-filter')) entry.ariaChecked = !hidden.includes(entry.value);
}

const toggleBookmarkType = function (type) {
  const hidden = hiddenBookmarkTypes();
  localStorage.setItem('hiddenBookmarks', JSON.stringify(hidden.includes(type) ? hidden.filter(other => other !== type) : [...hidden, type]));
  applyBookmarkFilter();
}

// A bookmark stays where it is until the context menu unlocks it, which lets it be dragged along
// the timeline until it is locked again. The server renders the bookmarks anew whenever one is
// added or removed, so the unlocked ones are known by their times and marked again after that.
const toggleBookmarkLock = function () {
  contextMenuElement.classList.add('hidden');
  if (contextTarget === null || !contextTarget.classList.contains('bookmark')) return;
  const time = Number(contextTarget.dataset.time);
  if (!unlockedBookmarks.delete(time)) unlockedBookmarks.add(time);
  restoreBookmarkLocks();
}

const restoreBookmarkLocks = function () {
  for (const bookmark of seekWindowElement.querySelectorAll('.bookmark')) {
    bookmark.toggleAttribute('data-unlocked', unlockedBookmarks.has(Number(bookmark.dataset.time)));
  }
}

// Gives a bookmark the time that it was dragged to. It is the video's, so the server is told.
const moveBookmark = function (bookmark) {
  const time = (parseFloat(bookmark.style.left) / 100) * videoElement.duration;
  unlockedBookmarks.delete(Number(bookmark.dataset.time));
  unlockedBookmarks.add(time);
  bookmark.dataset.time = time;
  htmx.ajax('PUT', '/videos/bookmarks', {
    target: playerElement, swap: 'none', values: { video: videoPath, index: bookmark.dataset.index, time }
  });
}

// The clips and bookmarks on the timeline, without the bookmarks that the filter hides.
const getMarks = function (selector) {
  return [...seekWindowElement.querySelectorAll(selector)].filter(mark => getComputedStyle(mark).display !== 'none');
}

// What the options sheet acts on without a cursor to point with: of the clips or of the bookmarks,
// the last one that the video has got to, or the first one while it is still ahead of them all.
const currentMark = function (selector) {
  const position = ((videoElement.currentTime + 0.05) / videoElement.duration) * 100;
  const marks = getMarks(selector).sort((a, b) => parseFloat(a.style.left) - parseFloat(b.style.left));
  return marks.findLast(mark => parseFloat(mark.style.left) <= position) ?? marks[0];
}

// Ends the current clip where the video is, which is how a clip gets its length without a mouse.
const endClip = function () {
  const clip = currentMark('.clip');
  const end = (videoElement.currentTime / videoElement.duration) * 100;
  if (clip === undefined || end <= parseFloat(clip.style.left)) return;
  clip.style.width = `${end - parseFloat(clip.style.left)}%`;
  clipsChanged();
}

const playClips = function () {
  // pausing is what ends it, however the video comes to be paused (see the video's onpause)
  if ('playingClips' in playerElement.dataset) return videoElement.pause();

  const segments = getClipSegments();
  if (segments.length === 0) return;
  videoElement.currentTime = segments[0].start;
  videoElement.play().then(() => playerElement.dataset.playingClips = '').catch(() => { });
}

const stopClips = function () {
  delete playerElement.dataset.playingClips;
}

// Deletes what the context menu was opened on, or what the options sheet hands over instead.
const deleteContextTarget = function (target = contextTarget) {
  contextMenuElement.classList.add('hidden');
  if (target == null) return;

  if (target.classList.contains('bookmark')) {
    unlockedBookmarks.delete(Number(target.dataset.time));
    // a bookmark is the video's, so the server removes it and answers with the ones left
    htmx.trigger(target, 'delete');
  } else if (target.classList.contains('audio-section')) {
    target.remove();
    audioSectionsChanged();
  } else {
    target.remove();
    clipsChanged();
  }
  contextTarget = null;
}

// The keyboard and a pad work the player the way a console's album plays a video: nothing in it
// is a stop for the focus, and every key or button does one thing, which the footer names (see
// handleOnKeyDown for the keys and gamepad.js for the buttons). Says whether the player was the
// one to ask, whatever was asked of it: it is not while a modal, the settings or one of its own
// menus is up, as those have their own use for the same keys.
const playerControl = function (action) {
  const focused = document.activeElement;
  if (videoPath === '' || document.querySelector('dialog[open], #settings-nav:checked, #playerElement details[open]') !== null) return false;
  if (focused !== document.body && !playerElement.contains(focused)) return false;
  // a control that the mouse left the focus on would have the next key to itself
  if (focused !== document.body) focused.blur();

  const time = videoElement.currentTime, duration = videoElement.duration || 0;
  const direction = ['right', 'up', 'next', 'faster', 'frameForward'].includes(action) ? 1 : -1;

  switch (action) {
    case 'play':
      videoElement.paused ? videoElement.play() : videoElement.pause();
      break;
    case 'left':
    case 'right':
      videoElement.currentTime += 5 * direction;
      break;
    case 'up':
    case 'down': {
      const volume = playerElement.querySelector('input[type=range]');
      volume.value = Number(volume.value) + 10 * direction;
      volume.oninput();
      break;
    }
    case 'previous':
    case 'next': {
      // The bookmarks and the clips are what there is to step between. Going back skips a mark
      // that playing has only just left, or it would never get past that one.
      const marks = getMarks('.bookmark, .clip')
        .map(mark => (parseFloat(mark.style.left) / 100) * duration).sort((a, b) => a - b);
      const mark = direction > 0 ? marks.find(mark => mark > time + 0.05) : marks.findLast(mark => mark < time - 1) ?? 0;
      if (mark !== undefined) videoElement.currentTime = mark;
      break;
    }
    case 'slower':
    case 'faster': {
      const rates = [...document.querySelectorAll('#playbackRateElement + ul button')];
      const rate = rates[rates.findIndex(rate => rate.value == videoElement.playbackRate) + direction];
      if (rate !== undefined) setPlaybackRate(rate);
      break;
    }
    case 'frameBack':
    case 'frameForward': {
      const fps = parseFloat(document.getElementById('bookmarksElement').dataset.fps);
      if (!fps) break;
      videoElement.pause();
      videoElement.currentTime += direction / fps;
      break;
    }
    case 'bookmark':
      playerElement.querySelector('[hx-post="/videos/bookmarks"]').click();
      break;
    case 'options': {
      const sheet = document.getElementById('playerOptionsElement');
      sheet.querySelector('h3').textContent = videoPath;
      showSheet(sheet);
      break;
    }
  }
  return true;
}

const handleOnKeyDown = function (e) {
  // Enter held a moment too long is still the press that opened the video
  if (e.repeat && e.key === 'Enter') return;

  // e.code is used so shift + , / . still matches (e.key would be < / > on most layouts): without
  // shift they step a single frame, and with it to the previous / next playback speed
  const step = { Comma: ['frameBack', 'slower'], Period: ['frameForward', 'faster'] }[e.code];
  const action = step !== undefined ? step[+e.shiftKey] : {
    ' ': 'play', Enter: 'options', b: 'bookmark', B: 'bookmark',
    ArrowLeft: 'left', ArrowRight: 'right', ArrowUp: 'up', ArrowDown: 'down',
    PageUp: 'previous', PageDown: 'next'
  }[e.key];
  if (action === undefined || !playerControl(action)) return;

  // the key is spent: it must not scroll the page or move the focus as well
  e.preventDefault();
  e.stopPropagation();
}

const handleOnMouseDown = function (e) {
  if (!contextMenuElement.contains(e.target)) contextMenuElement.classList.add('hidden');
  // the lanes of the audio tracks are the timeline as well, but for their buttons
  const lane = e.target.closest('.audio-track');
  if (e.button !== 0 || e.target.closest('button') !== null || (!seekWindowElement.contains(e.target) && lane === null)) return;

  const clip = e.target.closest('.clip, .audio-section');
  const bookmark = e.target.closest('.bookmark[data-unlocked]');
  if (e.target === seekBarElement) {
    drag = { seek: true };
  } else if (bookmark !== null) {
    if (videoElement.duration) drag = { bookmark, offset: e.clientX - bookmark.getBoundingClientRect().left, moved: false };
  } else if (clip !== null && e.detail === 1) {
    // Only a resize handle is nested inside one of the clip's sides; the sides themselves are the
    // body it is moved by. The clip's other edge is what a resize must not cross.
    const side = e.target.parentElement === clip ? '' : e.target.parentElement.dataset.side;
    drag = {
      clip,
      side,
      offset: e.clientX - clip.getBoundingClientRect().left,
      anchor: side === 'left' ? clip.offsetLeft + clip.offsetWidth : clip.offsetLeft
    };
  } else if (e.target === seekWindowElement || e.target === lane || e.detail === 2) {
    // the timeline seeks on a click, and what lies on top of it on a double click
    mouseSeek(e);
  }
}

const handleOnMouseMove = function (e) {
  if (drag === null) return;
  if (drag.seek) return mouseSeek(e);
  if (drag.bookmark !== undefined) {
    // the video goes along, to show what the bookmark would mark
    const position = timelinePosition(e, drag.offset) / seekWindowElement.clientWidth;
    drag.bookmark.style.left = `${position * 100}%`;
    videoElement.currentTime = position * videoElement.duration;
    drag.moved = true;
    return;
  }

  const clip = drag.clip, width = seekWindowElement.clientWidth;
  const percent = pixels => `${(pixels / width) * 100}%`;
  if (drag.side === '') {
    clip.style.left = percent(Math.min(timelinePosition(e, drag.offset), width - clip.offsetWidth));
  } else if (drag.side === 'right') {
    const position = timelinePosition(e);
    if (position > drag.anchor) clip.style.width = percent(position - drag.anchor);
  } else {
    const position = timelinePosition(e);
    if (position >= drag.anchor) return;
    clip.style.left = percent(position);
    clip.style.width = percent(drag.anchor - position);
  }
}

const handleOnMouseUp = function () {
  if (drag !== null && drag.bookmark !== undefined) {
    if (drag.moved) moveBookmark(drag.bookmark);
  } else if (drag !== null && drag.clip !== undefined) {
    if (drag.clip.classList.contains('audio-section')) audioSectionsChanged();
    else clipsChanged();
  }
  drag = null;
}

const handleOnContextMenu = function (e) {
  const target = e.target.closest('.clip, .bookmark, .audio-section');
  if (target === null) return;

  e.preventDefault();
  showContextMenu(target, e.clientX, e.clientY);
}

handlePopState();
