export interface CdpTarget {
  id: string;
  type: string;
  title: string;
  url: string;
  webSocketDebuggerUrl: string;
}

export interface CdpEvent {
  method: string;
  params: Record<string, unknown>;
  sessionId?: string;
}

interface PendingCall {
  resolve: (value: Record<string, unknown>) => void;
  reject: (err: Error) => void;
}

type EventHandler = (params: Record<string, unknown>, sessionId?: string) => void;

export class CdpClient {
  private ws: WebSocket;
  private nextId = 1;
  private pending = new Map<number, PendingCall>();
  private handlers = new Map<string, Set<EventHandler>>();

  readonly version: Record<string, unknown>;
  readonly targets: CdpTarget[];

  private constructor(
    ws: WebSocket,
    version: Record<string, unknown>,
    targets: CdpTarget[]
  ) {
    this.ws = ws;
    this.version = version;
    this.targets = targets;

    ws.addEventListener("message", (event) => {
      const msg = JSON.parse(String(event.data)) as {
        id?: number;
        result?: Record<string, unknown>;
        error?: { code?: number; message?: string };
        method?: string;
        params?: Record<string, unknown>;
        sessionId?: string;
      };

      if (typeof msg.id === "number") {
        const entry = this.pending.get(msg.id);
        if (!entry) return;
        this.pending.delete(msg.id);
        if (msg.error) {
          entry.reject(
            new Error(
              `CDP error ${msg.error.code ?? ""}: ${msg.error.message ?? "unknown"}`
            )
          );
        } else {
          entry.resolve(msg.result ?? {});
        }
        return;
      }

      if (msg.method) {
        const set = this.handlers.get(msg.method);
        if (!set) return;
        for (const fn of [...set]) {
          fn(msg.params ?? {}, msg.sessionId);
        }
      }
    });

    ws.addEventListener("close", () => {
      for (const [, entry] of this.pending) {
        entry.reject(new Error("CDP WebSocket closed"));
      }
      this.pending.clear();
    });
  }

  static async connect(httpBaseUrl: string): Promise<CdpClient> {
    const version = (await (
      await fetch(`${httpBaseUrl}/json/version`)
    ).json()) as Record<string, unknown>;
    const targets = (await (
      await fetch(`${httpBaseUrl}/json/list`)
    ).json()) as CdpTarget[];
    const wsUrl = String(version.webSocketDebuggerUrl);

    const ws = new WebSocket(wsUrl);
    await new Promise<void>((resolve, reject) => {
      ws.addEventListener("open", () => resolve(), { once: true });
      ws.addEventListener(
        "error",
        () => reject(new Error(`Failed to connect to CDP WebSocket ${wsUrl}`)),
        { once: true }
      );
    });

    return new CdpClient(ws, version, targets);
  }

  send<T extends Record<string, unknown> = Record<string, unknown>>(
    method: string,
    params: Record<string, unknown> = {},
    sessionId?: string
  ): Promise<T> {
    const id = this.nextId++;
    const payload: Record<string, unknown> = { id, method, params };
    if (sessionId) {
      payload.sessionId = sessionId;
    }

    return new Promise<T>((resolve, reject) => {
      this.pending.set(id, {
        resolve: resolve as (v: Record<string, unknown>) => void,
        reject,
      });
      this.ws.send(JSON.stringify(payload));
    });
  }

  on(method: string, handler: EventHandler): () => void {
    let set = this.handlers.get(method);
    if (!set) {
      set = new Set();
      this.handlers.set(method, set);
    }
    set.add(handler);
    return () => set!.delete(handler);
  }

  once(
    method: string,
    predicate?: (params: Record<string, unknown>, sessionId?: string) => boolean,
    timeoutMs = 10_000
  ): Promise<CdpEvent> {
    return new Promise<CdpEvent>((resolve, reject) => {
      const timer = setTimeout(() => {
        off();
        reject(new Error(`Timed out waiting for CDP event: ${method}`));
      }, timeoutMs);

      const off = this.on(method, (params, sessionId) => {
        if (predicate && !predicate(params, sessionId)) return;
        clearTimeout(timer);
        off();
        resolve({ method, params, sessionId });
      });
    });
  }

  close(): void {
    if (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING) {
      this.ws.close();
    }
  }
}
