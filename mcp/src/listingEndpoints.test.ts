/**
 * Per-listing endpoints: /mcp/{listingId}, per-listing metadata, session binding and the
 * X-ReelBolt-Mcp-Listing header the server (never the client) sets towards the Inference API.
 */
import { strict as assert } from "node:assert";
import { test } from "node:test";
import { createApiClient, type ReelBoltApiClient } from "./apiClient.js";
import { createHttpServer } from "./httpTransport.js";
import { MCP_LISTING_IDS, type OAuthResourceConfig } from "./oauth.js";

const OAUTH: OAuthResourceConfig = {
  resourceUrl: "https://reelbolt.example.com/mcp",
  authorizationServerUrl: "https://reelbolt.example.com",
};
const INIT = {
  jsonrpc: "2.0",
  id: 1,
  method: "initialize",
  params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "t", version: "0" } },
};
const HEADERS = {
  "Content-Type": "application/json",
  Accept: "application/json, text/event-stream",
  Authorization: "Bearer tok",
};

interface Seen {
  call: string;
  listing: string | undefined;
}

async function withServer(
  work: (base: string, seen: Seen[]) => Promise<void>
): Promise<void> {
  const seen: Seen[] = [];
  const apiClient: ReelBoltApiClient = {
    async catalog(_t, listing) {
      seen.push({ call: "catalog", listing });
      return { tools: [] };
    },
    async callTool(_n, _a, _c, _t, listing) {
      seen.push({ call: "callTool", listing });
      return { content: [], isError: false };
    },
  };
  const server = createHttpServer({ apiClient, oauth: OAUTH });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const addr = server.address();
  assert.ok(addr && typeof addr === "object");
  try {
    await work(`http://127.0.0.1:${addr.port}`, seen);
  } finally {
    server.closeAllConnections();
    await new Promise<void>((r) => server.close(() => r()));
  }
}

async function post(base: string, path: string, body: unknown, extra: Record<string, string> = {}) {
  return fetch(base + path, { method: "POST", headers: { ...HEADERS, ...extra }, body: JSON.stringify(body) });
}

for (const id of MCP_LISTING_IDS) {
  test(`/mcp/${id} accepts initialize and reports metadata for its own resource`, async () => {
    await withServer(async (base) => {
      const res = await post(base, `/mcp/${id}`, INIT);
      assert.equal(res.status, 200);
      assert.ok(res.headers.get("mcp-session-id"));
      await res.text();
      const meta = await fetch(`${base}/.well-known/oauth-protected-resource/mcp/${id}`);
      assert.equal(meta.status, 200);
      assert.equal(((await meta.json()) as { resource: string }).resource, `${OAUTH.resourceUrl}/${id}`);
    });
  });
}

test("plain /mcp metadata and /mcp root stay as they were", async () => {
  await withServer(async (base) => {
    for (const p of ["/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp"]) {
      const r = await fetch(base + p);
      assert.equal(((await r.json()) as { resource: string }).resource, OAUTH.resourceUrl);
    }
    assert.equal((await post(base, "/mcp", INIT)).status, 200);
  });
});

test("unknown listing ids and deeper paths are 404, never the full surface", async () => {
  await withServer(async (base) => {
    for (const p of ["/mcp/unknown", "/mcp/claude/extra", "/mcp/Claude", "/mcp/claude%20"]) {
      assert.equal((await post(base, p, INIT)).status, 404, p);
    }
    const meta = await fetch(`${base}/.well-known/oauth-protected-resource/mcp/unknown`);
    assert.equal(meta.status, 404);
  });
});

test("401 challenge on /mcp/{id} points at that listing's metadata", async () => {
  await withServer(async (base) => {
    const res = await fetch(`${base}/mcp/cursor`, { method: "POST", body: "{}" });
    assert.equal(res.status, 401);
    assert.equal(
      res.headers.get("www-authenticate"),
      'Bearer resource_metadata="https://reelbolt.example.com/.well-known/oauth-protected-resource/mcp/cursor", scope="assistant.tools"'
    );
    const plain = await fetch(`${base}/mcp`, { method: "POST", body: "{}" });
    assert.match(plain.headers.get("www-authenticate") ?? "", /oauth-protected-resource", scope/);
  });
});

test("a session is bound to the path it was created on", async () => {
  await withServer(async (base) => {
    const init = await post(base, "/mcp/claude", INIT);
    const sid = init.headers.get("mcp-session-id");
    assert.ok(sid);
    await init.text();
    const list = { jsonrpc: "2.0", id: 2, method: "tools/list" };
    for (const other of ["/mcp", "/mcp/chatgpt"]) {
      const r = await post(base, other, list, { "mcp-session-id": sid });
      assert.equal(r.status, 404, other);
      assert.equal(((await r.json()) as { error: { code: number } }).error.code, -32001);
    }
    const ok = await post(base, "/mcp/claude", list, { "mcp-session-id": sid });
    assert.equal(ok.status, 200);
    // and a plain-/mcp session is not usable on a listing path
    const plain = await post(base, "/mcp", INIT);
    const psid = plain.headers.get("mcp-session-id");
    await plain.text();
    assert.equal((await post(base, "/mcp/claude", list, { "mcp-session-id": psid! })).status, 404);
  });
});

test("listing sessions pass the listing to the API; plain /mcp passes none", async () => {
  await withServer(async (base, seen) => {
    const list = { jsonrpc: "2.0", id: 2, method: "tools/list" };
    const call = { jsonrpc: "2.0", id: 3, method: "tools/call", params: { name: "X", arguments: {} } };
    for (const path of ["/mcp/gemini", "/mcp"]) {
      const init = await post(base, path, INIT);
      const sid = init.headers.get("mcp-session-id")!;
      await init.text();
      await (await post(base, path, list, { "mcp-session-id": sid })).text();
      await (await post(base, path, call, { "mcp-session-id": sid })).text();
    }
    assert.deepEqual(seen, [
      // initialize on a listing endpoint asks for that listing's instructions; plain /mcp makes no call there.
      { call: "catalog", listing: "gemini" },
      { call: "catalog", listing: "gemini" },
      { call: "callTool", listing: "gemini" },
      { call: "catalog", listing: undefined },
      { call: "callTool", listing: undefined },
    ]);
  });
});

test("apiClient sends X-ReelBolt-Mcp-Listing only when a listing is given", async () => {
  const headers: Record<string, string>[] = [];
  const client = createApiClient({
    apiBaseUrl: "http://api",
    fetchImpl: (async (_u: unknown, init: { headers: Record<string, string> }) => {
      headers.push(init.headers);
      return new Response(JSON.stringify({ tools: [], content: [] }), { status: 200 });
    }) as unknown as typeof fetch,
  });
  await client.catalog("t", "vscode");
  await client.callTool("X", {}, undefined, "t", "vscode");
  await client.catalog("t");
  await client.callTool("X", {}, undefined, "t");
  assert.equal(headers[0]["X-ReelBolt-Mcp-Listing"], "vscode");
  assert.equal(headers[1]["X-ReelBolt-Mcp-Listing"], "vscode");
  assert.equal("X-ReelBolt-Mcp-Listing" in headers[2], false);
  assert.equal("X-ReelBolt-Mcp-Listing" in headers[3], false);
});

test("routeOf: exact raw paths only, never decoded or normalised into a listing", async () => {
  const { routeOf } = await import("./httpTransport.js");
  assert.deepEqual(routeOf("/mcp"), { kind: "mcp" });
  assert.deepEqual(routeOf("/mcp/"), { kind: "mcp" });
  assert.deepEqual(routeOf("/mcp/claude/"), { kind: "mcp", listing: "claude" });
  assert.deepEqual(routeOf("/.well-known/oauth-protected-resource"), { kind: "metadata" });
  assert.deepEqual(routeOf("/.well-known/oauth-protected-resource/mcp"), { kind: "metadata" });
  assert.deepEqual(routeOf("/.well-known/oauth-protected-resource/mcp/vscode"), {
    kind: "metadata",
    listing: "vscode",
  });
  for (const p of [
    "//mcp/claude",
    "/./mcp/claude",
    "/x/../mcp/claude",
    "/mcp%2Fclaude",
    "/mcp%2fclaude",
    "/mcp//claude",
    "/mcp/claude//",
    "/mcpfoo",
    "/",
    "/.well-known/oauth-protected-resource/other",
    "/.well-known/oauth-protected-resource/mcp/unknown",
    "/.well-known/oauth-protected-resource//mcp/claude",
  ]) {
    assert.deepEqual(routeOf(p), { kind: "none" }, p);
  }
});

test("a raw path that only normalises to a listing is a 404 over the wire", async () => {
  await withServer(async (base) => {
    const { request } = await import("node:http");
    const url = new URL(base);
    for (const p of ["//mcp/claude", "/./mcp/claude", "/x/../mcp/claude", "/mcp%2Fclaude"]) {
      const status = await new Promise<number>((resolve, reject) => {
        const r = request(
          { host: url.hostname, port: url.port, path: p, method: "POST", headers: HEADERS },
          (res) => {
            res.resume();
            resolve(res.statusCode ?? 0);
          }
        );
        r.on("error", reject);
        r.end(JSON.stringify(INIT));
      });
      assert.equal(status, 404, p);
    }
  });
});

test("MCP_PUBLIC_URL must have the path /mcp", async () => {
  const { readOAuthResourceConfig, OAuthConfigError } = await import("./oauth.js");
  const env = (u: string) => ({ MCP_PUBLIC_URL: u, OAUTH_ISSUER_URL: "https://reelbolt.example.com" });
  assert.equal(readOAuthResourceConfig(env("https://h.example.com/mcp/")).resourceUrl, "https://h.example.com/mcp");
  for (const u of ["https://h.example.com", "https://h.example.com/api/mcp", "https://h.example.com/mcp/claude"]) {
    assert.throws(() => readOAuthResourceConfig(env(u)), (e: unknown) => e instanceof OAuthConfigError && /path \/mcp/.test(e.message), u);
  }
});
