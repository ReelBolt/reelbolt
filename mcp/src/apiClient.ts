/**
 * ReelBoltApiClient — the one and only HTTP layer of the MCP proxy.
 *
 * It talks to exactly two Inference API endpoints (contract §3) and does NOTHING
 * else: no tool logic, no argument reshaping, no token verification. The token is
 * passed straight through as `Authorization: Bearer <token>` (contract §9) and the
 * Inference API is the sole authority.
 *
 * Error policy (contract §5, lead guidance): a 2xx response is a *result* and is
 * forwarded untouched (tool-level refusals arrive as 200 + the tool's own text +
 * `isError:false` and must pass through as normal results). A non-2xx response
 * (401/403 bad/insufficient token, 404 unknown tool, 5xx API failure) or an
 * unreachable API or a malformed body is a *transport-level failure* and is thrown
 * so the caller surfaces it as a JSON-RPC error — never a crash, never a
 * swallowed throw.
 */

/**
 * The MCP `annotations` object the Inference API publishes on every catalog entry:
 * a human title plus the four standard hints. Forwarded verbatim; the API is the
 * only place they are decided.
 */
export interface CatalogToolAnnotations {
  title: string;
  readOnlyHint: boolean;
  destructiveHint: boolean;
  idempotentHint: boolean;
  openWorldHint: boolean;
}

export interface CatalogTool {
  name: string;
  description?: string;
  inputSchema?: Record<string, unknown>;
  /** Output schema (JSON Schema object) of a tool whose result has a stable shape; forwarded verbatim (F10). */
  outputSchema?: Record<string, unknown>;
  /** Human title, also repeated inside `annotations.title`. */
  title?: string;
  /** MCP standard hint object (title + four boolean hints). */
  annotations?: CatalogToolAnnotations;
}

export interface CatalogPromptArgument {
  name: string;
  description: string;
  required: boolean;
  /** Stands in when the client sends no value. */
  default: string;
}

/** A ready-made start the API chose for the listing; `text` holds `{argument}` placeholders. */
export interface CatalogPrompt {
  name: string;
  title: string;
  description: string;
  arguments: CatalogPromptArgument[];
  text: string;
}

/** Keeps only well-formed prompts; anything else the API sends is dropped, never forwarded. */
export function readPrompts(value: unknown): CatalogPrompt[] {
  if (!Array.isArray(value)) return [];
  const str = (v: unknown): v is string => typeof v === "string" && v.length > 0;
  const out: CatalogPrompt[] = [];
  for (const raw of value) {
    if (raw === null || typeof raw !== "object") continue;
    const p = raw as Record<string, unknown>;
    if (!str(p.name) || !str(p.text)) continue;
    const args: CatalogPromptArgument[] = [];
    if (Array.isArray(p.arguments)) {
      for (const a of p.arguments) {
        if (a === null || typeof a !== "object") continue;
        const r = a as Record<string, unknown>;
        if (!str(r.name)) continue;
        args.push({
          name: r.name,
          description: typeof r.description === "string" ? r.description : "",
          required: r.required === true,
          default: typeof r.default === "string" ? r.default : "",
        });
      }
    }
    out.push({
      name: p.name,
      title: typeof p.title === "string" ? p.title : p.name,
      description: typeof p.description === "string" ? p.description : "",
      arguments: args,
      text: p.text,
    });
  }
  return out;
}

export interface CatalogResponse {
  tools: CatalogTool[];
  /** The server instructions for the effective MCP listing; the API owns the text. Absent from an older API. */
  instructions?: string;
  /** The listing's ready-made prompts; absent from an older API. */
  prompts?: CatalogPrompt[];
}

/** The tool-call result the API returns; passed through verbatim. */
export interface CallResult {
  content: unknown[];
  isError?: boolean;
  /** The result as a JSON object, for a tool with an output schema (F10); absent otherwise. */
  structuredContent?: Record<string, unknown>;
}

/**
 * The narrow seam the bridge (and the tests) depend on. `token` is the caller's
 * bearer token, forwarded verbatim; `undefined` means "send no Authorization
 * header". `arguments` is forwarded verbatim (minus the bridge's own `context`
 * wrapper, which is stripped by the bridge before this is called).
 */
export const MCP_LISTING_HEADER = "X-ReelBolt-Mcp-Listing";
/** The connected assistant's own name (initialize clientInfo title / name); a display hint only, the API re-sanitizes it. */
export const MCP_CLIENT_TITLE_HEADER = "X-ReelBolt-Mcp-Client-Title";
export const MCP_CLIENT_NAME_HEADER = "X-ReelBolt-Mcp-Client-Name";

/** What `initialize` told us about the client (clientInfo). Display only. */
export interface McpClientIdentity {
  title?: string;
  name?: string;
}

const CLIENT_LABEL_MAX = 64;

/**
 * Makes a clientInfo string safe for an HTTP header: drops control, bidi and zero-width characters and anything
 * non-ASCII-visible-safe is kept only if printable Unicode, collapses whitespace, caps the length. Returns undefined when
 * nothing is left. The header is percent-encoded on the way out so non-Latin names survive.
 */
export function sanitizeClientLabel(value: unknown): string | undefined {
  if (typeof value !== "string") return undefined;
  // Well-formed first: a lone surrogate becomes a space, so normalize and encode never throw.
  const wellFormed = value.slice(0, 1024).replace(/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, " ");
  const cleaned = Array.from(
    wellFormed
      .normalize("NFC")
      // eslint-disable-next-line no-control-regex
      .replace(/[\u0000-\u001F\u007F-\u009F\u00AD\u200B-\u200F\u2028-\u202E\u2060-\u2064\u2066-\u206F\uFEFF\uFFF9-\uFFFB\uFFFD]/g, " ")
      .replace(/\s+/g, " ")
      .trim()
  )
    // Cap by code point, never in the middle of a surrogate pair.
    .slice(0, CLIENT_LABEL_MAX)
    .join("")
    .trim();
  return cleaned.length > 0 ? cleaned : undefined;
}

export interface ReelBoltApiClient {
  /** `signal` (optional) aborts the request, e.g. when the initialize-time read times out. */
  catalog(token: string | undefined, listing?: string, signal?: AbortSignal): Promise<CatalogResponse>;
  callTool(
    name: string,
    toolArguments: Record<string, unknown>,
    context: Record<string, unknown> | undefined,
    token: string | undefined,
    /** Directory-listing id of the endpoint the call came in on; absent on plain /mcp and stdio. */
    listing?: string,
    /** The connected assistant's clientInfo from `initialize`; absent when the client sent none. */
    client?: McpClientIdentity
  ): Promise<CallResult>;
}

/** Thrown for every transport-level failure; the SDK maps it to a JSON-RPC error. */
export class ReelBoltApiError extends Error {
  constructor(
    message: string,
    public readonly status?: number
  ) {
    super(message);
    this.name = "ReelBoltApiError";
  }
}

export interface ApiClientOptions {
  apiBaseUrl: string;
  /** Injectable fetch for tests; defaults to the global fetch. */
  fetchImpl?: typeof fetch;
}

export function createApiClient(options: ApiClientOptions): ReelBoltApiClient {
  const doFetch = options.fetchImpl ?? fetch;
  const base = options.apiBaseUrl.replace(/\/+$/, "");

  async function request(
    path: string,
    method: "GET" | "POST",
    token: string | undefined,
    body?: Record<string, unknown>,
    listing?: string,
    signal?: AbortSignal,
    client?: McpClientIdentity
  ): Promise<{ status: number; statusText: string; ok: boolean; url: string; text: () => Promise<string> }> {
    const url = `${base}${path}`;
    const headers: Record<string, string> = { Accept: "application/json" };
    // A JSON body MUST declare its own media type. Without this, fetch falls back to
    // `Content-Type: text/plain;charset=UTF-8`, and the API's [ApiController] + [FromBody]
    // rejects the POST with 415 Unsupported Media Type. That made every tools/call fail
    // against the real API while tools/list (a GET, no body) worked — so it could not be
    // caught by any test whose fetch stub ignored headers.
    if (body !== undefined) {
      headers["Content-Type"] = "application/json";
    }
    // Forward the bearer token verbatim (contract §9). No parse, no validation.
    if (token) {
      headers["Authorization"] = `Bearer ${token}`;
    }
    // Set by this server from the path the call came in on, never from a client header.
    // The API compares it with the token's `mcpListing` claim and only ever narrows.
    if (listing) {
      headers[MCP_LISTING_HEADER] = listing;
    }
    // The connected assistant's own name, for display next to a staged change. Sanitized, capped and percent-encoded
    // (header values are Latin-1); the API decodes and re-sanitizes it, and reads it on the tool-call route only.
    const clientTitle = sanitizeClientLabel(client?.title);
    const clientName = sanitizeClientLabel(client?.name);
    // A label must never fail a tool call: any encoding error leaves that header out.
    const encoded = (v: string | undefined): string | undefined => {
      try {
        return v ? encodeURIComponent(v) : undefined;
      } catch {
        return undefined;
      }
    };
    const titleHeader = encoded(clientTitle);
    const nameHeader = encoded(clientName);
    if (titleHeader) headers[MCP_CLIENT_TITLE_HEADER] = titleHeader;
    if (nameHeader) headers[MCP_CLIENT_NAME_HEADER] = nameHeader;
    let res: Response;
    try {
      res = await doFetch(url, {
        method,
        headers,
        body: body !== undefined ? JSON.stringify(body) : undefined,
        ...(signal ? { signal } : {}),
      });
    } catch (err) {
      const detail = err instanceof Error ? err.message : String(err);
      console.error(`Inference API unreachable: ${url}`, detail);
      throw new ReelBoltApiError("Inference API unreachable");
    }
    const status = res.status;
    const statusText = res.statusText ?? "";
    return { status, statusText, ok: res.ok, url, text: () => res.text() };
  }

  async function readBody(
    res: { status: number; statusText: string; ok: boolean; url: string; text: () => Promise<string> }
  ): Promise<Record<string, unknown>> {
    if (!res.ok) {
      let detail = "";
      try {
        detail = (await res.text()).slice(0, 200);
      } catch {
        detail = "";
      }
      if (res.status >= 500) {
        console.error(`Inference API returned ${res.status} ${res.statusText} for ${res.url}`, detail);
        throw new ReelBoltApiError(`Inference API returned ${res.status} ${res.statusText}`, res.status);
      }
      throw new ReelBoltApiError(
        `Inference API returned ${res.status} ${res.statusText}${detail ? `: ${detail}` : ""}`,
        res.status
      );
    }
    let raw: string;
    try {
      raw = await res.text();
    } catch (err) {
      throw new ReelBoltApiError(
        `Inference API response body could not be read: ${err instanceof Error ? err.message : String(err)}`
      );
    }
    try {
      const parsed: unknown = JSON.parse(raw);
      if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
        throw new ReelBoltApiError(
          `Inference API returned malformed JSON (expected an object)`
        );
      }
      return parsed as Record<string, unknown>;
    } catch (err) {
      if (err instanceof ReelBoltApiError) throw err;
      throw new ReelBoltApiError(
        `Inference API returned malformed JSON: ${err instanceof Error ? err.message : String(err)}`
      );
    }
  }

  return {
    async catalog(token, listing, signal) {
      const body = await readBody(
        await request("/api/v1/assistant/tool-catalog", "GET", token, undefined, listing, signal)
      );
      if (!Array.isArray(body.tools)) {
        throw new ReelBoltApiError(
          `Inference API tool-catalog response is malformed (expected { "tools": [...] })`
        );
      }
      return {
        tools: body.tools as CatalogTool[],
        ...(typeof body.instructions === "string" && body.instructions.length > 0
          ? { instructions: body.instructions }
          : {}),
        ...(readPrompts(body.prompts).length > 0 ? { prompts: readPrompts(body.prompts) } : {}),
      };
    },

    async callTool(name, args, context, token, listing, client) {
      const payload: Record<string, unknown> = { name, arguments: args };
      // Only forward the context wrapper when the caller supplied one; the API
      // treats it as optional (contract §3/§4).
      if (context && typeof context === "object") {
        payload.context = context;
      }
      const body = await readBody(
        await request("/api/v1/assistant/tool-call", "POST", token, payload, listing, undefined, client)
      );
      if (!Array.isArray(body.content)) {
        throw new ReelBoltApiError(
          `Inference API tool-call response is malformed (expected { "content": [...] })`
        );
      }
      const structured = body.structuredContent;
      return {
        content: body.content as unknown[],
        isError: typeof body.isError === "boolean" ? body.isError : false,
        // Only a plain JSON object is structured content; anything else is dropped (text only).
        ...(structured && typeof structured === "object" && !Array.isArray(structured)
          ? { structuredContent: structured as Record<string, unknown> }
          : {}),
      };
    },
  };
}
