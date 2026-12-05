# Pilot5 desktop UI checks

Run from the repository root (Node.js 24, Microsoft Edge or FOLDERLENS_BROWSER):

    npm --prefix web ci
    npm --prefix web run build:desktop
    node --test tests/Pilot5UI/protocol.test.mjs tests/Pilot5UI/browser.e2e.mjs

Tests run on the production desktop entry. Chromium loads only locally built
assets through a route fixture. The WebView port is simulated for reply timing
and malformed payloads. No live endpoints, credentials or Windows actions are
used here; native EXE acceptance is separate.
