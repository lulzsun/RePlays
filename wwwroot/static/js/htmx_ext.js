// This custom extension provides i18next translations using the 'hx-t' attribute
// Example: <div hx-ext="i18n" hx-t="navbar.sessions"/>
//
// 'hx-t-<attribute>' translates an attribute in place of the text, and 'hx-t-vals' holds the
// values that a translation interpolates, as json
// Example: <input hx-ext="i18n" hx-t-placeholder="settings.storage.noLimit"/>
// Example: <div hx-ext="i18n" hx-t="videos.corrupted" hx-t-vals='{"n": 2}'/>
//
// A <time> is written out as its 'datetime', the way the language writes dates
// Example: <time hx-ext="i18n" datetime="2024-01-01T12:00:00"/>

htmx.defineExtension('i18n', {
  onEvent: function (name, evt) {
    const element = evt.target;
    if (!(element instanceof Element) || window.$t === undefined) return;

    if (element instanceof HTMLTimeElement) {
      const date = new Date(element.dateTime);
      element.textContent = date.toLocaleDateString(i18next.language) + ' | ' +
        date.toLocaleTimeString(i18next.language, { hour: '2-digit', minute: '2-digit' });
      return;
    }

    const options = JSON.parse(element.getAttribute('hx-t-vals') || '{}');
    for (const attribute of [...element.attributes]) {
      if (attribute.name === 'hx-t') {
        element.textContent = window.$t(attribute.value, options);
      } else if (attribute.name.startsWith('hx-t-') && attribute.name !== 'hx-t-vals') {
        element.setAttribute(attribute.name.slice('hx-t-'.length), window.$t(attribute.value, options));
      }
    }
  }
});

// https://github.com/Emtyloc/json-enc-custom/commit/e05877a0d863f61baeba161abfd5df2421199fee
// slightly modified htmx extension to suit our usecase
// mainly used to change the form data structure to update replays settings json

htmx.defineExtension('json-enc-custom', {
  onEvent: function (name, evt) {
    if (name === "htmx:configRequest") {
      evt.detail.headers['Content-Type'] = "application/json";
    }
  },
  encodeParameters: function (xhr, parameters, elt) {
    xhr.overrideMimeType('text/json');
    let encoded_parameters = encodingAlgorithm(parameters);
    return encoded_parameters;
  }
});

function isObject(item) {
  return (item && typeof item === 'object' && !Array.isArray(item));
}

function mergeDeep(target, ...sources) {
  if (!sources.length) return target;
  const source = sources.shift();

  if (isObject(target) && isObject(source)) {
    for (const key in source) {
      if (isObject(source[key])) {
        if (!target[key]) Object.assign(target, { [key]: {} });
        mergeDeep(target[key], source[key]);
      } else {
        Object.assign(target, { [key]: source[key] });
      }
    }
  }

  return mergeDeep(target, ...sources);
}

function encodingAlgorithm(parameters) {
  let resultingObject = Object.create(null);
  const PARAM_NAMES = Object.keys(parameters);
  const PARAM_VALUES = Object.values(parameters);
  const PARAM_LENGHT = PARAM_NAMES.length;

  for (let param_index = 0; param_index < PARAM_LENGHT; param_index++) {
    let name = PARAM_NAMES[param_index];
    let value = PARAM_VALUES[param_index];
    // workaround for weird checkbox behaviours
    if (document.querySelectorAll("input[type=hidden][role=checkbox][name='" + name + "']").length === 1) {
      value = value === "true";
    }
    let steps = JSONEncodingPath(name);
    let context = resultingObject;

    for (let step_index = 0; step_index < steps.length; step_index++) {
      let step = steps[step_index];
      context = setValueFromPath(context, step, value);
    }
  }

  let result = JSON.stringify(resultingObject);
  return result
}

function JSONEncodingPath(name) {
  let path = name;
  let original = path;
  const FAILURE = [{ "type": "object", "key": original, "last": true, "next_type": null }];
  let steps = Array();
  let first_key = String();
  for (let i = 0; i < path.length; i++) {
    if (path[i] !== "[") first_key += path[i];
    else break;
  }
  if (first_key === "") return FAILURE;
  path = path.slice(first_key.length);
  steps.push({ "type": "object", "key": first_key, "last": false, "next_type": null });
  while (path.length) {
    // [123...]
    if (/^\[\d+\]/.test(path)) {
      path = path.slice(1);
      let collected_digits = path.match(/\d+/)[0]
      path = path.slice(collected_digits.length);
      let numeric_key = parseInt(collected_digits, 10);
      path = path.slice(1);
      steps.push({ "type": "array", "key": numeric_key, "last": false, "next_type": null });
      continue
    }
    // [abc...]
    if (/^\[[^\]]+\]/.test(path)) {
      path = path.slice(1);
      let collected_characters = path.match(/[^\]]+/)[0];
      path = path.slice(collected_characters.length);
      let object_key = collected_characters;
      path = path.slice(1);
      steps.push({ "type": "object", "key": object_key, "last": false, "next_type": null });
      continue;
    }
    return FAILURE;
  }
  for (let step_index = 0; step_index < steps.length; step_index++) {
    if (step_index === steps.length - 1) {
      let tmp_step = steps[step_index];
      tmp_step["last"] = true;
      steps[step_index] = tmp_step;
    }
    else {
      let tmp_step = steps[step_index];
      tmp_step["next_type"] = steps[step_index + 1]["type"];
      steps[step_index] = tmp_step;
    }
  }
  return steps;
}

function setValueFromPath(context, step, value) {
  if (step.last) {
    context[step.key] = value;
  }

  //TODO: make merge functionality and file suport.

  //check if the context value already exists
  if (context[step.key] === undefined) {
    if (step.type === "object") {
      if (step.next_type === "object") {
        context[step.key] = {};
        return context[step.key];
      }
      if (step.next_type === "array") {
        context[step.key] = [];
        return context[step.key];
      }
    }
    if (step.type === "array") {
      if (step.next_type === "object") {
        context[step.key] = {};
        return context[step.key];
      }
      if (step.next_type === "array") {
        context[step.key] = [];
        return context[step.key];
      }
    }
  }
  else {
    return context[step.key];
  }
}