# DotBrowser

Zero-dependency, NativeAOT headless browser written in pure C# (.NET 11).

> **Note:** This project is an experiment to test .NET 11 capabilities (including NativeAOT compilation with zero external dependencies). The CLI API was based on [blood-browser](https://github.com/context-dot-dev/blood-browser).

Includes an HTML5 parser, CSS engine (selectors, cascade, `calc()`, Grid, `position`, `z-index`, `float`, `box-shadow`, `linear-gradient`), layout engine, software rasterizer, pure-C# image decoders (PNG/BMP/JPEG/SVG), PDF 1.4 writer with embedded images, embedded ES6+ JavaScript engine (`DotJS` with `async`/`await`, timers, Web APIs, observers, persistent storage), Markdown/readability & diffable accessibility extraction, plus Chrome DevTools Protocol (CDP), W3C WebDriver, and MCP (stdio + Streamable HTTP) servers.

## CLI

```bash
# Fetch & convert
dotbrowser fetch https://example.com --markdown --main-only
dotbrowser markdown https://example.com --main-only -o page.md
dotbrowser html https://example.com --no-js
dotbrowser text https://example.com
dotbrowser links https://example.com --json
dotbrowser snapshot https://example.com --interactive
dotbrowser snapshot https://example.com --diff

# Structured extraction & JS eval
dotbrowser extract https://example.com --spec '{"title":"h1","links":{"selector":"a","all":true,"attr":"href"}}'
dotbrowser eval https://example.com "document.title"

# Rendering & TLS inspection
dotbrowser screenshot https://example.com -o out.png --full-page --viewport 1280x720
dotbrowser pdf https://example.com -o out.pdf --viewport 1280x720
dotbrowser tls https://example.com --json

# Protocol servers (optional HTTPS/WSS + bearer token auth)
dotbrowser serve --cdp --webdriver --port 9222 --wd-port 4444 --host 127.0.0.1
dotbrowser serve --cdp --tls-self-signed --auth-token secret --port 9222
dotbrowser mcp --viewport 1280x720
dotbrowser mcp --http --port 3000 --host 127.0.0.1 --tls-self-signed --auth-token secret
```

### Flags

- Common: `--js`, `--no-js`, `--viewport WxH`, `--header "K: V"`, `--timeout ms`, `-o file`
- Extraction: `--main-only` (on `markdown`/`fetch`), `--diff` (on `snapshot`), `--interactive`, `--json`
- Storage state: `--storage-state state.json` (Playwright-compatible cookies + per-origin `localStorage`; loaded on start and saved on exit)
- Security & network hardening:
  - `--proxy http://127.0.0.1:8080`
  - `--block-private-ips` (blocks loopback, RFC1918, and link-local/metadata IPs including after redirects)
  - `--allow-file-urls` / `--no-file-urls` (`serve` and `mcp` default to `--no-file-urls`; direct CLI fetch defaults to allowing `file://`)
  - `--block-resources image,stylesheet,font` (`image`, `stylesheet`, `script`, `font`, `media`)
- Outbound TLS & HTTPS:
  - `--ignore-https-errors` / `--insecure` / `-k`
  - `--https-only` (upgrade all `http://` requests to `https://`)
  - `--ca-cert <pem>` (custom root CA bundle), `--pin-cert <sha256>` (certificate pinning), `--check-revocation`
  - `--client-cert <file>` / `--client-key <file>` / `--client-cert-password <pw>` (mTLS)
  - `--allow-mixed-content` (active mixed content is blocked by default on `https://` pages)
- Inbound Server TLS & Auth (`serve`, `mcp --http`):
  - `--tls-self-signed` (generates in-memory ECDSA P-256 cert with SANs for `localhost`, `127.0.0.1`, `::1`, and `--host`)
  - `--tls-cert <file>` / `--tls-key <file>` / `--tls-password <pw>` (PEM or PFX/P12)
  - `--auth-token <token>` (enforced via `Authorization: Bearer`, `X-DotBrowser-Token`, or `?token=`)
  - Automatic `Host` header DNS-rebinding & WebSocket `Origin` validation on loopback binds

## CDP (Playwright / Puppeteer)

```bash
dotbrowser serve --cdp --port 9222
```

Discovery endpoints: `/json/version`, `/json/list`, `/json/new`, `/json/close/{id}`, `/json/activate/{id}`, `/json/protocol`.

Supports isolated browser contexts (`Target.createBrowserContext`, `disposeBrowserContext`, `getBrowserContexts`), `Runtime` `RemoteObject` handles (`executionContextCreated`, `getProperties`, `callFunctionOn` with `objectId`, `releaseObject`, `releaseObjectGroup`), `DOM` node resolution (`resolveNode`, `requestNode`, `describeNode`, `scrollIntoViewIfNeeded`, `setNodeValue`, `removeNode`), `Page` lifecycle events (`frameAttached`, `frameStartedLoading`, `frameNavigated`, `lifecycleEvent`, `frameStoppedLoading`), and request interception (`Fetch.enable`, `requestPaused`, `continueRequest`, `failRequest`, `fulfillRequest`).

```js
import { chromium } from 'playwright';
const browser = await chromium.connectOverCDP('http://127.0.0.1:9222');
const page = browser.contexts()[0].pages()[0];
await page.goto('https://example.com');
console.log(await page.title());
```

## WebDriver (Selenium)

```bash
dotbrowser serve --webdriver --wd-port 4444
```

```python
from selenium import webdriver
options = webdriver.ChromeOptions()
driver = webdriver.Remote(command_executor="http://127.0.0.1:4444", options=options)
driver.get("https://example.com")
print(driver.title)
driver.quit()
```

## MCP Server (AI Agents)

### Stdio Mode

```json
{
  "mcpServers": {
    "dotbrowser": {
      "command": "/path/to/dotbrowser",
      "args": ["mcp"]
    }
  }
}
```

### Streamable HTTP Mode

```bash
dotbrowser mcp --http --port 3000 --host 127.0.0.1
```

- `POST /mcp`: JSON-RPC 2.0 endpoint
- `GET /health`: health check (`status`, `name`, `version`, `tools`)

### Exposed Tools (26)

`browser_navigate`, `browser_snapshot` (supports `interactive`, `diff`), `browser_markdown` (supports `mainOnly`), `browser_html`, `browser_text`, `browser_links`, `browser_click`, `browser_fill`, `browser_select`, `browser_eval`, `browser_screenshot`, `browser_pdf`, `browser_extract`, `browser_back`, `browser_forward`, `browser_reload`, `browser_tabs`, `browser_console`, `browser_wait`, `browser_press_key`, `browser_hover`, `browser_scroll`, `browser_cookies`, `browser_network`, `browser_set_viewport`, `browser_tls`.

## Build & NativeAOT Publish

```bash
dotnet build -c Release
dotnet test
dotnet publish src/DotBrowser/DotBrowser.csproj -c Release -r osx-arm64
```

Output binary: `src/DotBrowser/bin/Release/net11.0/osx-arm64/publish/dotbrowser`.

## Architecture

- `src/DotBrowser.Core`: DOM, CSS, Layout, Rendering (ImageDecoder/PNG/PDF), JavaScript (`DotJS`), Extraction, Network, Browser. Zero NuGet packages.
- `src/DotBrowser.Protocols`: Raw HTTP/1.1 + RFC 6455 WebSocket, CDP, W3C WebDriver, MCP stdio & HTTP server. Zero NuGet packages.
- `src/DotBrowser`: CLI executable (NativeAOT).
- `tests/DotBrowser.Tests`: xUnit test suite.
