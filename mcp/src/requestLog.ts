import type * as http from "node:http";
import { PROTECTED_RESOURCE_METADATA_PATH } from "./oauth.js";

type Route = { kind: string; listing?: string; variant?: string };

export type LogSink = (line: string) => void;

const MAX_TEXT = 200;
const SAFE_METHOD = /^[a-zA-Z0-9_./-]{1,64}$/;
const SAFE_VERSION = /^[0-9A-Za-z.-]{1,32}$/;
const MAX_SNIFFED_BYTES = 2048;
const MAX_COUNTED_BYTES = 4 * 1024 * 1024;

function loggedPath(rawPath: string, route: Route): string | undefined {
  const suffix = (route.listing ? `/${route.listing}` : "") + (route.variant ? `/${route.variant}` : "");
  if (route.kind === "mcp") return `/mcp${suffix}`;
  if (route.kind === "metadata") {
    if (route.listing) return `${PROTECTED_RESOURCE_METADATA_PATH}/mcp${suffix}`;
    return rawPath.replace(/\/$/, "") === PROTECTED_RESOURCE_METADATA_PATH
      ? PROTECTED_RESOURCE_METADATA_PATH
      : `${PROTECTED_RESOURCE_METADATA_PATH}/mcp`;
  }
  if (route.kind !== "none") return undefined;
  if (rawPath.startsWith(PROTECTED_RESOURCE_METADATA_PATH)) return `${PROTECTED_RESOURCE_METADATA_PATH}/*`;
  if (rawPath.startsWith("/mcp")) return "/mcp/*";
  return undefined;
}

function jsonRpcMessages(text: string): unknown[] {
  const messages: unknown[] = [];
  const payloads = text.startsWith("{") || text.startsWith("[")
    ? [text]
    : text.split("\n").filter((line) => line.startsWith("data:")).map((line) => line.slice(5));
  for (const payload of payloads) {
    try {
      const parsed: unknown = JSON.parse(payload);
      messages.push(...(Array.isArray(parsed) ? parsed : [parsed]));
    } catch {
      continue;
    }
  }
  return messages;
}

function topLevelErrorCode(text: string): number | undefined {
  for (const message of jsonRpcMessages(text)) {
    const code = (message as { error?: { code?: unknown } } | null)?.error?.code;
    if (typeof code === "number" && Number.isInteger(code)) return code;
  }
  return undefined;
}

function listedToolCount(text: string): number | undefined {
  for (const message of jsonRpcMessages(text)) {
    const tools = (message as { result?: { tools?: unknown } } | null)?.result?.tools;
    if (Array.isArray(tools)) return tools.length;
  }
  return undefined;
}

function headerText(value: string | string[] | undefined): string | undefined {
  if (value === undefined) return undefined;
  return String(value).replace(/\p{Cc}/gu, "").slice(0, MAX_TEXT);
}

/** The JSON-RPC method name(s) of a parsed body, reduced to names that are safe to log. */
export function loggedRpcMethods(body: unknown): string | undefined {
  if (body === undefined) return undefined;
  const messages = Array.isArray(body) ? body : [body];
  return messages
    .slice(0, 50)
    .map((message) => {
      const method = (message as { method?: unknown } | null)?.method;
      return typeof method === "string" && SAFE_METHOD.test(method) ? method : "other";
    })
    .join(",")
    .slice(0, MAX_TEXT);
}

export interface RequestLogEntry {
  setBody(body: unknown): void;
}

/**
 * Arranges one JSON line for this request, written when the response finishes or the client goes away.
 * Only the route, method names, status and a few sanitised headers are recorded: never credentials,
 * session ids, query strings or message content.
 */
export function startRequestLog(
  req: http.IncomingMessage,
  res: http.ServerResponse,
  rawPath: string,
  route: Route,
  sink: LogSink
): RequestLogEntry {
  const path = loggedPath(rawPath, route);
  if (path === undefined) return { setBody: () => undefined };
  const startedAt = Date.now();
  const accept = headerText(req.headers.accept);
  let rpc: string | undefined;
  let rpcError: number | undefined;
  let responseBytes = 0;
  const listed: Buffer[] = [];
  const measure = (chunk: unknown): void => {
    if (rpc !== "tools/list") return;
    const bytes = typeof chunk === "string" ? Buffer.from(chunk) : chunk instanceof Uint8Array ? Buffer.from(chunk) : undefined;
    if (!bytes) return;
    responseBytes += bytes.byteLength;
    if (responseBytes <= MAX_COUNTED_BYTES) listed.push(bytes);
  };

  const sniff = (chunk: unknown): void => {
    if (rpcError !== undefined) return;
    let text: string;
    if (typeof chunk === "string") {
      if (chunk.length > MAX_SNIFFED_BYTES) return;
      text = chunk;
    } else if (chunk instanceof Uint8Array) {
      if (chunk.byteLength > MAX_SNIFFED_BYTES) return;
      text = Buffer.from(chunk.buffer, chunk.byteOffset, chunk.byteLength).toString();
    } else return;
    rpcError = topLevelErrorCode(text);
  };
  const write = res.write.bind(res) as (...args: unknown[]) => boolean;
  const end = res.end.bind(res) as (...args: unknown[]) => http.ServerResponse;
  res.write = ((...args: unknown[]) => {
    sniff(args[0]);
    measure(args[0]);
    return write(...args);
  }) as typeof res.write;
  res.end = ((...args: unknown[]) => {
    sniff(args[0]);
    measure(args[0]);
    return end(...args);
  }) as typeof res.end;

  res.once("close", () => {
    const version = req.headers["mcp-protocol-version"];
    sink(
      JSON.stringify({
        ts: new Date(startedAt).toISOString(),
        method: req.method,
        path,
        rpc,
        status: res.headersSent ? res.statusCode : null,
        rpcError,
        ...(rpc === "tools/list"
          ? { responseBytes, toolCount: listedToolCount(Buffer.concat(listed).toString()) }
          : {}),
        durationMs: Date.now() - startedAt,
        userAgent: headerText(req.headers["user-agent"]),
        accept,
        protocolVersion:
          version === undefined ? undefined : SAFE_VERSION.test(String(version)) ? String(version) : "other",
        hasSession: req.headers["mcp-session-id"] !== undefined,
        ...(res.writableFinished ? {} : { aborted: true }),
      })
    );
  });
  return {
    setBody: (body) => {
      rpc = loggedRpcMethods(body);
    },
  };
}
