// Extracts nutrition tables from one or more Woolworths product pages using dotbrowser MCP.
// Usage:
//   bun examples/woolworths-nutrition.ts [url ...]
//   bun examples/woolworths-nutrition.ts --json [url ...]
import { existsSync } from "node:fs";
import { resolve } from "node:path";

const DEFAULT_URLS = [
  "https://www.woolworths.co.za/prod/_/A-6009189566547",
];

const EXACT_TABLE_SELECTOR =
  "#app > div > div > main > div.main-page.ww-brand.ww-brand--woolies-brands > div.product-details.pdp-page.grid--space-y.grid--space-y > div > div.grid--space-y.grid__third--large.product-detail__grid.scroll-content-wrapper > div.grid.grid--space-y.accordion.accordion--chrome > div:nth-child(2) > div > div > table";

const rawArgs = process.argv.slice(2);
const asJson = rawArgs.includes("--json");
const urlArgs = rawArgs.filter((a) => a !== "--json");
const urls = [...new Set(urlArgs.length ? urlArgs : DEFAULT_URLS)];

for (const url of urls) {
  if (!/^https?:\/\//.test(url)) {
    console.error(`Not an http(s) URL: ${url}`);
    process.exit(2);
  }
}

const published = resolve(import.meta.dir, "../src/DotBrowser/bin/Release/net11.0/osx-arm64/publish/dotbrowser");
const bin = process.env.DOTBROWSER_BIN ?? (existsSync(published) ? published : Bun.which("dotbrowser"));
if (!bin) {
  console.error("Cannot find dotbrowser. Run `make publish` or set DOTBROWSER_BIN.");
  process.exit(2);
}

interface JsonRpcResponse {
  id?: number;
  result?: { content?: Array<{ type: string; text?: string }> };
  error?: { code?: number; message?: string };
}

class McpClient {
  private proc: ReturnType<typeof Bun.spawn<"pipe", "pipe", "pipe">>;
  private nextId = 1;
  private pending = new Map<number, { resolve: (r: JsonRpcResponse) => void; reject: (e: Error) => void }>();
  private closed = false;
  private readerDone: Promise<void>;

  constructor(binaryPath: string) {
    this.proc = Bun.spawn([binaryPath, "mcp"], {
      stdin: "pipe",
      stdout: "pipe",
      stderr: "pipe",
    });
    this.readerDone = this.readLoop();
  }

  private async readLoop() {
    const decoder = new TextDecoder();
    const reader = this.proc.stdout.getReader();
    let buffer = "";
    try {
      while (true) {
        const { value, done } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });
        let nl: number;
        while ((nl = buffer.indexOf("\n")) !== -1) {
          const line = buffer.slice(0, nl).trim();
          buffer = buffer.slice(nl + 1);
          if (!line) continue;
          let msg: JsonRpcResponse;
          try {
            msg = JSON.parse(line);
          } catch {
            continue;
          }
          if (typeof msg.id === "number") {
            const entry = this.pending.get(msg.id);
            if (entry) {
              this.pending.delete(msg.id);
              entry.resolve(msg);
            }
          }
        }
      }
    } finally {
      reader.releaseLock();
      const err = new Error("dotbrowser mcp process exited unexpectedly");
      for (const entry of this.pending.values()) entry.reject(err);
      this.pending.clear();
    }
  }

  call(method: string, params?: Record<string, unknown>): Promise<JsonRpcResponse> {
    if (this.closed) return Promise.reject(new Error("MCP client is closed"));
    const id = this.nextId++;
    const payload = JSON.stringify({ jsonrpc: "2.0", id, method, ...(params !== undefined ? { params } : {}) }) + "\n";
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.proc.stdin.write(payload);
      this.proc.stdin.flush();
    });
  }

  async init() {
    await this.call("initialize", {
      protocolVersion: "2024-11-05",
      capabilities: {},
      clientInfo: { name: "woolworths-nutrition", version: "1.0" },
    });
  }

  async tool(name: string, args: Record<string, unknown> = {}): Promise<string> {
    const res = await this.call("tools/call", { name, arguments: args });
    if (res.error) throw new Error(res.error.message ?? `MCP error ${res.error.code}`);
    return (res.result?.content ?? [])
      .filter((c) => c.type === "text")
      .map((c) => c.text ?? "")
      .join("\n");
  }

  async close() {
    this.closed = true;
    try {
      this.proc.stdin.end();
    } catch {}
    try {
      this.proc.kill();
    } catch {}
    await this.readerDone.catch(() => {});
  }
}

interface NutritionResult {
  url: string;
  title: string;
  found: boolean;
  headers: string[];
  rows: string[][];
  elapsedMs: number;
  error?: string;
}

function formatTable(headers: string[], rows: string[][]): string {
  const allRows = headers.length ? [headers, ...rows] : rows;
  if (!allRows.length) return "(empty table)";
  const colCount = Math.max(...allRows.map((r) => r.length));
  const widths = Array.from({ length: colCount }, (_, i) =>
    Math.max(...allRows.map((r) => (r[i] ?? "").length)),
  );
  const padRow = (r: string[]) =>
    "| " + widths.map((w, i) => (r[i] ?? "").padEnd(w)).join(" | ") + " |";
  const sep = "| " + widths.map((w) => "-".repeat(w)).join(" | ") + " |";
  if (headers.length) {
    return [padRow(headers), sep, ...rows.map(padRow)].join("\n");
  }
  return allRows.map(padRow).join("\n");
}

const client = new McpClient(bin);
const results: NutritionResult[] = [];

try {
  await client.init();

  for (const url of urls) {
    const start = performance.now();
    try {
      await client.tool("browser_navigate", { url });

      // Find the Nutritional information accordion toggle selector dynamically.
      const toggleJson = await client.tool("browser_eval", {
        script: `(() => {
          const toggles = Array.from(document.querySelectorAll('[data-acindex]'));
          const match = toggles.find(el => /nutritional/i.test(el.textContent || ''));
          if (match) return JSON.stringify('[data-acindex="' + match.getAttribute('data-acindex') + '"]');
          if (toggles.length > 1) return JSON.stringify('[data-acindex="1"]');
          return JSON.stringify(null);
        })()`,
      });

      const toggleSelector: string | null = JSON.parse(toggleJson);
      if (toggleSelector) {
        await client.tool("browser_click", { selector: toggleSelector });
      }

      // Extract using the exact selector first, then fall back to the accordion table.
      const extractJson = await client.tool("browser_eval", {
        script: `(() => {
          const title = document.title || '';
          const exact = document.querySelector(${JSON.stringify(EXACT_TABLE_SELECTOR)});
          let table = exact;
          if (!table && ${JSON.stringify(toggleSelector)}) {
            const toggle = document.querySelector(${JSON.stringify(toggleSelector)});
            const parent = toggle && toggle.parentElement;
            if (parent) table = parent.querySelector('table');
          }
          if (!table) {
            table = document.querySelector('.accordion table');
          }
          if (!table) {
            return JSON.stringify({ title, found: false, headers: [], rows: [] });
          }
          const trs = Array.from(table.querySelectorAll('tr')).map(tr =>
            Array.from(tr.querySelectorAll('th,td')).map(c => (c.textContent || '').trim())
          ).filter(r => r.some(Boolean));
          const headers = trs.length > 0 ? trs[0] : [];
          const rows = trs.length > 1 ? trs.slice(1) : [];
          return JSON.stringify({ title, found: true, headers, rows });
        })()`,
      });

      const parsed = JSON.parse(extractJson) as {
        title: string;
        found: boolean;
        headers: string[];
        rows: string[][];
      };

      results.push({
        url,
        title: parsed.title,
        found: parsed.found,
        headers: parsed.headers,
        rows: parsed.rows,
        elapsedMs: Math.round(performance.now() - start),
      });
    } catch (err) {
      results.push({
        url,
        title: "",
        found: false,
        headers: [],
        rows: [],
        elapsedMs: Math.round(performance.now() - start),
        error: err instanceof Error ? err.message : String(err),
      });
    }
  }
} finally {
  await client.close();
}

if (asJson) {
  console.log(JSON.stringify(results, null, 2));
} else {
  for (const r of results) {
    console.log(`\n=== ${r.title || r.url} (${r.elapsedMs}ms) ===`);
    console.log(r.url);
    if (r.error) {
      console.log(`ERROR: ${r.error}`);
    } else if (!r.found) {
      console.log("No nutrition table found.");
    } else {
      console.log(`Rows: ${r.rows.length + (r.headers.length ? 1 : 0)}`);
      console.log(formatTable(r.headers, r.rows));
    }
  }
}

if (results.some((r) => r.error)) {
  process.exit(1);
}
