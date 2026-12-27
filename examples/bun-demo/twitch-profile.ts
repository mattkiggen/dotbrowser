import { writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { findDotBrowserBin } from "./app";
import { CdpClient } from "./cdp-client";

const CDP_HOST = "127.0.0.1";
const CHROME_UA =
  "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

interface CliArgs {
  username: string;
  json: boolean;
  runPageJs: boolean;
  screenshotPath?: string;
}

interface RawPageData {
  finalUrl: string;
  pageTitle: string;
  canonicalUrl: string;
  heading: string;
  description: string;
  og: Record<string, string>;
  twitter: Record<string, string>;
  jsonLd: unknown[];
}

interface TwitchVideo {
  title: string;
  url: string | null;
  description: string | null;
  uploadDate: string | null;
  duration: string | null;
  views: number | null;
  thumbnailUrl: string | null;
  embedUrl: string | null;
}

interface TwitchProfile {
  username: string;
  displayName: string;
  url: string;
  canonicalUrl: string;
  bio: string | null;
  followerCount: number | null;
  socials: string[];
  avatarUrl: string | null;
  isLive: boolean;
  streamTitle: string | null;
  viewerCount: number | null;
  startedAt: string | null;
  lastModified: string | null;
  thumbnailUrl: string | null;
  embedUrl: string | null;
  channelType: string | null;
  videos: TwitchVideo[];
  og: Record<string, string>;
  twitter: Record<string, string>;
  elapsedMs: number;
}

function parseArgs(argv: string[]): CliArgs {
  let username = "";
  let json = false;
  let runPageJs = false;
  let screenshotPath: string | undefined;

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i]!;
    if (arg === "--json") {
      json = true;
    } else if (arg === "--js") {
      runPageJs = true;
    } else if (arg === "--screenshot") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--screenshot requires a file path.");
      }
      screenshotPath = resolve(next);
    } else if (arg === "--help" || arg === "-h") {
      console.log(
        "Usage: bun examples/bun-demo/twitch-profile.ts <username> [--json] [--screenshot <file.png>] [--js]"
      );
      process.exit(0);
    } else if (arg.startsWith("-")) {
      throw new Error(`Unknown option: ${arg}`);
    } else if (!username) {
      username = arg.replace(/^@/, "").replace(/^https?:\/\/(www\.)?twitch\.tv\//i, "").replace(/\/.*$/, "").trim();
    } else {
      throw new Error(`Unexpected positional argument: ${arg}`);
    }
  }

  if (!username) {
    throw new Error(
      "Missing <username>. Example: bun examples/bun-demo/twitch-profile.ts shroud --json"
    );
  }

  return { username, json, runPageJs, screenshotPath };
}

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

function asRecord(value: unknown): Record<string, unknown> | null {
  return value && typeof value === "object" && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function firstString(value: unknown): string | null {
  if (typeof value === "string" && value.trim()) return value.trim();
  if (Array.isArray(value)) {
    for (const item of value) {
      if (typeof item === "string" && item.trim()) return item.trim();
    }
  }
  return null;
}

function normalizeProfile(username: string, raw: RawPageData, elapsedMs: number): TwitchProfile {
  const og = raw.og ?? {};
  const twitter = raw.twitter ?? {};
  const jsonLdItems: Record<string, unknown>[] = [];

  for (const entry of raw.jsonLd ?? []) {
    const rec = asRecord(entry);
    if (!rec) continue;
    if (Array.isArray(rec["@graph"])) {
      for (const child of rec["@graph"]) {
        const childRec = asRecord(child);
        if (childRec) jsonLdItems.push(childRec);
      }
    } else {
      jsonLdItems.push(rec);
    }
  }

  let videoObj: Record<string, unknown> | null = null;
  let personObj: Record<string, unknown> | null = null;
  let profilePageObj: Record<string, unknown> | null = null;
  const videos: TwitchVideo[] = [];

  for (const item of jsonLdItems) {
    const type = String(item["@type"] ?? "");
    if (type === "VideoObject" && !videoObj) {
      videoObj = item;
    } else if (type === "ProfilePage" && !profilePageObj) {
      profilePageObj = item;
      const mainEntity = asRecord(item.mainEntity);
      if (mainEntity && !personObj) personObj = mainEntity;
    } else if (type === "Person" && !personObj) {
      personObj = item;
    } else if (type === "ItemList" && Array.isArray(item.itemListElement)) {
      for (const el of item.itemListElement) {
        const v = asRecord(el);
        if (!v || String(v["@type"] ?? "") !== "VideoObject") continue;
        const stat = asRecord(v.interactionStatistic);
        const rawViews = stat?.userInteractionCount;
        const views =
          typeof rawViews === "number" && Number.isFinite(rawViews)
            ? rawViews
            : typeof rawViews === "string" && /^\d+$/.test(rawViews.trim())
              ? Number(rawViews.trim())
              : null;
        videos.push({
          title: firstString(v.name) ?? "",
          url: firstString(v.url),
          description: firstString(v.description),
          uploadDate: firstString(v.uploadDate),
          duration: firstString(v.duration),
          views,
          thumbnailUrl: firstString(v.thumbnailUrl),
          embedUrl: firstString(v.embedUrl),
        });
      }
    }
  }

  const publication = asRecord(videoObj?.publication);
  const interactionStat = asRecord(videoObj?.interactionStatistic);
  const personStat = asRecord(personObj?.interactionStatistic);
  const author = asRecord(videoObj?.author);

  const isLive =
    Boolean(publication?.isLiveBroadcast) ||
    Boolean(videoObj && publication);

  const rawTitle = (og["og:title"] ?? raw.pageTitle ?? "").replace(/\s*-\s*Twitch\s*$/i, "").trim();
  const displayName =
    firstString(personObj?.name) ??
    firstString(author?.name) ??
    (rawTitle && rawTitle.toLowerCase() !== "twitch" ? rawTitle : username);

  const bio =
    firstString(personObj?.description) ??
    firstString(og["og:description"]) ??
    firstString(twitter["twitter:description"]) ??
    firstString(raw.description);

  const rawFollowers = personStat?.userInteractionCount;
  const followerCount =
    typeof rawFollowers === "number" && Number.isFinite(rawFollowers)
      ? rawFollowers
      : typeof rawFollowers === "string" && /^\d+$/.test(rawFollowers.trim())
        ? Number(rawFollowers.trim())
        : null;

  const socials = Array.isArray(personObj?.sameAs)
    ? personObj.sameAs.filter((s): s is string => typeof s === "string" && s.trim().length > 0)
    : [];

  const streamTitle =
    firstString(videoObj?.description) ??
    firstString(videoObj?.name);

  let viewerCount: number | null = null;
  const rawCount = interactionStat?.userInteractionCount;
  if (typeof rawCount === "number" && Number.isFinite(rawCount)) {
    viewerCount = rawCount;
  } else if (typeof rawCount === "string" && /^\d+$/.test(rawCount.trim())) {
    viewerCount = Number(rawCount.trim());
  }

  const avatarUrl =
    firstString(personObj?.image) ??
    firstString(og["og:image"]) ??
    firstString(twitter["twitter:image"]);

  const thumbnailUrl = firstString(videoObj?.thumbnailUrl) ?? avatarUrl;
  const startedAt = firstString(publication?.startDate) ?? firstString(videoObj?.uploadDate);
  const lastModified = firstString(profilePageObj?.dateModified);
  const embedUrl = firstString(videoObj?.embedUrl);
  const channelType = firstString(og["og:type"]) ?? firstString(videoObj?.["@type"]);

  return {
    username,
    displayName,
    url: `https://www.twitch.tv/${username}`,
    canonicalUrl: raw.canonicalUrl || raw.finalUrl,
    bio,
    followerCount,
    socials,
    avatarUrl,
    isLive,
    streamTitle,
    viewerCount,
    startedAt,
    lastModified,
    thumbnailUrl,
    embedUrl,
    channelType,
    videos,
    og,
    twitter,
    elapsedMs,
  };
}

function formatSummary(p: TwitchProfile): string {
  const lines = [
    `Streamer:     ${p.displayName} (@${p.username})`,
    `URL:          ${p.canonicalUrl || p.url}`,
    `Status:       ${p.isLive ? "LIVE" : "Offline"}`,
  ];
  if (p.followerCount !== null) {
    lines.push(`Followers:    ${p.followerCount.toLocaleString("en-US")}`);
  }
  if (p.bio) lines.push(`Bio:          ${p.bio}`);
  if (p.socials.length > 0) lines.push(`Socials:      ${p.socials.join(", ")}`);
  if (p.streamTitle) lines.push(`Stream:       ${p.streamTitle}`);
  if (p.viewerCount !== null) lines.push(`Viewers:      ${p.viewerCount}`);
  if (p.startedAt) lines.push(`Started:      ${p.startedAt}`);
  if (p.lastModified) lines.push(`Last Updated: ${p.lastModified}`);
  if (p.avatarUrl) lines.push(`Avatar:       ${p.avatarUrl}`);
  if (p.videos.length > 0) {
    lines.push(`Recent VODs/Clips (${p.videos.length}):`);
    for (const v of p.videos.slice(0, 5)) {
      const views = v.views !== null ? ` (${v.views.toLocaleString("en-US")} views)` : "";
      lines.push(`  - ${v.title}${views}`);
      if (v.url) lines.push(`    ${v.url}`);
    }
  }
  lines.push(`Fetched in:   ${p.elapsedMs} ms`);
  return lines.join("\n");
}

const EXTRACT_SCRIPT = `(() => {
  const og = {};
  const twitter = {};
  let description = "";

  const metas = document.querySelectorAll("meta");
  for (let i = 0; i < metas.length; i++) {
    const m = metas[i];
    const prop = m.getAttribute("property") || "";
    const name = m.getAttribute("name") || "";
    const content = m.getAttribute("content") || "";
    if (!content) continue;
    if (prop.indexOf("og:") === 0) og[prop] = content;
    if (name.indexOf("twitter:") === 0) twitter[name] = content;
    if (name.toLowerCase() === "description" && !description) description = content;
  }

  const canonicalEl = document.querySelector('link[rel="canonical"]');
  const h1 = document.querySelector("h1");

  const jsonLd = [];
  const scripts = document.querySelectorAll('script[type="application/ld+json"]');
  for (let i = 0; i < scripts.length; i++) {
    const txt = (scripts[i].textContent || "").trim();
    if (!txt) continue;
    try {
      jsonLd.push(JSON.parse(txt));
    } catch {
      // ignore malformed ld+json blocks
    }
  }

  return {
    finalUrl: location.href || "",
    pageTitle: document.title || "",
    canonicalUrl: canonicalEl ? (canonicalEl.getAttribute("href") || "") : "",
    heading: h1 ? (h1.textContent || "").trim() : "",
    description,
    og,
    twitter,
    jsonLd,
  };
})()`;

async function main(): Promise<void> {
  const args = parseArgs(process.argv.slice(2));
  const started = performance.now();
  const cdpPort = findFreePort();
  const cdpUrl = `http://${CDP_HOST}:${cdpPort}`;
  const bin = findDotBrowserBin();

  const blocked = args.screenshotPath ? "font,media" : "font,media,image";
  const spawnArgs = [
    bin,
    "serve",
    "--cdp",
    "--host",
    CDP_HOST,
    "--port",
    String(cdpPort),
    "--block-resources",
    blocked,
  ];
  if (!args.runPageJs) {
    spawnArgs.push("--no-js");
  }

  const proc = Bun.spawn(spawnArgs, { stdout: "pipe", stderr: "pipe" });
  let cdp: CdpClient | undefined;

  try {
    await waitForCdp(cdpUrl);
    cdp = await CdpClient.connect(cdpUrl);

    const target = cdp.targets[0];
    if (!target) throw new Error("No initial page target available.");

    const { sessionId } = await cdp.send<{ sessionId: string }>(
      "Target.attachToTarget",
      { targetId: target.id, flatten: true }
    );

    await cdp.send("Page.enable", {}, sessionId);
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Network.enable", {}, sessionId);
    await cdp.send(
      "Network.setUserAgentOverride",
      { userAgent: CHROME_UA },
      sessionId
    );

    const loaded = cdp.once(
      "Page.loadEventFired",
      (_p, sid) => sid === sessionId,
      20_000
    );
    const targetUrl = `https://www.twitch.tv/${encodeURIComponent(args.username)}`;
    const nav = await cdp.send<{ errorText?: string }>(
      "Page.navigate",
      { url: targetUrl },
      sessionId
    );
    if (nav.errorText) {
      throw new Error(`Navigation failed: ${nav.errorText}`);
    }
    await loaded;

    if (args.runPageJs) {
      await Bun.sleep(500);
    }

    const evalRes = await cdp.send<{
      result?: { value?: RawPageData };
      exceptionDetails?: { text?: string };
    }>(
      "Runtime.evaluate",
      { expression: EXTRACT_SCRIPT, returnByValue: true, awaitPromise: true },
      sessionId
    );

    if (evalRes.exceptionDetails) {
      throw new Error(
        `Evaluation failed: ${evalRes.exceptionDetails.text ?? "unknown JS error"}`
      );
    }

    const raw = evalRes.result?.value;
    if (!raw) {
      throw new Error("Empty extraction result from DotBrowser.");
    }

    const elapsedMs = Math.round(performance.now() - started);
    const profile = normalizeProfile(args.username, raw, elapsedMs);

    if (args.screenshotPath) {
      const shot = await cdp.send<{ data: string }>(
        "Page.captureScreenshot",
        { format: "png", captureBeyondViewport: false },
        sessionId
      );
      const pngBytes = Buffer.from(shot.data, "base64");
      writeFileSync(args.screenshotPath, pngBytes);
      if (!args.json) {
        console.log(`Saved screenshot: ${args.screenshotPath} (${pngBytes.length} bytes)`);
      }
    }

    console.log(args.json ? JSON.stringify(profile, null, 2) : formatSummary(profile));
  } finally {
    cdp?.close();
    proc.kill();
    await proc.exited;
  }
}

await main();
