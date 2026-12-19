import { strict as assert } from "node:assert";
import * as http from "node:http";
import { test } from "node:test";
import { ReelBoltApiError, type ReelBoltApiClient } from "./apiClient.js";
import { createHttpServer, type HttpTransportOptions } from "./httpTransport.js";

const OAUTH = {
  resourceUrl: "https://reelbolt.example.com/mcp",
  authorizationServerUrl: "https://reelbolt.example.com",
};
const LONG = `${"A sentence about the tool. ".repeat(80)}tail`;
const SCHEMA = {
  type: "object",
  additionalProperties: false,
  required: ["brief", "count"],
  properties: {
    brief: {
      type: "object",
      description: "the brief",
      properties: { id: { type: ["string", "null"], format: "uuid" } },
    },
    count: { type: "integer", minimum: 1, maximum: 9 },
    steps: { type: "array", minItems: 1, items: { type: "object", additionalProperties: true } },
    tags: { type: ["array", "null"], items: { type: "string" } },
    format: { type: "string", description: "a property that is itself named format" },
    note: { description: "a parameter with no declared type" },
  },
};
const FIVE = ["GetCreditBalance", "GetProject", "ListProjectFiles", "ListProjects", "ListStyles"];
const NAMES = [...FIVE, "ExecuteWorkflow"];

interface Seen {
  calls: Array<{ name: string; args: Record<string, unknown>; listing?: string }>;
  listings: Array<string | undefined>;
}

function client(seen: Seen, unauthorized: boolean): ReelBoltApiClient {
  return {
    catalog: async (_token, listing) => {
      if (unauthorized) throw new ReelBoltApiError("nope", 401);
      seen.listings.push(listing);
      return {
        tools: NAMES.map((name) => ({
          name,
          description: LONG,
          title: name,
          inputSchema: SCHEMA,
          outputSchema: { type: "object" },
          annotations: { readOnlyHint: name !== "ExecuteWorkflow" },
        })),
      } as never;
    },
    callTool: async (name, args, _context, _token, listing) => {
      seen.calls.push({ name, args, listing });
      return { content: [{ type: "text", text: "done" }], isError: false };
    },
  };
}

type Reply = { status: number; type: string; session?: string; challenge?: string; text: string; body: any };
type Send = (path: string, body: unknown, headers?: Record<string, string>) => Promise<Reply>;

async function withServer(
  run: (send: Send, seen: Seen, lines: Array<Record<string, any>>) => Promise<void>,
  options: Partial<HttpTransportOptions> & { unauthorized?: boolean } = {}
): Promise<void> {
  const seen: Seen = { calls: [], listings: [] };
  const lines: Array<Record<string, any>> = [];
  const server = createHttpServer({
    apiClient: client(seen, options.unauthorized === true),
    oauth: OAUTH,
    log: (line) => void lines.push(JSON.parse(line)),
    ...options,
  });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const { port } = server.address() as { port: number };
  const send: Send = (path, body, headers = {}) =>
    new Promise((resolve, reject) => {
      const req = http.request(
        {
          host: "127.0.0.1",
          port,
          path,
          method: body === undefined ? "GET" : "POST",
          headers: {
            authorization: "Bearer t",
            "content-type": "application/json",
            accept: "application/json, text/event-stream",
            ...headers,
          },
        },
        (res) => {
          let text = "";
          res.on("data", (d: Buffer) => (text += d.toString()));
          res.on("end", () => {
            const data = text.startsWith("{") ? text : text.split("\n").find((l) => l.startsWith("data:"))?.slice(5);
            resolve({
              status: res.statusCode!,
              type: String(res.headers["content-type"] ?? ""),
              session: res.headers["mcp-session-id"] as string | undefined,
              challenge: res.headers["www-authenticate"],
              text,
              body: data ? JSON.parse(data) : undefined,
            });
          });
        }
      );
      req.on("error", reject);
      req.end(body === undefined ? undefined : JSON.stringify(body));
    });
  try {
    await run(send, seen, lines);
  } finally {
    server.closeAllConnections();
    server.close();
  }
}

const rpc = (method: string, params: unknown = {}) => ({ jsonrpc: "2.0", id: 2, method, params });
const INIT = rpc("initialize", { protocolVersion: "2025-11-25", capabilities: {}, clientInfo: { name: "t", version: "1" } });
const open = async (send: Send, path: string) => ({ "mcp-session-id": (await send(path, INIT)).session! });
const list = async (send: Send, path: string) =>
  (await send(path, rpc("tools/list"), await open(send, path))).body.result.tools as any[];
const base = "/mcp/microsoft";
const VARIANTS = ["t5-flat", "t5-full", "all-flat", "all-json", "all"];

test("/mcp/microsoft keeps descriptions within 1024 characters and drops keywords outside the manifest subset", async () => {
  await withServer(async (send) => {
    const tool = (await list(send, base))[0];
    assert.ok(tool.description.length <= 1024 && tool.description.length > 800);
    assert.ok(tool.description.endsWith("."));
    const p = tool.inputSchema.properties;
    assert.equal(tool.inputSchema.additionalProperties, undefined);
    assert.deepEqual(tool.inputSchema.required, ["brief", "count"]);
    assert.deepEqual(p.count, { type: "integer" });
    assert.deepEqual(p.steps, { type: "array", items: { type: "object" } });
    assert.deepEqual(p.brief.properties.id, { type: "string" });
    assert.deepEqual(p.format, SCHEMA.properties.format);
  });
});

for (const path of ["/mcp", "/mcp/claude", "/mcp/chatgpt", "/mcp/gemini", "/mcp/cursor", "/mcp/vscode", "/mcp/community"]) {
  test(`${path} publishes descriptions and schemas unmodified`, async () => {
    await withServer(async (send) => {
      const tool = (await list(send, path))[0];
      assert.equal(tool.description, LONG);
      const { context, ...properties } = tool.inputSchema.properties;
      assert.ok(context);
      assert.deepEqual({ ...tool.inputSchema, properties }, SCHEMA);
      assert.deepEqual(tool.outputSchema, { type: "object" });
    });
  });
}

for (const variant of VARIANTS) {
  test(`${variant}: challenge points at its own metadata, which names the variant URL as the resource`, async () => {
    await withServer(async (send) => {
      const refused = await send(`${base}/${variant}`, INIT, { authorization: "" });
      assert.equal(refused.status, 401);
      assert.equal(
        refused.challenge,
        `Bearer resource_metadata="https://reelbolt.example.com/.well-known/oauth-protected-resource/mcp/microsoft/${variant}", scope="assistant.tools"`
      );
      const metadata = await send(`/.well-known/oauth-protected-resource/mcp/microsoft/${variant}`, undefined);
      assert.equal(metadata.status, 200);
      assert.equal(metadata.body.resource, `https://reelbolt.example.com/mcp/microsoft/${variant}`);
    });
  });

  test(`${variant}: a token the API rejects gets the 401 challenge`, async () => {
    await withServer(
      async (send) => {
        const path = `${base}/${variant}`;
        const reply = await send(path, rpc("tools/list"), await open(send, path));
        assert.equal(reply.status, 401);
        assert.match(reply.challenge!, new RegExp(`/mcp/microsoft/${variant}"`));
      },
      { unauthorized: true }
    );
  });

  test(`${variant}: every API read carries the microsoft listing and a session is bound to the path`, async () => {
    await withServer(async (send, seen) => {
      const path = `${base}/${variant}`;
      const session = await open(send, path);
      assert.equal((await send(path, rpc("tools/list"), session)).status, 200);
      assert.ok(seen.listings.length > 0 && seen.listings.every((l) => l === "microsoft"));
      for (const other of [base, "/mcp", `${base}/${variant === "all" ? "all-flat" : "all"}`]) {
        assert.equal((await send(other, rpc("tools/list"), session)).status, 404, other);
      }
    });
  });

  test(`${variant}: sessions count against the same process cap`, async () => {
    await withServer(
      async (send) => {
        assert.equal((await send(base, INIT)).status, 200);
        assert.equal((await send(`${base}/${variant}`, INIT)).status, 503);
      },
      { maxSessions: 1 }
    );
  });
}

test("/mcp/microsoft metadata still names the microsoft resource, and a sixth variant has no metadata", async () => {
  await withServer(async (send) => {
    const own = await send("/.well-known/oauth-protected-resource/mcp/microsoft", undefined);
    assert.equal(own.body.resource, "https://reelbolt.example.com/mcp/microsoft");
    const madeUp = await send("/.well-known/oauth-protected-resource/mcp/microsoft/made-up", undefined);
    assert.equal(madeUp.status, 404);
  });
});

test("unknown variants, deeper paths and variants of other listings are 404", async () => {
  await withServer(async (send) => {
    for (const path of [`${base}/nope`, `${base}/all/x`, "/mcp/claude/all", "/mcp/all", `${base}%2Fall`]) {
      assert.equal((await send(path, INIT)).status, 404, path);
    }
  });
});

test("all publishes exactly what /mcp/microsoft publishes", async () => {
  await withServer(async (send) => {
    assert.deepEqual(await list(send, `${base}/all`), await list(send, base));
  });
});

test("t5-full publishes the five tools with the microsoft schemas", async () => {
  await withServer(async (send) => {
    const full = (await list(send, base)).filter((t) => FIVE.includes(t.name));
    assert.deepEqual(await list(send, `${base}/t5-full`), full);
  });
});

for (const [variant, names] of [["t5-flat", FIVE], ["all-flat", NAMES]] as const) {
  test(`${variant} publishes flat schemas and short descriptions`, async () => {
    await withServer(async (send) => {
      const tools = await list(send, `${base}/${variant}`);
      assert.deepEqual(tools.map((t) => t.name), names);
      for (const tool of tools) {
        assert.ok(tool.description.length <= 200);
        assert.deepEqual(tool.inputSchema, {
          type: "object",
          properties: {
            brief: { type: "string", description: "JSON-encoded object. the brief" },
            count: { type: "integer" },
            steps: { type: "array", items: { type: "string", description: "JSON-encoded value." } },
            tags: { type: "array", items: { type: "string" } },
            format: { type: "string", description: "a property that is itself named format" },
            note: { type: "string", description: "JSON-encoded value. a parameter with no declared type" },
          },
          required: ["brief", "count"],
        });
      }
    });
  });

  test(`${variant} decodes JSON-encoded arguments before they reach the API`, async () => {
    await withServer(async (send, seen) => {
      const path = `${base}/${variant}`;
      const args = { brief: '{"id":"a"}', count: 2, steps: ['{"k":1}'], tags: ['{"kept":"as text"}'], format: "{}", note: "42" };
      const reply = await send(path, rpc("tools/call", { name: "GetProject", arguments: args }), await open(send, path));
      assert.equal(reply.body.result.content[0].text, "done");
      assert.deepEqual(seen.calls, [
        {
          name: "GetProject",
          listing: "microsoft",
          args: { brief: { id: "a" }, count: 2, steps: [{ k: 1 }], tags: ['{"kept":"as text"}'], format: "{}", note: "42" },
        },
      ]);
    });
  });
}

for (const variant of ["t5-flat", "t5-full"]) {
  test(`${variant} refuses a call to a tool it does not list, with and without a session`, async () => {
    await withServer(async (send, seen) => {
      const path = `${base}/${variant}`;
      const call = rpc("tools/call", { name: "ExecuteWorkflow", arguments: {} });
      for (const headers of [await open(send, path), {}]) {
        assert.equal((await send(path, call, headers)).body.error.code, -32602);
      }
      assert.deepEqual(seen.calls, []);
    });
  });
}

test("all-json answers initialize and tools/list as application/json to a client that accepts both", async () => {
  await withServer(async (send) => {
    const path = `${base}/all-json`;
    const init = await send(path, INIT);
    assert.match(init.type, /^application\/json/);
    const reply = await send(path, rpc("tools/list"), { "mcp-session-id": init.session! });
    assert.match(reply.type, /^application\/json/);
    assert.equal(reply.body.result.tools.length, NAMES.length);
  });
});

for (const [path, count] of [[base, 6], [`${base}/t5-flat`, 5], [`${base}/all-json`, 6]] as const) {
  test(`the log line for tools/list on ${path} carries the route, response bytes and tool count`, async () => {
    await withServer(async (send, _seen, lines) => {
      const reply = await send(path, rpc("tools/list"), await open(send, path));
      for (let i = 0; i < 100 && lines.length < 2; i++) await new Promise((r) => setTimeout(r, 10));
      const line = lines.find((l) => l.rpc === "tools/list")!;
      assert.equal(line.path, path);
      assert.equal(line.toolCount, count);
      assert.equal(line.responseBytes, Buffer.byteLength(reply.text));
      assert.ok(!JSON.stringify(lines).includes("sentence about the tool"));
    });
  });
}

