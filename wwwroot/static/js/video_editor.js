const playerElement = document.getElementById('playerElement');
const videoElement = playerElement.querySelector('video');
const timelineElement = document.getElementById('timelineElement');
const seekWindowElement = document.getElementById('seekWindowElement');
const seekBarElement = document.getElementById('seekBarElement');
const contextMenuElement = document.getElementById('contextMenuElement');

const ZOOMS = [
  100, 110, 125, 150, 175, 200, 250, 300, 400, 500, 1000, 2000, 3000, 4000, 5000, 7500, 10000,
];

let videoPath = '';        // the video being played, as its path inside the plays folder
let currentZoom = 0;
let drag = null;           // what the mouse has hold of on the timeline: the seek bar or a clip
let contextTarget = null;  // the clip or bookmark that the context menu was opened on
let opener = null;         // the card the video was opened from, which gets the focus back

// Opens a video in the player, or leaves the player when there is none to open.
const playPauseVideo = function (src) {
  if (videoPath !== '') cleanUp();
  if (src === undefined) return;

  // a card hands over the video's whole address, the address bar only its path
  const address = src.match(/^(.*:\/\/[^\/]+)\/+(.*)/);
  videoPath = (address ? address[2] : src).replace(/^\/+/, '');
  const encodedPath = videoPath.split('/').map(encodeURIComponent).join('/');
  if (address) window.history.pushState('/player/' + encodedPath, '', '/player/' + encodedPath);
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

  // someone getting around without a cursor carries on from the video they had opened
  if (opener !== null && opener.isConnected) opener.focus();
  opener = null;

  // without a source the player lets go of the file, so that it can be deleted or compressed
  videoElement.pause();
  videoElement.removeAttribute('src');
  videoElement.load();

  // the timeline goes back to being nobody's; the clips stay in localStorage for the next time
  getClips().forEach(clip => clip.remove());
  document.getElementById('bookmarksElement').replaceChildren();
  document.getElementById('videoActionsElement').replaceChildren();
  document.getElementById('clipControlsElement').classList.add('hidden');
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

const handleVideoPlaying = function () {
  const time = videoElement.currentTime, duration = videoElement.duration || 0;
  seekBarElement.style.left = `calc(${duration ? (time / duration) * 100 : 0}% - 3px)`;
  document.getElementById('timeElement').textContent = `${secondsToHHMMSS(time)} / ${secondsToHHMMSS(duration)}`;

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

// Where the mouse is along the timeline, in pixels from its start and kept inside of it.
const timelinePosition = function (e, offset = 0) {
  const position = e.clientX - seekWindowElement.getBoundingClientRect().left - offset;
  return Math.min(Math.max(position, 0), seekWindowElement.clientWidth);
}

const mouseSeek = function (e) {
  if (!videoElement.duration) return;
  const position = timelinePosition(e);
  videoElement.currentTime = (position / seekWindowElement.clientWidth) * videoElement.duration;
  seekBarElement.style.left = `${position - 3}px`;
}

const setPlaybackRate = function (button) {
  videoElement.playbackRate = button.value;
  document.getElementById('playbackRateElement').textContent = button.textContent;
}

const zoom = function (direction) {
  currentZoom = Math.min(Math.max(currentZoom + direction, 0), ZOOMS.length - 1);
  // the ruler and the seek window are what grow; the timeline scrolls over them
  seekWindowElement.previousElementSibling.style.width = `calc(${ZOOMS[currentZoom]}% - 12px)`;
  seekWindowElement.style.width = `calc(${ZOOMS[currentZoom]}% - 12px)`;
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

  document.getElementById('clipControlsElement').classList.toggle('hidden', clips.length === 0);
  document.getElementById('clipsLabelElement').textContent = clips.length;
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

const deleteContextTarget = function () {
  contextMenuElement.classList.add('hidden');
  if (contextTarget === null) return;

  if (contextTarget.classList.contains('bookmark')) {
    // a bookmark is the video's, so the server removes it and answers with the ones left
    htmx.trigger(contextTarget, 'delete');
  } else {
    contextTarget.remove();
    clipsChanged();
  }
  contextTarget = null;
}

const handleOnKeyDown = function (e) {
  // These are for when nothing has the keyboard. A focused control, a modal and the settings all
  // have their own use for the same keys.
  if (document.activeElement !== document.body) return;
  if (document.querySelector('dialog[open], #settings-nav:checked') !== null) return;

  // e.code is used so shift + , / . still matches (e.key would be < / > on most layouts)
  const step = e.code === 'Comma' ? -1 : e.code === 'Period' ? 1 : 0;

  if (e.key === ' ') videoElement.paused ? videoElement.play() : videoElement.pause();
  else if (e.key === 'ArrowLeft') videoElement.currentTime -= 5;
  else if (e.key === 'ArrowRight') videoElement.currentTime += 5;
  else if (step !== 0 && e.shiftKey) {
    // shift + , / . steps to the previous / next playback speed
    const rates = [...document.querySelectorAll('#playbackRateElement + ul button')];
    const rate = rates[rates.findIndex(rate => rate.value == videoElement.playbackRate) + step];
    if (rate !== undefined) setPlaybackRate(rate);
  }
  else if (step !== 0) {
    // , / . steps a single frame back / forward
    const fps = parseFloat(document.getElementById('bookmarksElement').dataset.fps);
    if (!fps) return;
    videoElement.pause();
    videoElement.currentTime += step / fps;
  }
  else return;

  // the key is spent: it must not scroll the page or move the focus as well
  e.preventDefault();
  e.stopPropagation();
}

const handleOnMouseDown = function (e) {
  if (!contextMenuElement.contains(e.target)) contextMenuElement.classList.add('hidden');
  if (e.button !== 0 || !seekWindowElement.contains(e.target)) return;

  const clip = e.target.closest('.clip');
  if (e.target === seekBarElement) {
    drag = { seek: true };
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
  } else if (e.target === seekWindowElement || e.detail === 2) {
    // the timeline seeks on a click, and what lies on top of it on a double click
    mouseSeek(e);
  }
}

const handleOnMouseMove = function (e) {
  if (drag === null) return;
  if (drag.seek) return mouseSeek(e);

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
  if (drag !== null && drag.clip !== undefined) clipsChanged();
  drag = null;
}

const handleOnContextMenu = function (e) {
  contextTarget = e.target.closest('.clip, .bookmark');
  if (contextTarget === null) return;

  e.preventDefault();
  contextMenuElement.style.left = `${e.clientX}px`;
  contextMenuElement.style.top = `${e.clientY}px`;
  contextMenuElement.classList.remove('hidden');
}

handlePopState();
