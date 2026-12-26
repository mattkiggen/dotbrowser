import { mkdirSync, writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { findDotBrowserBin, startTaskBoardApp } from "./app";
import { CdpClient } from "./cdp-client";

const OUTPUT_DIR = resolve(import.meta.dir, "output");
const CDP_HOST = "127.0.0.1";

function findFreePort(): number {
  const listener = Bun.listen({
    hostname: CDP_HOST,
    port: 0,
    socket: { data() {} },
  });
  const port = listener.port;
  listener.stop(true);
  return port;
}

async function waitForCdp(baseUrl: string, timeoutMs = 10_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try {
      const res = await fetch(`${baseUrl}/json/version`);
      if (res.ok) return;
    } catch {
      // retry until ready
    }
    await Bun.sleep(50);
  }
  throw new Error(`Timed out waiting for DotBrowser CDP at ${baseUrl}`);
}

async function evalValue<T = unknown>(
  cdp: CdpClient,
  sessionId: string,
  expression: string
): Promise<T> {
  const res = await cdp.send<{
    result?: { value?: T; description?: string; type?: string };
    exceptionDetails?: { text?: string };
  }>(
    "Runtime.evaluate",
    { expression, returnByValue: true, awaitPromise: true },
    sessionId
  );
  if (res.exceptionDetails) {
    throw new Error(`JS error: ${res.exceptionDetails.text ?? "exception"}`);
  }
  return res.result?.value as T;
}

async function main(): Promise<void> {
  mkdirSync(OUTPUT_DIR, { recursive: true });

  const app = startTaskBoardApp();
  const cdpPort = findFreePort();
  const cdpUrl = `http://${CDP_HOST}:${cdpPort}`;
  const bin = findDotBrowserBin();

  const proc = Bun.spawn(
    [bin, "serve", "--cdp", "--host", CDP_HOST, "--port", String(cdpPort)],
    { stdout: "pipe", stderr: "pipe" }
  );

  let cdp: CdpClient | undefined;
  try {
    await waitForCdp(cdpUrl);
    cdp = await CdpClient.connect(cdpUrl);

    console.log("Connected to:", cdp.version.Browser, "via", cdpUrl);
    console.log("Bun Task Board:", app.url);

    const target = cdp.targets[0];
    if (!target) throw new Error("No initial page target available");

    const { sessionId } = await cdp.send<{ sessionId: string }>(
      "Target.attachToTarget",
      { targetId: target.id, flatten: true }
    );

    await cdp.send("Page.enable", {}, sessionId);
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("DOM.enable", {}, sessionId);
    await cdp.send(
      "Fetch.enable",
      { patterns: [{ urlPattern: "*api/banner*" }] },
      sessionId
    );

    let interceptedCount = 0;
    cdp.on("Fetch.requestPaused", async (params, sid) => {
      const requestId = String(params.requestId);
      interceptedCount++;
      const bodyJson = JSON.stringify({
        banner: "Intercepted live by Bun over CDP!",
      });
      await cdp!.send(
        "Fetch.fulfillRequest",
        {
          requestId,
          responseCode: 200,
          responseHeaders: [
            { name: "Content-Type", value: "application/json" },
          ],
          body: Buffer.from(bodyJson).toString("base64"),
        },
        sid ?? sessionId
      );
    });

    const loaded = cdp.once("Page.loadEventFired", (_p, sid) => sid === sessionId);
    await cdp.send("Page.navigate", { url: app.url }, sessionId);
    await loaded;
    await Bun.sleep(150);

    // Inspect banner using DOM.getDocument -> DOM.querySelector -> DOM.resolveNode -> Runtime.callFunctionOn
    const { root } = await cdp.send<{ root: { nodeId: number } }>(
      "DOM.getDocument",
      {},
      sessionId
    );
    const { nodeId: bannerNodeId } = await cdp.send<{ nodeId: number }>(
      "DOM.querySelector",
      { nodeId: root.nodeId, selector: "#banner" },
      sessionId
    );
    const { object: bannerObj } = await cdp.send<{
      object: { objectId: string };
    }>("DOM.resolveNode", { nodeId: bannerNodeId }, sessionId);
    const bannerCall = await cdp.send<{ result: { value: string } }>(
      "Runtime.callFunctionOn",
      {
        objectId: bannerObj.objectId,
        functionDeclaration: "function() { return this.textContent; }",
        returnByValue: true,
      },
      sessionId
    );
    console.log("Banner in DOM:", bannerCall.result.value);
    console.log("Fetch requests intercepted:", interceptedCount);

    // Add two new tasks through the live form
    for (const taskTitle of [
      "Intercept /api/banner via CDP Fetch",
      "Capture PNG & PDF from NativeAOT",
    ]) {
      await evalValue(
        cdp,
        sessionId,
        `(async () => {
          const input = document.getElementById("task-input");
          input.value = ${JSON.stringify(taskTitle)};
          document.getElementById("add-form").dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
        })()`
      );
      await Bun.sleep(120);
    }

    // Toggle task #2 completed
    await evalValue(
      cdp,
      sessionId,
      `document.querySelector('[data-toggle-id="2"]').click()`
    );
    await Bun.sleep(120);

    const visits = await evalValue<string>(
      cdp,
      sessionId,
      `localStorage.getItem("dotbrowser_demo_visits")`
    );
    const stats = await evalValue<{ total: string; done: string }>(
      cdp,
      sessionId,
      `({ total: document.getElementById("stat-total").textContent, done: document.getElementById("stat-done").textContent })`
    );

    console.log("DOM stats:", stats, "| localStorage visits:", visits);
    console.log("Bun backend tasks:", app.getTasks());

    // Capture full-page screenshot (PNG)
    const shot = await cdp.send<{ data: string }>(
      "Page.captureScreenshot",
      { format: "png", captureBeyondViewport: true },
      sessionId
    );
    const pngBytes = Buffer.from(shot.data, "base64");
    const pngPath = resolve(OUTPUT_DIR, "board.png");
    writeFileSync(pngPath, pngBytes);

    const isPng =
      pngBytes.length >= 8 &&
      pngBytes[0] === 0x89 &&
      pngBytes[1] === 0x50 &&
      pngBytes[2] === 0x4e &&
      pngBytes[3] === 0x47;
    console.log(`Saved screenshot: ${pngPath} (${pngBytes.length} bytes, validPNG=${isPng})`);

    // Capture PDF
    const pdf = await cdp.send<{ data: string }>(
      "Page.printToPDF",
      {},
      sessionId
    );
    const pdfBytes = Buffer.from(pdf.data, "base64");
    const pdfPath = resolve(OUTPUT_DIR, "board.pdf");
    writeFileSync(pdfPath, pdfBytes);

    const isPdf = pdfBytes.subarray(0, 8).toString("ascii").startsWith("%PDF-1.4");
    console.log(`Saved PDF: ${pdfPath} (${pdfBytes.length} bytes, validPDF=${isPdf})`);
  } finally {
    cdp?.close();
    proc.kill();
    await proc.exited;
    app.stop();
  }
}

await main();
