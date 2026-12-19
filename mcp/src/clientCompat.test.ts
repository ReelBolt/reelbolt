import { strict as assert } from "node:assert";
import { test } from "node:test";
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { ReelBoltApiError, type ReelBoltApiClient } from "./apiClient.js";
import { createHttpServer, type HttpTransportOptions } from "./httpTransport.js";

const OAUTH = {
  resourceUrl: "https://reelbolt.example.com/mcp",
  authorizationServerUrl: "https://reelbolt.example.com",
};
const INPUT_SCHEMA = {
  type: "object",
  properties: {
    projectId: { type: ["string", "null"], format: "uuid", default: null },
    mode: { type: ["string", "null"], enum: ["Fast", "Slow", null] },
    version: { type: "integer", enum: [1, 2] },
    scalar: { type: ["string", "number", "boolean"] },
    value: { anyOf: [{ type: "string" }, { type: "number" }, { type: "null" }] },
    rows: { type: ["array", "null"], items: { type: ["integer", "null"] } },
    type: { type: "string", description: "a property that is itself named type" },
  },
};
const OUTPUT_SCHEMA = { type: "object", properties: { note: { type: ["string", "null"] } } };

function client(seen: Array<string | undefined>, unauthorized = false): ReelBoltApiClient {
  return {
    catalog: async (_token, listing) => {
      if (unauthorized) throw new ReelBoltApiError("nope", 401);
      seen.push(listing);
      return {
        tools: [
          {
            name: "Sample",
            description: "sample",
            title: "Sample",
            inputSchema: INPUT_SCHEMA,
            outputSchema: OUTPUT_SCHEMA,
            annotations: { readOnlyHint: true },
          },
        ],
      } as never;
    },
    callTool: async () => ({ content: [{ type: "text", text: "done" }], isError: false }),
  };
}

async function withServer(
  run: (post: Post, seen: Array<string | undefined>) => Promise<void>,
  options: Partial<HttpTransportOptions> & { unauthorized?: boolean } = {}
): Promise<void> {
  const seen: Array<string | undefined> = [];
  const server = createHttpServer({
    apiClient: client(seen, options.unauthorized),
    oauth: OAUTH,
    log: () => undefined,
    ...options,
  });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  const { port } = server.address() as { port: number };
  const post: Post = (path, body, headers = {}) =>
    new Promise((resolve, reject) => {
      void import("node:http").then((http) => {
        const req = http.request(
          {
            host: "127.0.0.1",
            port,
            path,
            method: "POST",
            headers: { authorization: "Bearer t", "content-type": "application/json", ...headers },
          },
          (res) => {
            let text = "";
            res.on("data", (d: Buffer) => (text += d.toString()));
            res.on("end", () =>
              resolve({
                status: res.statusCode!,
                type: String(res.headers["content-type"] ?? ""),
                session: res.headers["mcp-session-id"] as string | undefined,
                challenge: res.headers["www-authenticate"],
                text,
                message: () =>
                  JSON.parse(text.startsWith("{") ? text : text.split("\n").find((l) => l.startsWith("data:"))!.slice(5)),
              })
            );
          }
        );
        req.on("error", reject);
        req.end(JSON.stringify(body));
      });
    });
  try {
    await run(post, seen);
  } finally {
    server.closeAllConnections();
    server.close();
  }
}

type Reply = {
  status: number;
  type: string;
  session?: string;
  challenge?: string;
  text: string;
  message: () => any;
};
type Post = (path: string, body: unknown, headers?: Record<string, string>) => Promise<Reply>;

const BOTH = { accept: "application/json, text/event-stream" };
const rpc = (method: string, params: unknown = {}) => ({ jsonrpc: "2.0", id: 2, method, params });
const INIT = rpc("initialize", {
  protocolVersion: "2025-06-18",
  capabilities: {},
  clientInfo: { name: "t", version: "1" },
});
const INITIALIZED = { jsonrpc: "2.0", method: "notifications/initialized" };

for (const [label, headers] of [
  ["application/json only", { accept: "application/json" }],
  ["no Accept", {}],
  ["*/*", { accept: "*/*" }],
] as Array<[string, Record<string, string>]>) {
  test(`initialize and tools/list with ${label} are answered as plain JSON`, async () => {
    await withServer(async (post) => {
      const init = await post("/mcp", INIT, headers);
      assert.equal(init.status, 200);
      assert.match(init.type, /^application\/json/);
      assert.equal(JSON.parse(init.text).result.serverInfo.name, "reelbolt");
      const list = await post("/mcp", rpc("tools/list"), { ...headers, "mcp-session-id": init.session! });
      assert.equal(list.status, 200);
      assert.match(list.type, /^application\/json/);
      assert.equal(JSON.parse(list.text).result.tools[0].name, "Sample");
    });
  });
}

test("event-stream only is answered as an event stream", async () => {
  await withServer(async (post) => {
    const init = await post("/mcp", INIT, { accept: "text/event-stream" });
    assert.equal(init.status, 200);
    assert.match(init.type, /^text\/event-stream/);
  });
});

test("an Accept that admits neither representation is still 406", async () => {
  await withServer(async (post) => {
    assert.equal((await post("/mcp", INIT, { accept: "text/html" })).status, 406);
  });
});

test("a client accepting both still gets SSE and the unmodified schemas", async () => {
  await withServer(async (post) => {
    const init = await post("/mcp", INIT, BOTH);
    assert.match(init.type, /^text\/event-stream/);
    const list = await post("/mcp", rpc("tools/list"), { ...BOTH, "mcp-session-id": init.session! });
    assert.match(list.type, /^text\/event-stream/);
    const tool = list.message().result.tools[0];
    assert.deepEqual(tool.inputSchema.properties.projectId, INPUT_SCHEMA.properties.projectId);
    assert.deepEqual(tool.outputSchema, OUTPUT_SCHEMA);
  });
});

test("Microsoft-shaped sequence: JSON Accept, session header never echoed, listing endpoint", async () => {
  await withServer(async (post, seen) => {
    const headers = { accept: "application/json" };
    const path = "/mcp/microsoft";
    assert.equal((await post(path, INIT, headers)).status, 200);
    assert.equal((await post(path, INITIALIZED, headers)).status, 202);
    const list = await post(path, rpc("tools/list"), headers);
    assert.equal(list.status, 200);
    assert.match(list.type, /^application\/json/);
    assert.equal(list.session, undefined);
    assert.equal(seen.at(-1), "microsoft");
    const tool = JSON.parse(list.text).result.tools[0];
    assert.equal(tool.outputSchema, undefined);
    assert.deepEqual(tool.annotations, { readOnlyHint: true });
    const p = tool.inputSchema.properties;
    assert.deepEqual(p.projectId, { type: "string" });
    assert.deepEqual(p.mode, { type: "string", enum: ["Fast", "Slow"] });
    assert.deepEqual(p.version, { type: "integer" });
    assert.deepEqual(p.scalar, { type: "string" });
    assert.deepEqual(p.value, { anyOf: [{ type: "string" }, { type: "number" }] });
    assert.deepEqual(p.rows, { type: "array", items: { type: "integer" } });
    assert.deepEqual(p.type, INPUT_SCHEMA.properties.type);
    const call = await post(path, rpc("tools/call", { name: "Sample", arguments: {} }), headers);
    assert.equal(JSON.parse(call.text).result.content[0].text, "done");
  });
});

test("sessionless requests are limited to a closed set of methods", async () => {
  await withServer(async (post) => {
    for (const method of ["ping", "server/discover", "resources/subscribe", "resources/read", "prompts/get", "made/up"]) {
      assert.equal((await post("/mcp", rpc(method), BOTH)).status, 400, method);
    }
    assert.equal((await post("/mcp", [rpc("tools/list"), rpc("resources/subscribe")], BOTH)).status, 400);
  });
});

test("a sessionless request with a rejected token gets the 401 challenge", async () => {
  await withServer(
    async (post) => {
      const list = await post("/mcp", rpc("tools/list"), { accept: "application/json" });
      assert.equal(list.status, 401);
      assert.match(list.challenge!, /resource_metadata=/);
    },
    { unauthorized: true }
  );
});

test("a sessionless request without a token gets the 401 challenge", async () => {
  await withServer(async (post) => {
    assert.equal((await post("/mcp", rpc("tools/list"), { ...BOTH, authorization: "" })).status, 401);
  });
});

test("sessionless requests count against the session caps and release their slot", async () => {
  await withServer(
    async (post) => {
      for (let i = 0; i < 5; i++) {
        assert.equal((await post("/mcp", rpc("tools/list"), BOTH)).status, 200);
        await new Promise((r) => setTimeout(r, 20));
      }
      assert.equal((await post("/mcp", INIT, BOTH)).status, 200);
      assert.equal((await post("/mcp", rpc("tools/list"), BOTH)).status, 503);
    },
    { maxSessions: 1 }
  );
});

test("a sessionless request whose transport cannot be created gives its slot back", async (t) => {
  t.mock.method(console, "error", () => undefined);
  const connect = t.mock.method(Server.prototype, "connect", async () => {
    throw new Error("cannot connect");
  });
  await withServer(
    async (post) => {
      assert.equal((await post("/mcp", rpc("tools/list"), BOTH)).status, 500);
      connect.mock.restore();
      assert.equal((await post("/mcp", INIT, BOTH)).status, 200);
    },
    { maxSessions: 1 }
  );
});
