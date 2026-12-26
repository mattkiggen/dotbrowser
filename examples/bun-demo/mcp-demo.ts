import { mkdirSync, writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { findDotBrowserBin, startTaskBoardApp } from "./app";

const OUTPUT_DIR = resolve(import.meta.dir, "output");

interface JsonRpcMessage {
  jsonrpc: string;
  id?: number;
  result?: Record<string, unknown>;
  error?: { code?: number; message?: string };
}

class McpStdioClient {
  private proc: Bun.Subprocess<"pipe", "pipe", "pipe">;
  private decoder = new TextDecoder();
  private reader: ReadableStreamDefaultReader<Uint8Array>;
  private buffer = "";
  private nextId = 1;

  constructor(bin: string) {
    this.proc = Bun.spawn([bin, "mcp"], {
      stdin: "pipe",
      stdout: "pipe",
      stderr: "pipe",
    });
    this.reader = this.proc.stdout.getReader();
  }

  private async readLine(): Promise<string> {
    while (true) {
      const nl = this.buffer.indexOf("\n");
      if (nl >= 0) {
        const line = this.buffer.slice(0, nl).trim();
        this.buffer = this.buffer.slice(nl + 1);
        if (line) return line;
        continue;
      }
      const { value, done } = await this.reader.read();
      if (done) throw new Error("MCP server closed stdout unexpectedly");
      this.buffer += this.decoder.decode(value, { stream: true });
    }
  }

  notify(method: string, params: Record<string, unknown> = {}): void {
    this.proc.stdin.write(
      JSON.stringify({ jsonrpc: "2.0", method, params }) + "\n"
    );
    this.proc.stdin.flush();
  }

  async request(
    method: string,
    params: Record<string, unknown> = {}
  ): Promise<Record<string, unknown>> {
    const id = this.nextId++;
    this.proc.stdin.write(
      JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n"
    );
    this.proc.stdin.flush();

    while (true) {
      const line = await this.readLine();
      const msg = JSON.parse(line) as JsonRpcMessage;
      if (msg.id !== id) continue;
      if (msg.error) {
        throw new Error(
          `MCP error ${msg.error.code ?? ""}: ${msg.error.message ?? "unknown"}`
        );
      }
      return msg.result ?? {};
    }
  }

  async callTool(
    name: string,
    args: Record<string, unknown> = {}
  ): Promise<{ content: Array<{ type: string; text?: string; data?: string; mimeType?: string }> }> {
    return (await this.request("tools/call", {
      name,
      arguments: args,
    })) as {
      content: Array<{ type: string; text?: string; data?: string; mimeType?: string }>;
    };
  }

  async close(): Promise<void> {
    this.proc.stdin.end();
    this.proc.kill();
    await this.proc.exited;
  }
}

async function main(): Promise<void> {
  mkdirSync(OUTPUT_DIR, { recursive: true });

  const app = startTaskBoardApp();
  const bin = findDotBrowserBin();
  const mcp = new McpStdioClient(bin);

  try {
    const init = await mcp.request("initialize", {
      protocolVersion: "2024-11-05",
      capabilities: {},
      clientInfo: { name: "bun-mcp-demo", version: "1.0.0" },
    });
    mcp.notify("notifications/initialized");

    const toolsList = await mcp.request("tools/list");
    const tools = (toolsList.tools as Array<{ name: string }>) ?? [];
    console.log(
      `MCP initialized (${(init.serverInfo as { name?: string })?.name}), tools: ${tools.length}`
    );

    console.log("\n--- browser_navigate ---");
    const nav = await mcp.callTool("browser_navigate", { url: app.url });
    console.log(nav.content[0]?.text);

    await Bun.sleep(150);

    console.log("\n--- browser_snapshot (initial) ---");
    const snap1 = await mcp.callTool("browser_snapshot", {});
    console.log(snap1.content[0]?.text);

    console.log("\n--- browser_fill + browser_click ---");
    await mcp.callTool("browser_fill", {
      selector: "#task-input",
      value: "Ship DotBrowser via MCP",
    });
    await mcp.callTool("browser_click", { selector: "#add-btn" });
    await Bun.sleep(150);

    console.log("\n--- browser_snapshot (diff: true) ---");
    const snapDiff = await mcp.callTool("browser_snapshot", { diff: true });
    console.log(snapDiff.content[0]?.text);

    console.log("\n--- browser_markdown (mainOnly: true) ---");
    const md = await mcp.callTool("browser_markdown", { mainOnly: true });
    console.log(md.content[0]?.text);

    const shot = await mcp.callTool("browser_screenshot", {});
    const imgBlock = shot.content.find((c) => c.type === "image" && c.data);
    if (imgBlock?.data) {
      const outPath = resolve(OUTPUT_DIR, "mcp-board.png");
      const bytes = Buffer.from(imgBlock.data, "base64");
      writeFileSync(outPath, bytes);
      console.log(`\nSaved MCP screenshot: ${outPath} (${bytes.length} bytes)`);
    } else {
      console.log("\nMCP screenshot result:", shot.content);
    }

    console.log("\nBun backend tasks:", app.getTasks());
  } finally {
    await mcp.close();
    app.stop();
  }
}

await main();
