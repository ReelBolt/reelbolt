import { strict as assert } from "node:assert";
import * as http from "node:http";
import { test } from "node:test";
import type { ReelBoltApiClient } from "./apiClient.js";
import { createHttpServer } from "./httpTransport.js";

const OAUTH = {
  resourceUrl: "https://reelbolt.example.com/mcp",
  authorizationServerUrl: "https://reelbolt.example.com",
};
const TOKEN = "canary-token-7f3a";
const BODY_CANARY = "canary-body-91bc";
const QUERY_CANARY = "canary-query-55de";
const apiClient: ReelBoltApiClient = {
  catalog: async () => ({ tools: [] }) as never,
  callTool: async () => ({ content: [], isError: false }),
};
const HEADERS = {
  authorization: `Bearer ${TOKEN}`,
  "content-type": "application/json",
  accept: "application/json, text/event-stream",
  "user-agent": "probe/1.0",
};
const INIT = {
  jsonrpc: "2.0",
  id: 1,
  method: "initialize",
  params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: BODY_CANARY, version: "1" } },
};

type Line = Record<string, unknown>;

async function withLogged(
  run: (base: string, lines: Line[], raw: string[], waitFor: (n: number) => Promise<void>) => Promise<void>
): Promise<void> {
  const raw: string[] = [];
  const lines: Line[] = [];
  const server = createHttpServer({
    apiClient,
    oauth: OAUTH,
    log: (line) => {
      raw.push(line);
      lines.push(JSON.parse(line) as Line);
    },
  });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const { port } = server.address() as { port: number };
  const waitFor = async (n: number): Promise<void> => {
    for (let i = 0; i < 200 && lines.length < n; i++) await new Promise((r) => setTimeout(r, 10));
  };
  try {
    await run(`http://127.0.0.1:${port}`, lines, raw, waitFor);
  } finally {
    server.closeAllConnections();
    server.close();
  }
}

test("one line per /mcp request, with no token, body, session id or query", async () => {
  await withLogged(async (base, lines, raw, waitFor) => {
    const init = await fetch(`${base}/mcp?code=${QUERY_CANARY}`, {
      method: "POST",
      headers: HEADERS,
      body: JSON.stringify(INIT),
    });
    await init.text();
    const session = init.headers.get("mcp-session-id")!;
    await waitFor(1);
    const call = await fetch(`${base}/mcp`, {
      method: "POST",
      headers: { ...HEADERS, "mcp-session-id": session, "mcp-protocol-version": "2025-06-18" },
      body: JSON.stringify({
        jsonrpc: "2.0",
        id: 2,
        method: "tools/call",
        params: { name: BODY_CANARY, arguments: { secret: BODY_CANARY } },
      }),
    });
    await call.text();
    await waitFor(2);

    assert.equal(lines.length, 2);
    assert.equal(lines[0].rpc, "initialize");
    assert.equal(lines[0].path, "/mcp");
    assert.equal(lines[0].method, "POST");
    assert.equal(lines[0].status, 200);
    assert.equal(lines[0].hasSession, false);
    assert.equal(lines[0].userAgent, "probe/1.0");
    assert.equal(typeof lines[0].durationMs, "number");
    assert.equal(typeof lines[0].ts, "string");
    assert.equal(lines[1].rpc, "tools/call");
    assert.equal(lines[1].hasSession, true);
    assert.equal(lines[1].protocolVersion, "2025-06-18");
    const all = raw.join("\n");
    for (const canary of [TOKEN, BODY_CANARY, QUERY_CANARY, session]) assert.ok(!all.includes(canary), canary);
  });
});

test("an unsafe method name is logged as other, a batch is joined and capped", async () => {
  await withLogged(async (base, lines, raw, waitFor) => {
    const send = async (body: unknown, n: number): Promise<void> => {
      await (await fetch(`${base}/mcp`, { method: "POST", headers: HEADERS, body: JSON.stringify(body) })).text();
      await waitFor(n);
    };
    await send({ jsonrpc: "2.0", id: 1, method: `${BODY_CANARY} with spaces` }, 1);
    await send([{ jsonrpc: "2.0", id: 1, method: "ping" }, { jsonrpc: "2.0", id: 2, method: "tools/list" }], 2);
    await send(Array.from({ length: 200 }, (_, id) => ({ jsonrpc: "2.0", id, method: "ping" })), 3);
    assert.equal(lines[0].rpc, "other");
    assert.equal(lines[0].status, 400);
    assert.equal(lines[0].rpcError, -32000);
    assert.equal(lines[1].rpc, "ping,tools/list");
    assert.ok(String(lines[2].rpc).length <= 200);
    assert.ok(!raw.join("\n").includes(BODY_CANARY));
  });
});

test("challenges and metadata are logged, health is not, unknown paths are not echoed", async () => {
  await withLogged(async (base, lines, raw, waitFor) => {
    await (await fetch(`${base}/health`)).text();
    await (await fetch(`${base}/mcp/microsoft`, { method: "POST", body: "{}" })).text();
    await waitFor(1);
    await (await fetch(`${base}/.well-known/oauth-protected-resource/mcp/microsoft`)).text();
    await waitFor(2);
    await (await fetch(`${base}/mcp/${QUERY_CANARY}/x`)).text();
    await waitFor(3);
    assert.deepEqual(
      lines.map((l) => [l.path, l.status]),
      [
        ["/mcp/microsoft", 401],
        ["/.well-known/oauth-protected-resource/mcp/microsoft", 200],
        ["/mcp/*", 404],
      ]
    );
    assert.ok(!raw.join("\n").includes(QUERY_CANARY));
  });
});

test("header values are stripped, sanitised and truncated", async () => {
  await withLogged(async (base, lines, _raw, waitFor) => {
    const url = new URL(base);
    await new Promise<void>((resolve, reject) => {
      const req = http.request(
        {
          host: url.hostname,
          port: url.port,
          path: "/mcp",
          headers: {
            "user-agent": `a\tb${"x".repeat(400)}`,
            accept: "y".repeat(400),
            "mcp-protocol-version": "not a version!",
          },
        },
        (res) => {
          res.resume();
          res.on("end", resolve);
        }
      );
      req.on("error", reject);
      req.end();
    });
    await waitFor(1);
    assert.equal(lines[0].userAgent, `ab${"x".repeat(198)}`);
    assert.equal(String(lines[0].accept).length, 200);
    assert.equal(lines[0].protocolVersion, "other");
  });
});

test("a client abort is logged once, as aborted", async () => {
  await withLogged(async (base, lines, _raw, waitFor) => {
    const url = new URL(base);
    const req = http.request({
      host: url.hostname,
      port: url.port,
      path: "/mcp",
      method: "POST",
      headers: { ...HEADERS, "content-length": "1000" },
    });
    req.on("error", () => undefined);
    req.write("{");
    await new Promise((r) => setTimeout(r, 100));
    req.destroy();
    await waitFor(1);
    assert.equal(lines.length, 1);
    assert.equal(lines[0].aborted, true);
  });
});

test("an error object inside a tool result is not logged as a JSON-RPC error code", async () => {
  const raw: string[] = [];
  const server = createHttpServer({
    apiClient: {
      catalog: async () => ({ tools: [] }) as never,
      callTool: async () => ({
        content: [{ type: "text", text: "failed" }],
        isError: false,
        structuredContent: { error: { code: 4242 } },
      }),
    },
    oauth: OAUTH,
    log: (line) => void raw.push(line),
  });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const url = `http://127.0.0.1:${(server.address() as { port: number }).port}/mcp`;
  try {
    const res = await fetch(url, {
      method: "POST",
      headers: HEADERS,
      body: JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "x", arguments: {} } }),
    });
    assert.match(await res.text(), /4242/);
    for (let i = 0; i < 100 && raw.length < 1; i++) await new Promise((r) => setTimeout(r, 10));
    assert.equal((JSON.parse(raw[0]) as Line).rpcError, undefined);
  } finally {
    server.closeAllConnections();
    server.close();
  }
});
