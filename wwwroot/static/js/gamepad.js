const Gamepad = {
  buttons: {},
  axes: {},
  heldDirection: {
    up: 0,
    down: 0,
    left: 0,
    right: 0
  },

  init: function () {
    // Steam's browser shows a page no pads, so the Decky plugin passes the buttons on through
    // remote(). Its page is told apart by the id in its title, which a reload has to keep.
    const decky = new URLSearchParams(location.search).get('decky');
    if (decky !== null) sessionStorage.setItem('decky', decky);
    if (sessionStorage.getItem('decky') !== null) {
      document.title = `RePlays (Decky ${sessionStorage.getItem('decky')})`;
      document.documentElement.toggleAttribute('data-decky', true);
    }

    navigator.getGamepads();

    window.addEventListener("gamepadconnected", (e) => {
      this.connectGamepad(e.gamepad);
    });

    window.addEventListener("gamepaddisconnected", (e) => {
      this.disconnectGamepad(e.gamepad);
    });

    setInterval(() => {
      this.pollGamepadState();
    }, 50);
  },

  connectGamepad: function (gamepad) {
    console.log(`Gamepad connected: ${gamepad.id}, mapping: ${gamepad.mapping}`);
    this.buttons = {};
    this.axes = {};
  },

  disconnectGamepad: function (gamepad) {
    console.log(`Gamepad disconnected: ${gamepad.id}`);
  },

  pollGamepadState: function () {
    const gamepads = navigator.getGamepads();
    gamepads.forEach((gamepad) => {
      if (gamepad && gamepad.mapping === "standard") {
        gamepad.buttons.forEach((button, index) => {
          if (button.pressed) {
            this.buttonPressed(index);
          } else {
            this.buttonUnpressed(index);
          }
        });

        gamepad.axes.forEach((axis, index) => {
          this.axes[index] = axis;
          this.axisChanged(index, axis);
        });
      }
    });
  },

  // A button of a pad this page cannot see, by its index on a standard pad. Says whether the
  // press did anything, which for B is whether there was something to go back from.
  remote: function (buttonIndex, pressed, repeat) {
    if (!pressed) {
      this.buttonUnpressed(buttonIndex);
      return true;
    }
    const direction = { 12: 'up', 13: 'down', 14: 'left', 15: 'right' }[buttonIndex];
    if (repeat) {
      if (direction !== undefined && !this.binding()) this.move(direction);
      return true;
    }
    this.buttons[buttonIndex] = false;
    return this.buttonPressed(buttonIndex) !== false;
  },

  // A pad is a cursorless input, so it takes the page out of pointer mode; see setInputMode.
  noteInput: function () {
    setInputMode('pad');
  },

  // A direction moves the focus, except in the player, which has nothing to move it between and
  // seeks or turns the volume instead (see playerControl in video_editor.js).
  move: function (direction) {
    if (!stepperControl(direction) && !photoControl(direction) && !playerControl(direction)) SpatialNavigation.move(direction);
  },

  // A keybind that is listening has the focus: the app reads the pad itself for the buttons to
  // bind, so they do nothing here.
  binding: function () {
    return document.activeElement?.dataset?.listening !== undefined;
  },

  buttonPressed: function (buttonIndex) {
    if (this.binding()) {
      this.buttons[buttonIndex] = true;
      return;
    }
    if (this.buttons[buttonIndex] === true) {
      switch (buttonIndex) {
        case 12:
          this.heldDirection.up++;
          if (this.heldDirection.up > 15) {
            this.move('up');
            this.heldDirection.up -= 2;
          }
          break;
        case 13:
          this.heldDirection.down++;
          if (this.heldDirection.down > 15) {
            this.move('down');
            this.heldDirection.down -= 2;
          }
          break;
        case 14:
          this.heldDirection.left++;
          if (this.heldDirection.left > 15) {
            this.move('left');
            this.heldDirection.left -= 2;
          }
          break;
        case 15:
          this.heldDirection.right++;
          if (this.heldDirection.right > 15) {
            this.move('right');
            this.heldDirection.right -= 2;
          }
          break;  
      }
      return;
    }
    this.buttons[buttonIndex] = true;
    this.noteInput();

    // The photo viewer has the pad to itself while it is up: the shoulders browse, X and Y or
    // the triggers zoom, - shows the picture in its folder, + deletes it, and A does nothing.
    const inViewer = photoControl({ 2: 'zoomOut', 3: 'zoomIn', 4: 'previous', 5: 'next', 6: 'zoomOut', 7: 'zoomIn', 8: 'show', 9: 'delete' }[buttonIndex]);
    if (inViewer && buttonIndex !== 1 && buttonIndex < 12) return;

    // The player has the pad to itself while it is up: Y, X, the shoulders and the triggers are
    // its own, and A opens its options. Only B and the directions go on from here.
    const inPlayer = playerControl({ 0: 'options', 2: 'bookmark', 3: 'play', 4: 'previous', 5: 'next', 6: 'frameBack', 7: 'frameForward' }[buttonIndex]);
    if (inPlayer && buttonIndex !== 1 && buttonIndex < 12) return;
    if (!inPlayer && (!document.hasFocus() || document.activeElement === document.body)) SpatialNavigation.focus();

    switch (buttonIndex) {
      case 0:
        // confirm: activate whatever is focused, the same way Enter/Space does on a keyboard
        console.log(`Button A pressed`);
        // a number field has nothing to activate, and a pad cannot type in it: it gets a stepper
        if (document.activeElement !== null && !stepperOpened(document.activeElement)) document.activeElement.click();
        break;
      case 1:
        // cancel: the pad's counterpart to Escape
        console.log(`Button B pressed`);
        return goBack();
      case 2:
      case 3:
      case 9:
        // X, Y and + (start) act on the video card that has the focus
        videoAction({ 2: 'select', 3: 'filter', 9: 'options' }[buttonIndex], 'pad');
        break;
      case 12:
        console.log(`Button DPAD UP pressed`);
        this.move('up');
        break;
      case 13:
        console.log(`Button DPAD DOWN pressed`);
        this.move('down');
        break;
      case 14:
        console.log(`Button DPAD LEFT pressed`);
        this.move('left');
        break;
      case 15:
        console.log(`Button DPAD RIGHT pressed`);
        this.move('right');
        break;
      default:
        console.log(`Button ${buttonIndex} pressed`);
        break;
    }
  },

  buttonUnpressed: function (buttonIndex) {
    if (this.buttons[buttonIndex] === false) return;
    this.buttons[buttonIndex] = false;

    switch (buttonIndex) {
      case 12:
        console.log(`Button DPAD UP released`);
        this.heldDirection.up = 0;
        break;
      case 13:
        console.log(`Button DPAD DOWN released`);
        this.heldDirection.down = 0;
        break;
      case 14:
        console.log(`Button DPAD LEFT released`);
        this.heldDirection.left = 0;
        break;
      case 15:
        console.log(`Button DPAD RIGHT released`);
        this.heldDirection.right = 0;
        break;
      default:
        console.log(`Button ${buttonIndex} released`);
        break;
    }
  },

  axisChanged: function (axisIndex, value) {
    let isDeadzone = value === 0 || Math.abs(value).toString().startsWith("0.000");
    if (!isDeadzone) this.noteInput();
		switch (axisIndex) {
      case 0:
        if (!isDeadzone) {
          console.log(`Left stick X-axis: ${value}`);
          if (value <= -0.5) this.move('left');
          if (value >= 0.5) this.move('right');
        }
        break;
      case 1:
        if (!isDeadzone) {
          console.log(`Left stick Y-axis: ${value}`);
          if (value <= -0.5) this.move('up');
          if (value >= 0.5) this.move('down');
        }
        break;
      case 2:
        if (!isDeadzone) {
          console.log(`Right stick X-axis: ${value}`);
        }
        break;
      case 3:
        if (!isDeadzone) {
          console.log(`Right stick Y-axis: ${value}`);
        }
        break;
      default:
        if (!isDeadzone) {
          console.log(`Axis ${axisIndex}: ${value}`);
        }
        break;
		}
	},
};

window.Gamepad = Gamepad;