# DotBrowser

Zero-dependency, NativeAOT headless browser written in pure C# (.NET 11).

Includes an HTML5 parser, CSS selector/cascade engine, layout engine, software rasterizer, PNG encoder, PDF 1.4 writer, embedded ES6+ JavaScript engine (`DotJS`), Markdown & accessibility tree extraction, plus Chrome DevTools Protocol (CDP), W3C WebDriver, and MCP servers.

## CLI

```bash
# Fetch & convert
dotbrowser fetch https://example.com --markdown
dotbrowser markdown https://example.com -o page.md
dotbrowser html https://example.com --no-js
dotbrowser text https://example.com
dotbrowser links https://example.com --json
dotbrowser snapshot https://example.com --interactive

# Structured extraction & JS eval
dotbrowser extract https://example.com --spec '{"title":"h1","links":{"selector":"a","all":true,"attr":"href"}}'
dotbrowser eval https://example.com "document.title"

# Rendering
dotbrowser screenshot https://example.com -o out.png --full-page --viewport 1280x720
dotbrowser pdf https://example.com -o out.pdf --viewport 1280x720

# Protocol servers
dotbrowser serve --cdp --webdriver --port 9222 --wd-port 4444 --host 127.0.0.1
dotbrowser mcp --viewport 1280x720
```

Common flags: `--js`, `--no-js`, `--viewport WxH`, `--header "K: V"`, `--timeout ms`, `-o file`.

## CDP (Playwright / Puppeteer)

Start the CDP server:

```bash
dotbrowser serve --cdp --port 9222
```

Discovery endpoints: `/json/version`, `/json/list`, `/json/new`, `/json/close/{id}`, `/json/activate/{id}`, `/json/protocol`.

Connect with Playwright:

```js
import { chromium } from 'playwright';
const browser = await chromium.connectOverCDP('http://127.0.0.1:9222');
const page = browser.contexts()[0].pages()[0];
await page.goto('https://example.com');
console.log(await page.title());
```

## WebDriver (Selenium)

Start the W3C WebDriver server:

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

Add to your MCP client config:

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

Exposed tools (18): `browser_navigate`, `browser_snapshot`, `browser_markdown`, `browser_html`, `browser_text`, `browser_links`, `browser_click`, `browser_fill`, `browser_select`, `browser_eval`, `browser_screenshot`, `browser_pdf`, `browser_extract`, `browser_back`, `browser_forward`, `browser_reload`, `browser_tabs`, `browser_console`.

## Build & NativeAOT Publish

```bash
dotnet build -c Release
dotnet test
dotnet publish src/DotBrowser/DotBrowser.csproj -c Release -r osx-arm64
```

Output binary: `src/DotBrowser/bin/Release/net11.0/osx-arm64/publish/dotbrowser`.

## Architecture

- `src/DotBrowser.Core`: DOM, CSS, Layout, Rendering (PNG/PDF), JavaScript (`DotJS`), Extraction, Network, Browser. Zero NuGet packages.
- `src/DotBrowser.Protocols`: Raw HTTP/1.1 + RFC 6455 WebSocket, CDP, W3C WebDriver, MCP stdio server. Zero NuGet packages.
- `src/DotBrowser`: CLI executable (NativeAOT).
- `tests/DotBrowser.Tests`: xUnit test suite.
