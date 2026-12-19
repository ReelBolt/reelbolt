import type * as http from "node:http";

const SESSIONLESS_METHODS = new Set([
  "notifications/initialized",
  "tools/list",
  "tools/call",
  "resources/list",
  "resources/templates/list",
]);

/** True when every message of the body is one that can be served on its own, without a session. */
export function isSessionlessBody(body: unknown): boolean {
  const messages = Array.isArray(body) ? body : [body];
  return (
    messages.length > 0 &&
    messages.every((message) => {
      const method = (message as { method?: unknown } | null)?.method;
      return typeof method === "string" && SESSIONLESS_METHODS.has(method);
    })
  );
}

function setAccept(req: http.IncomingMessage, value: string): void {
  req.headers.accept = value;
  for (let i = req.rawHeaders.length - 2; i >= 0; i -= 2) {
    if (req.rawHeaders[i].toLowerCase() === "accept") req.rawHeaders.splice(i, 2);
  }
  req.rawHeaders.push("Accept", value);
}

function responseMessages(sse: string): unknown[] {
  const messages: unknown[] = [];
  for (const event of sse.split(/\r?\n\r?\n/)) {
    const data = event
      .split(/\r?\n/)
      .filter((line) => line.startsWith("data:"))
      .map((line) => line.slice(5).trimStart())
      .join("\n");
    if (!data) continue;
    const message = JSON.parse(data) as Record<string, unknown>;
    if ("result" in message || "error" in message) messages.push(message);
  }
  return messages;
}

function answerAsJson(res: http.ServerResponse, batch: boolean): void {
  type Call = (...args: unknown[]) => unknown;
  const writeHead = res.writeHead.bind(res) as Call;
  const write = res.write.bind(res) as Call;
  const end = res.end.bind(res) as Call;
  const flushHeaders = res.flushHeaders.bind(res);
  let headers: Record<string, unknown> | undefined;
  const chunks: Buffer[] = [];
  const keep = (chunk: unknown): void => {
    if (typeof chunk === "string") chunks.push(Buffer.from(chunk));
    else if (chunk instanceof Uint8Array) chunks.push(Buffer.from(chunk));
  };

  res.writeHead = ((...args: unknown[]) => {
    const given = (typeof args[1] === "object" ? args[1] : args[2]) as Record<string, unknown> | undefined;
    const lowered = Object.fromEntries(Object.entries(given ?? {}).map(([k, v]) => [k.toLowerCase(), v]));
    const type = String(lowered["content-type"] ?? res.getHeader("content-type") ?? "");
    if (args[0] === 200 && type.startsWith("text/event-stream")) {
      headers = lowered;
      return res;
    }
    return writeHead(...args);
  }) as typeof res.writeHead;
  res.flushHeaders = () => {
    if (!headers) flushHeaders();
  };
  res.write = ((...args: unknown[]) => {
    if (!headers) return write(...args);
    keep(args[0]);
    const done = args.find((a) => typeof a === "function") as (() => void) | undefined;
    if (done) process.nextTick(done);
    return true;
  }) as typeof res.write;
  res.end = ((...args: unknown[]) => {
    if (!headers) return end(...args);
    keep(args[0]);
    const messages = responseMessages(Buffer.concat(chunks).toString());
    const body = messages.length === 0 ? "" : JSON.stringify(batch ? messages : messages[0]);
    const { "content-type": _type, "content-length": _length, "transfer-encoding": _encoding, ...rest } = headers;
    headers = undefined;
    writeHead(200, { ...rest, "content-type": "application/json", "content-length": Buffer.byteLength(body) });
    return end(body);
  }) as typeof res.end;
}

/**
 * The SDK transport refuses a POST unless Accept names both `application/json` and `text/event-stream`.
 * A request that would be refused for that reason, but does admit one of the two, is served: as
 * plain JSON unless it asked for an event stream. A request naming both is not touched.
 */
export function negotiatePostAccept(
  req: http.IncomingMessage,
  res: http.ServerResponse,
  body: unknown,
  forceJson = false
): void {
  if (req.method !== "POST") return;
  const accept = (req.headers.accept ?? "").toLowerCase();
  const json = accept.includes("application/json");
  const sse = accept.includes("text/event-stream");
  if (json && sse) {
    if (forceJson) answerAsJson(res, Array.isArray(body));
    return;
  }
  if (accept && !json && !sse && !accept.includes("*/*")) return;
  setAccept(req, "application/json, text/event-stream");
  if (!sse || forceJson) answerAsJson(res, Array.isArray(body));
}

type Schema = Record<string, unknown>;

const MAX_MICROSOFT_DESCRIPTION_CHARS = 1024;
const KEYWORDS_OUTSIDE_MANIFEST = ["format", "additionalProperties", "minimum", "maximum", "minItems"];

/** Cuts a description to at most `max` characters, at the last sentence end that keeps most of it. */
export function shortenDescription(text: string, max = MAX_MICROSOFT_DESCRIPTION_CHARS): string {
  if (text.length <= max) return text;
  const head = text.slice(0, max).replace(/[\uD800-\uDBFF]$/, "");
  const sentence = head.lastIndexOf(". ");
  return sentence >= max / 2 ? head.slice(0, sentence + 1) : head;
}

function isSchema(value: unknown): value is Schema {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

/**
 * Rewrites a JSON Schema into the subset Microsoft's connector clients read: one `type` per node,
 * no `null` branches, enums of strings only, and none of the value constraints the plugin manifest
 * has no keyword for. The input is not mutated.
 */
export function toMicrosoftSchema(schema: unknown): unknown {
  if (!isSchema(schema)) return schema;
  const out: Schema = { ...schema };
  for (const keyword of KEYWORDS_OUTSIDE_MANIFEST) delete out[keyword];
  if (typeof out.description === "string") out.description = shortenDescription(out.description);
  if (Array.isArray(out.type)) {
    const types = out.type.filter((t) => t !== "null");
    out.type = types.includes("number") && types.includes("integer") ? "number" : types[0];
    if (out.default === null) delete out.default;
  }
  if (Array.isArray(out.enum)) {
    const values = out.enum.filter((v) => v !== null);
    if (values.length > 0 && values.every((v) => typeof v === "string")) out.enum = values;
    else delete out.enum;
  }
  for (const union of ["anyOf", "oneOf", "allOf"]) {
    const members = out[union];
    if (Array.isArray(members)) {
      out[union] = members.filter((m) => !(isSchema(m) && m.type === "null")).map(toMicrosoftSchema);
    }
  }
  if (isSchema(out.properties)) {
    out.properties = Object.fromEntries(
      Object.entries(out.properties).map(([name, value]) => [name, toMicrosoftSchema(value)])
    );
  }
  if (isSchema(out.items)) out.items = toMicrosoftSchema(out.items);
  return out;
}
