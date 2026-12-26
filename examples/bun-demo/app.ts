import { existsSync } from "node:fs";
import { resolve } from "node:path";

export interface Task {
  id: number;
  title: string;
  done: boolean;
}

export interface TaskBoardApp {
  url: string;
  getTasks: () => Task[];
  stop: () => void;
}

export function findDotBrowserBin(): string {
  const fromEnv = process.env.DOTBROWSER_BIN;
  if (fromEnv && existsSync(fromEnv)) {
    return resolve(fromEnv);
  }

  const localPublish = resolve(
    import.meta.dir,
    "../../src/DotBrowser/bin/Release/net11.0/osx-arm64/publish/dotbrowser"
  );
  if (existsSync(localPublish)) {
    return localPublish;
  }

  const onPath = Bun.which("dotbrowser");
  if (onPath) {
    return onPath;
  }

  throw new Error(
    "Could not find dotbrowser binary. Run `make publish` or set DOTBROWSER_BIN."
  );
}

const LOGO_SVG = `<svg xmlns="http://www.w3.org/2000/svg" width="44" height="44" viewBox="0 0 44 44">
  <rect x="2" y="2" width="40" height="40" rx="10" fill="#1e293b" stroke="#38bdf8" stroke-width="2"/>
  <circle cx="22" cy="22" r="10" fill="#38bdf8"/>
  <circle cx="22" cy="22" r="4" fill="#0f172a"/>
</svg>`;

const LOGO_DATA_URL = `data:image/svg+xml;base64,${Buffer.from(LOGO_SVG).toString("base64")}`;

function renderHtml(): string {
  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <title>DotBrowser Task Board</title>
  <style>
    * { box-sizing: border-box; }
    body {
      margin: 0;
      font-family: Helvetica, Arial, sans-serif;
      background-color: #f1f5f9;
      color: #0f172a;
    }
    header {
      background: linear-gradient(135deg, #0f172a 0%, #1d4ed8 100%);
      color: #ffffff;
      padding: 20px 32px;
      display: flex;
      align-items: center;
      gap: 16px;
    }
    header h1 {
      margin: 0;
      font-size: 24px;
    }
    header p {
      margin: 4px 0 0 0;
      font-size: 13px;
      color: #cbd5e1;
    }
    nav {
      background-color: #1e293b;
      color: #94a3b8;
      padding: 8px 32px;
      font-size: 12px;
    }
    nav a {
      color: #e2e8f0;
      margin-right: 16px;
      text-decoration: none;
    }
    main {
      max-width: 960px;
      margin: 24px auto;
      padding: 0 24px;
    }
    .banner {
      background-color: #dbeafe;
      border: 1px solid #93c5fd;
      border-radius: 8px;
      padding: 12px 16px;
      margin-bottom: 18px;
      font-size: 14px;
      color: #1e3a8a;
    }
    .stats {
      display: grid;
      grid-template-columns: repeat(3, 1fr);
      gap: 16px;
      margin-bottom: 20px;
    }
    .card {
      background-color: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 10px;
      padding: 16px;
      box-shadow: 0 2px 6px rgba(15, 23, 42, 0.08);
    }
    .stat-label {
      font-size: 12px;
      color: #64748b;
      margin: 0 0 6px 0;
    }
    .stat-value {
      font-size: 26px;
      font-weight: bold;
      margin: 0;
      color: #0f172a;
    }
    form {
      display: flex;
      gap: 10px;
      margin-bottom: 20px;
    }
    #task-input {
      flex: 1;
      padding: 10px 12px;
      border: 1px solid #cbd5e1;
      border-radius: 6px;
      font-size: 14px;
      background-color: #ffffff;
    }
    #add-btn {
      padding: 10px 18px;
      background-color: #2563eb;
      color: #ffffff;
      border: 1px solid #1d4ed8;
      border-radius: 6px;
      font-size: 14px;
      font-weight: bold;
    }
    #task-list {
      display: grid;
      grid-template-columns: 1fr;
      gap: 10px;
    }
    .task-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      background-color: #ffffff;
      border: 1px solid #e2e8f0;
      border-radius: 8px;
      padding: 12px 16px;
      box-shadow: 0 1px 3px rgba(15, 23, 42, 0.06);
    }
    .task-title {
      font-size: 15px;
      color: #0f172a;
    }
    .task-done {
      text-decoration: line-through;
      color: #64748b;
    }
    .toggle-btn {
      padding: 6px 12px;
      border-radius: 6px;
      border: 1px solid #cbd5e1;
      background-color: #f8fafc;
      color: #0f172a;
      font-size: 12px;
    }
    footer {
      text-align: center;
      padding: 24px;
      font-size: 12px;
      color: #64748b;
    }
  </style>
</head>
<body>
  <header>
    <img src="${LOGO_DATA_URL}" alt="DotBrowser Logo" width="44" height="44" />
    <div>
      <h1>DotBrowser Task Board</h1>
      <p>Live Bun backend controlled by .NET 11 NativeAOT browser</p>
    </div>
  </header>
  <nav>
    <a href="#board">Board</a>
    <a href="#stats">Stats</a>
    <a href="#about">About</a>
  </nav>
  <main id="board">
    <div id="banner" class="banner">Loading banner...</div>

    <section id="stats" class="stats">
      <div class="card">
        <p class="stat-label">Total Tasks</p>
        <p id="stat-total" class="stat-value">0</p>
      </div>
      <div class="card">
        <p class="stat-label">Completed</p>
        <p id="stat-done" class="stat-value">0</p>
      </div>
      <div class="card">
        <p class="stat-label">Visits (localStorage)</p>
        <p id="stat-visits" class="stat-value">0</p>
      </div>
    </section>

    <form id="add-form" action="/api/tasks" method="post">
      <input id="task-input" name="title" type="text" placeholder="Add a new task..." />
      <button id="add-btn" type="submit">Add Task</button>
    </form>

    <div id="task-list"></div>
  </main>
  <footer>DotBrowser Bun Demo — local test server</footer>

  <script>
    function renderTasks(tasks) {
      const list = document.getElementById("task-list");
      list.innerHTML = "";
      let doneCount = 0;

      for (let i = 0; i < tasks.length; i++) {
        const t = tasks[i];
        if (t.done) doneCount++;

        const row = document.createElement("div");
        row.className = "task-row";
        row.setAttribute("data-task-id", String(t.id));

        const span = document.createElement("span");
        span.className = t.done ? "task-title task-done" : "task-title";
        span.textContent = (t.done ? "[x] " : "[ ] ") + t.title;

        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "toggle-btn";
        btn.setAttribute("data-toggle-id", String(t.id));
        btn.textContent = t.done ? "Reopen" : "Complete";
        btn.addEventListener("click", async () => {
          const res = await fetch("/api/tasks/" + t.id + "/toggle", { method: "POST" });
          const nextTasks = await res.json();
          renderTasks(nextTasks);
        });

        row.appendChild(span);
        row.appendChild(btn);
        list.appendChild(row);
      }

      document.getElementById("stat-total").textContent = String(tasks.length);
      document.getElementById("stat-done").textContent = String(doneCount);
    }

    async function loadBanner() {
      const res = await fetch("/api/banner");
      const data = await res.json();
      document.getElementById("banner").textContent = data.banner;
    }

    async function loadTasks() {
      const res = await fetch("/api/tasks");
      const tasks = await res.json();
      renderTasks(tasks);
    }

    function bumpVisits() {
      const prev = Number(localStorage.getItem("dotbrowser_demo_visits") || "0");
      const next = prev + 1;
      localStorage.setItem("dotbrowser_demo_visits", String(next));
      document.getElementById("stat-visits").textContent = String(next);
    }

    document.getElementById("add-form").addEventListener("submit", async (e) => {
      e.preventDefault();
      const input = document.getElementById("task-input");
      const title = input.value.trim();
      if (!title) return;
      const res = await fetch("/api/tasks", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ title }),
      });
      const nextTasks = await res.json();
      input.value = "";
      renderTasks(nextTasks);
    });

    bumpVisits();
    loadBanner();
    loadTasks();
  </script>
</body>
</html>`;
}

export function startTaskBoardApp(): TaskBoardApp {
  let nextId = 3;
  const tasks: Task[] = [
    { id: 1, title: "Boot DotBrowser NativeAOT", done: true },
    { id: 2, title: "Connect Bun over CDP & MCP", done: false },
  ];

  const server = Bun.serve({
    hostname: "127.0.0.1",
    port: 0,
    async fetch(req) {
      const url = new URL(req.url);

      if (url.pathname === "/" && req.method === "GET") {
        return new Response(renderHtml(), {
          headers: { "Content-Type": "text/html; charset=utf-8" },
        });
      }

      if (url.pathname === "/api/banner" && req.method === "GET") {
        return Response.json({ banner: "Default banner from Bun backend." });
      }

      if (url.pathname === "/api/tasks" && req.method === "GET") {
        return Response.json(tasks);
      }

      if (url.pathname === "/api/tasks" && req.method === "POST") {
        const contentType = req.headers.get("content-type") || "";
        let title = "";
        if (contentType.includes("application/json")) {
          const body = (await req.json()) as { title?: string };
          title = (body.title ?? "").trim();
        } else {
          const text = await req.text();
          const params = new URLSearchParams(text);
          title = (params.get("title") ?? "").trim();
        }
        if (title) {
          tasks.push({ id: nextId++, title, done: false });
        }
        return Response.json(tasks, { status: 201 });
      }

      const toggleMatch = url.pathname.match(/^\/api\/tasks\/(\d+)\/toggle$/);
      if (toggleMatch && req.method === "POST") {
        const id = Number(toggleMatch[1]);
        const task = tasks.find((t) => t.id === id);
        if (task) {
          task.done = !task.done;
        }
        return Response.json(tasks);
      }

      return new Response("Not found", { status: 404 });
    },
  });

  return {
    url: `http://127.0.0.1:${server.port}`,
    getTasks: () => tasks.map((t) => ({ ...t })),
    stop: () => server.stop(true),
  };
}
