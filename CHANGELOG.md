# Changelog

Notable changes to the project are recorded here. Release version numbers have not been adopted yet; historical entries use dates where they were available.

## \[Unreleased]

### Added

* Documented the `--no-sync`, `--offline`, and `--no-logs` debug flags in [the debug flags guide](oaiResponsesAvalonia/docs/debug-flags.md).
* Added a thorough guide to Proton Drive conversation-continuity sync workflows, limitations, conflicts, and recovery paths.
* Added a Developer Tools function for running .NET project and solution tests with `dotnet test`.
* Added `svgpng` for rendering static SVG markup to a transparent PNG, and `svgwebp` for generating animated WebP from SVG frames. Embedded SVG data-URI images are rasterized in memory, with per-render diagnostics saved for troubleshooting.
* Added web development tools for local vnu validation of HTML, CSS, and SVG files; Node.js syntax checking of JavaScript files; and on-demand static project preview in an Avalonia `NativeWebView` window. Preview serves workspace files read-only on loopback and does not publish them or run a development server.
* Added configuration and discovery for known web tools (Linkinator, Lychee, W3C Link Checker, vnu, and Node.js), including executable paths, enable switches, a tool test action, and link-checker priority. Added AI-assisted project link checking with professional checker adapters and a clearly labelled limited local fallback.
* Reorganized Web Tools settings by capability (HTML/CSS/SVG validators, JavaScript syntax checker, and link checker), with path/version status and command templates. The Environment Report now summarizes web-development capabilities, executed tool commands appear in activity details, and the AI can request bounded `--help` output for configured known tools.
* Added user-approved SHA-256 fingerprint pins for external web tools, stored through Ktsu Credential Cache (Windows credential store/Linux libsecret). Web Tools settings require explicit approval before testing/running tools, and AI tool operations block if the approved file/package has changed. Launcher scripts (`.sh`, and Windows `.bat`/`.cmd`) fingerprint regular files in their containing directory; standalone executables fingerprint the selected file. Dependencies outside a launcher directory are not covered.

### Changed

* Moved web-tool configuration into a dedicated Web Development Tools window, opened by a button beneath Proton Sync in File > Settings.
* Updated `svgpng` and `svgwebp` to accept unquoted SVG markup after `--svg-raw` as literal payload. Shell-operator validation now applies only before that marker, preserving SVG content such as XML quotes, apostrophes, `\&amp;`, and semicolons; AI tool instructions recommend this form.
* Renamed the Available Tools option to **AI Image Editing**, added an explanatory tooltip, and documented the tool's behavior and boundaries in [the Responses tools guide](oaiResponsesAvalonia/docs/responses-tools.md).
* Rewrote the project README to describe the application and its current capabilities.
* Clarified the product direction around cross-platform project development and the OpenAI Responses API.

## Project history

### 

### 2026-12-09

* svgpng and svgwebp. Create still from sv to png, and create an animated webp from svg-animation.

### 2026-11-25

* Added wepb- animation support. Simple preview, create and edit

### 2026-11-13

* Improved the terminal `preview -o` image inspector with faster viewport-sized rendering, responsive loading, and detailed zoom.

### 2026-11-01

* Added Image-gallery, and some regular, usefull functions like cropping and resizing using ImageSharp. Supports PNG,JPEG,WEBP,BMP and ICO.

### 2026-10-27

* Added integrated terminal diagnostics and constrained developer tools for local .NET workspace workflows, including project creation, builds, and process management.

### 2026-10-11

* Reached a working cross-platform Avalonia build tested on Linux and Windows.

### 2025-11-12

* Added video creation capabilities.

### 2024-05-20

* Added vision support using the Azure OpenAI API.

### 2023-11-07

* Initial project commit: a WPF application using the OpenAI API.

