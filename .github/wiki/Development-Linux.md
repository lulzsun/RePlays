The following instructions are currently work-in-progress, feel free to make a pull request with changes to this page located [here](https://github.com/lulzsun/RePlays/blob/main/.github/wiki/Development-Linux.md).

# Install

This guide will be written for Arch based Linux distros. Feel free to add sections for other specific Linux distros.

You need the following packages for both runtime and development:

```bash
$ sudo pacman -Syu dotnet-runtime dotnet-sdk gtk3 webkit2gtk gst-libav libayatana-appindicator ffmpeg
```

`ffmpeg` and `ffprobe` are used for thumbnails, clips and compression, and are looked for on the `PATH`.

# IDE

This development guide will be tailored for VSCode, but feel free to follow along with your favorite code editor.

It is recommended to use VSCode, as plugins and project files are setup to be used with it.

# Debug

Start debugging by pressing F5 on any `.cs` file. This will launch RePlays, interface included: it is part of the C# project (Razor components in `Classes/RazorTemplates/`, and scripts, styles and translations in `wwwroot/static/`), with nothing to install or build for it separately.
