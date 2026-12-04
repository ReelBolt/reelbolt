/**
 * The MCP proxy bridge.
 *
 * This file contains the *only* tool behaviour in the TypeScript layer, and it is
 * deliberately minimal: `tools/list` proxies the Inference API catalog and `tools/call`
 * proxies the Inference API invoke. All tool logic (schema, validation, authority,
 * the 86 tools over MCP) lives in the C# `AssistantMcpToolSurface` /
 * `AssistantToolProvider` — there is no duplicate implementation here, not even the
 * Propose/Apply collapse (contract §1).
 *
 * The single non-trivial thing it does is the `context` wrapper (contract §4): one
 * optional property is injected into every bridged tool's inputSchema, stripped out
 * of the call arguments, and forwarded as the `tool-call` body's `context` field.
 * One wrapper (not three top-level keys) is used precisely because real tools
 * already declare `workflowId`; a guard test asserts no bridged tool declares a
 * property named `context`, which is what makes this safe.
 *
 * Everything else is forwarding: tool arguments pass through verbatim (no reshape,
 * no rename, no nesting), and the bearer token is forwarded verbatim (contract §9).
 */
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import type { RequestHandlerExtra } from "@modelcontextprotocol/sdk/shared/protocol.js";
import type {
  CallToolRequest,
  CallToolResult,
  ListToolsRequest,
  ListToolsResult,
  ServerNotification,
  ServerRequest,
  Tool,
} from "@modelcontextprotocol/sdk/types.js";
import {
  CallToolRequestSchema,
  ErrorCode,
  GetPromptRequestSchema,
  ListPromptsRequestSchema,
  McpError,
  ListResourcesRequestSchema,
  ListResourceTemplatesRequestSchema,
  ListToolsRequestSchema,
  ReadResourceRequestSchema,
  SubscribeRequestSchema,
  UnsubscribeRequestSchema,
} from "@modelcontextprotocol/sdk/types.js";
import type { CatalogPrompt, McpClientIdentity, ReelBoltApiClient } from "./apiClient.js";
import { RUN_URI_TEMPLATE, RunSubscriptions, type SubscriptionCounter, type SubscriptionLimits } from "./runSubscriptions.js";

/**
 * The one optional property injected into every bridged tool's inputSchema
 * (contract §4, verbatim).
 */
export const CONTEXT_WRAPPER: Record<string, unknown> = {
  type: "object",
  additionalProperties: false,
  properties: {
    projectId: { type: "string", format: "uuid" },
    workflowId: { type: "string", format: "uuid" },
    imageDocumentId: { type: "string", format: "uuid" },
    editTimelineId: { type: "string", format: "uuid" },
  },
};

/**
 * Inject the `context` wrapper into a tool's inputSchema and return a new object
 * (never mutates the input). Preserves the original `type`, `required` and
 * `additionalProperties`; only adds `context` to `properties`. A missing or
 * non-object `properties` is created. `context` is never added to `required`.
 */
export function injectContextWrapper(
  inputSchema: unknown
): Tool["inputSchema"] {
  const base: Record<string, unknown> =
    inputSchema !== null &&
    typeof inputSchema === "object" &&
    !Array.isArray(inputSchema)
      ? { ...(inputSchema as Record<string, unknown>) }
      : {};
  if (base.type !== "object") {
    base.type = "object";
  }
  const existingProps: Record<string, unknown> =
    base.properties !== null &&
    typeof base.properties === "object" &&
    !Array.isArray(base.properties)
      ? { ...(base.properties as Record<string, unknown>) }
      : {};
  base.properties = { ...existingProps, context: CONTEXT_WRAPPER };
  return base as Tool["inputSchema"];
}

/**
 * Strip the injected `context` wrapper out of the call arguments. Returns the
 * wrapper (if present) and the remaining arguments, which are forwarded verbatim.
 * The remaining arguments are a shallow copy so the original is never mutated.
 */
export function splitContext(arguments_: Record<string, unknown>): {
  context: Record<string, unknown> | undefined;
  arguments: Record<string, unknown>;
} {
  const { context, ...rest } = arguments_;
  if (context !== null && typeof context === "object" && !Array.isArray(context)) {
    return { context: context as Record<string, unknown>, arguments: rest };
  }
  return { context: undefined, arguments: rest };
}

/** Minimal structural shape of the per-request context the handlers need. */
export interface HandlerContext {
  requestInfo?: { headers?: Record<string, string | string[] | undefined> };
}

/** The generic text, used when the API gives none (an older API, an unknown listing, or no token at initialize). */
export const DEFAULT_INSTRUCTIONS =
  "ReelBolt assistant tools, proxied over the Model Context Protocol. " +
  "Page context (projectId / workflowId / imageDocumentId / editTimelineId) is supplied via the " +
  "optional `context` property; the token is never a tool argument.";

/**
 * The server instructions the Inference API chose for the caller's effective listing, read from the tool
 * catalog. `initialize` is answered once per session and the SDK fixes the text then, so the transport fetches
 * it just before opening the session, and only for a listing endpoint (the path's listing, sent as the listing header).
 * Never throws and never waits long: any failure (no listing, no token, a rejected token, a slow or older API) returns
 * undefined and the generic text is used.
 */
export interface ListingGuidance {
  instructions?: string;
  prompts?: CatalogPrompt[];
}

export async function fetchGuidance(
  apiClient: ReelBoltApiClient,
  token: string | undefined,
  listing: string | undefined,
  timeoutMs = 3000
): Promise<ListingGuidance> {
  if (!token || !listing) return {};
  let timer: ReturnType<typeof setTimeout> | undefined;
  // The timeout aborts the request itself, so a slow API does not leave a fetch running behind the session.
  const abort = new AbortController();
  try {
    const timeout = new Promise<undefined>((resolve) => {
      timer = setTimeout(() => {
        abort.abort();
        resolve(undefined);
      }, timeoutMs);
    });
    const catalog = await Promise.race([apiClient.catalog(token, listing, abort.signal).catch(() => undefined), timeout]);
    return { instructions: catalog?.instructions, prompts: catalog?.prompts };
  } catch {
    return {};
  } finally {
    if (timer) clearTimeout(timer);
  }
}

const MAX_PROMPT_ARGUMENT_CHARS = 200;

/** Fills a prompt's `{argument}` placeholders from the client's values (one line, bounded), else the defaults. */
export function renderPrompt(prompt: CatalogPrompt, values: Record<string, unknown> | undefined): string {
  let text = prompt.text;
  for (const arg of prompt.arguments) {
    const given = values?.[arg.name];
    const clean =
      typeof given === "string" ? given.replace(/\s+/g, " ").trim().slice(0, MAX_PROMPT_ARGUMENT_CHARS) : "";
    text = text.split(`{${arg.name}}`).join(clean || arg.default);
  }
  return text;
}

export interface ProxyServerOptions {
  apiClient: ReelBoltApiClient;
  /** Ready-made prompts for this session (from the API, per listing); the `prompts` capability is advertised only when non-empty. */
  prompts?: CatalogPrompt[];
  /** Server instructions for this session (from the API, per listing); defaults to DEFAULT_INSTRUCTIONS. */
  instructions?: string;
  /**
   * Resolves the caller's bearer token for the current request. For stdio this is
   * a closure over the token read once at startup (REELBOLT_MCP_TOKEN); for HTTP
   * it reads the per-request Authorization header. It is never a tool argument.
   */
  getAuthToken: (extra?: HandlerContext) => string | undefined;
  serverInfo?: { name: string; version: string };
  /** Test seam for the run-subscription bounds; defaults to the MCP_* environment. */
  subscriptionLimits?: SubscriptionLimits;
  subscriptionCounter?: SubscriptionCounter;
  /** Filled by makeProxyServer: lets the HTTP transport ask whether the session has live subscriptions. */
  probe?: { hasLiveSubscriptions?: () => boolean };
}

/**
 * Build a protocol-complete MCP server (SDK `Server`) that proxies the two
 * Inference API endpoints. The SDK handles `initialize`, `notifications/initialized`,
 * `ping` and correct JSON-RPC error codes; we register only `tools/list` and
 * `tools/call`. The `tools` capability is advertised so those handlers are allowed.
 */
/** The connected assistant's clientInfo (title, else name), or undefined when `initialize` gave none. Display only. */
export function clientIdentity(info: { name?: unknown; title?: unknown } | undefined): McpClientIdentity | undefined {
  if (!info) return undefined;
  const title = typeof info.title === "string" && info.title.length > 0 ? info.title : undefined;
  const name = typeof info.name === "string" && info.name.length > 0 ? info.name : undefined;
  return title || name ? { ...(title ? { title } : {}), ...(name ? { name } : {}) } : undefined;
}

export function makeProxyServer(options: ProxyServerOptions): Server {
  const serverInfo = options.serverInfo ?? { name: "reelbolt", version: "0.5.0" };
  const prompts = options.prompts ?? [];
  const server = new Server(serverInfo, {
    capabilities: {
      tools: {},
      resources: { subscribe: true, listChanged: false },
      // Advertised only when the API gave this session prompts (plain /mcp and stdio have none).
      ...(prompts.length > 0 ? { prompts: {} } : {}),
    },
    instructions: options.instructions ?? DEFAULT_INSTRUCTIONS,
  });

  if (prompts.length > 0) {
    server.setRequestHandler(ListPromptsRequestSchema, async () => ({
      prompts: prompts.map((p) => ({
        name: p.name,
        title: p.title,
        description: p.description,
        arguments: p.arguments.map((a) => ({ name: a.name, description: a.description, required: a.required })),
      })),
    }));
    server.setRequestHandler(GetPromptRequestSchema, async (request) => {
      const prompt = prompts.find((p) => p.name === request.params.name);
      if (!prompt) throw new McpError(ErrorCode.InvalidParams, `Unknown prompt: ${request.params.name}`);
      const values = request.params.arguments as Record<string, unknown> | undefined;
      const missing = prompt.arguments.filter((a) => a.required && !values?.[a.name]).map((a) => a.name);
      if (missing.length > 0) {
        throw new McpError(ErrorCode.InvalidParams, `Missing required argument: ${missing.join(", ")}`);
      }
      return {
        description: prompt.description,
        messages: [{ role: "user" as const, content: { type: "text" as const, text: renderPrompt(prompt, values) } }],
      };
    });
  }

  server.setRequestHandler(
    ListToolsRequestSchema,
    async (
      _request: ListToolsRequest,
      extra: RequestHandlerExtra<ServerRequest, ServerNotification>
    ) => {
      const token = options.getAuthToken(extra);
      const catalog = await options.apiClient.catalog(token);
      const result: ListToolsResult = {
        tools: catalog.tools.map((tool) => ({
          name: tool.name,
          description: tool.description,
          // Directory-facing metadata is forwarded verbatim: the C# catalog decides the
          // title and every hint; this layer never invents, renames or infers one.
          title: tool.title,
          annotations: tool.annotations,
          inputSchema: injectContextWrapper(tool.inputSchema),
          // F10: the API decides which tools publish an output schema; forwarded verbatim, never invented here.
          ...(tool.outputSchema && typeof tool.outputSchema === "object"
            ? { outputSchema: tool.outputSchema }
            : {}),
        })) as Tool[],
      };
      return result;
    }
  );

  server.setRequestHandler(
    CallToolRequestSchema,
    async (
      request: CallToolRequest,
      extra: RequestHandlerExtra<ServerRequest, ServerNotification>
    ) => {
      const token = options.getAuthToken(extra);
      const rawArgs = request.params.arguments ?? {};
      const { context, arguments: forwarded } = splitContext(rawArgs);
      const result = await options.apiClient.callTool(
        request.params.name,
        forwarded,
        context,
        token,
        undefined,
        clientIdentity(server.getClientVersion())
      );
      // The API returns the SDK content-block shape; map it to CallToolResult.
      return {
        content: withResourceLinks(
          request.params.name,
          toMcpContent(result.content as CallToolResult["content"]),
          result.isError
        ),
        isError: result.isError,
        // F10: next to the unchanged text block, only when the API sent a valid object.
        ...(result.structuredContent && !result.isError ? { structuredContent: result.structuredContent } : {}),
      };
    }
  );

  // Run notifications (see runSubscriptions.ts). Every read is an authorized
  // GetExecutionStatus call with the caller's token; resources/list never enumerates.
  const runs = new RunSubscriptions(
    server,
    options.apiClient,
    options.subscriptionLimits,
    options.subscriptionCounter
  );
  server.onclose = () => runs.closeAll();
  if (options.probe) options.probe.hasLiveSubscriptions = () => runs.size > 0;

  server.setRequestHandler(ListResourcesRequestSchema, async () => ({ resources: [] }));
  server.setRequestHandler(ListResourceTemplatesRequestSchema, async () => ({
    resourceTemplates: [
      {
        uriTemplate: RUN_URI_TEMPLATE,
        name: "ReelBolt workflow run",
        description:
          "Live status of one workflow execution (JSON). Optional ?project={projectId}. Subscribe to be notified on change.",
        mimeType: "application/json",
      },
    ],
  }));
  server.setRequestHandler(ReadResourceRequestSchema, async (request, extra) => {
    const text = await runs.read(request.params.uri, options.getAuthToken(extra));
    return { contents: [{ uri: request.params.uri, mimeType: "application/json", text }] };
  });
  server.setRequestHandler(SubscribeRequestSchema, async (request, extra) => {
    const pt = request.params._meta?.progressToken;
    await runs.subscribe(request.params.uri, options.getAuthToken(extra), pt);
    return {};
  });
  server.setRequestHandler(UnsubscribeRequestSchema, async (request, extra) => {
    runs.unsubscribe(request.params.uri, options.getAuthToken(extra));
    return {};
  });

  return server;
}

/** Largest base64 image the bridge passes on (about 1.2 MB of JPEG); a bigger or malformed block is dropped. */
const MAX_IMAGE_BASE64_CHARS = 1_400_000;

/**
 * Maps the API's content blocks to MCP content. Text and other blocks pass through verbatim; an `image` block
 * (the C# tool-call route's frames, F11) becomes exactly `{ type: "image", data, mimeType }` with base64 `data`,
 * and one that is malformed (no data, no image mime type, not base64, too large) is dropped rather than sent.
 */
export function toMcpContent(content: CallToolResult["content"]): CallToolResult["content"] {
  if (!Array.isArray(content)) {
    return content;
  }
  const out: CallToolResult["content"] = [];
  for (const block of content) {
    if ((block as { type?: unknown } | null)?.type !== "image") {
      out.push(block);
      continue;
    }
    const { data, mimeType } = block as { data?: unknown; mimeType?: unknown };
    if (
      typeof data === "string" &&
      data.length > 0 &&
      data.length <= MAX_IMAGE_BASE64_CHARS &&
      /^[A-Za-z0-9+/]+={0,2}$/.test(data) &&
      typeof mimeType === "string" &&
      /^image\/(jpeg|png)$/.test(mimeType)
    ) {
      out.push({ type: "image", data, mimeType });
    }
  }
  return out;
}

/**
 * A GetOutput result that carries an output link is also emitted as MCP `resource_link`
 * content items (spec 2025-06-18: type, uri, name, optional mimeType/description), so a
 * client can show the file without parsing the JSON text. The text block is left as is.
 *
 * Two links at most: `link.url` (the signed capability URL, about 15 minutes, no sign-in)
 * and `appLink` (lasting; needs a normal sign-in to open, carries no token).
 */
export function withResourceLinks(
  toolName: string,
  content: CallToolResult["content"],
  isError: boolean | undefined
): CallToolResult["content"] {
  if (toolName !== "GetOutput" || isError || !Array.isArray(content)) {
    return content;
  }
  const extra: CallToolResult["content"] = [];
  for (const block of content) {
    if (block?.type !== "text" || typeof block.text !== "string") continue;
    let parsed: unknown;
    try {
      parsed = JSON.parse(block.text);
    } catch {
      continue;
    }
    const doc = parsed as {
      output?: { name?: unknown; mimeType?: unknown };
      link?: { url?: unknown; expiresAt?: unknown };
      appLink?: unknown;
    } | null;
    if (!doc || typeof doc !== "object") continue;
    const name =
      typeof doc.output?.name === "string" && doc.output.name ? doc.output.name : "output";
    const mimeType =
      typeof doc.output?.mimeType === "string" && doc.output.mimeType
        ? doc.output.mimeType
        : undefined;
    if (typeof doc.link?.url === "string" && doc.link.url) {
      const expires = typeof doc.link.expiresAt === "string" ? ` (expires ${doc.link.expiresAt})` : "";
      extra.push({
        type: "resource_link",
        uri: doc.link.url,
        name,
        ...(mimeType ? { mimeType } : {}),
        description: `Download link that works without signing in${expires}`,
      });
    }
    if (typeof doc.appLink === "string" && doc.appLink) {
      extra.push({
        type: "resource_link",
        uri: doc.appLink,
        name: `${name} in the app`,
        mimeType: "text/html",
        description: "Lasting link in the ReelBolt app; opening it needs a normal sign-in",
      });
    }
  }
  return extra.length ? [...content, ...extra] : content;
}

/**
 * Extract the bearer token from a per-request header map (HTTP transport). Never
 * parses, decodes or validates the token — it is forwarded verbatim (contract §9).
 */
export function readBearerToken(
  headers: Record<string, string | string[] | undefined> | undefined
): string | undefined {
  if (!headers) {
    return undefined;
  }
  const value = headers.authorization ?? headers.Authorization;
  if (typeof value !== "string") {
    return undefined;
  }
  const match = value.match(/^Bearer\s+(.+)$/i);
  return match ? match[1] : undefined;
}
