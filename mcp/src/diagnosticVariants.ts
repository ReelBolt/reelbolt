type Schema = Record<string, unknown>;

/** Extra endpoints under `/mcp/microsoft/` that vary one property of the tool list at a time. */
export interface DiagnosticVariant {
  tools?: ReadonlySet<string>;
  flat?: boolean;
  json?: boolean;
}

const FIVE_READ_ONLY_TOOLS: ReadonlySet<string> = new Set([
  "GetCreditBalance",
  "GetProject",
  "ListProjectFiles",
  "ListProjects",
  "ListStyles",
]);

const VARIANTS: ReadonlyMap<string, DiagnosticVariant> = new Map([
  ["t5-flat", { tools: FIVE_READ_ONLY_TOOLS, flat: true }],
  ["t5-full", { tools: FIVE_READ_ONLY_TOOLS }],
  ["all-flat", { flat: true }],
  ["all-json", { json: true }],
  ["all", {}],
]);

export function diagnosticVariant(id: string | undefined): DiagnosticVariant | undefined {
  return id === undefined ? undefined : VARIANTS.get(id);
}

export function isDiagnosticVariant(id: string): boolean {
  return VARIANTS.has(id);
}

function isSchema(value: unknown): value is Schema {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function typeOf(schema: unknown): string | undefined {
  if (!isSchema(schema)) return undefined;
  const types = (Array.isArray(schema.type) ? schema.type : [schema.type]).filter((t) => t !== "null");
  return types.length === 1 && typeof types[0] === "string" ? types[0] : undefined;
}

const SCALARS: ReadonlySet<string | undefined> = new Set(["string", "number", "integer", "boolean"]);
export const SHORT_DESCRIPTION_CHARS = 200;

function flatProperty(schema: unknown): Schema {
  const type = typeOf(schema);
  const given = isSchema(schema) && typeof schema.description === "string" ? schema.description : "";
  const described = (prefix: string): Schema => {
    const description = [prefix, given].filter(Boolean).join(" ").slice(0, SHORT_DESCRIPTION_CHARS);
    return description ? { description } : {};
  };
  if (type === "array") {
    const itemType = typeOf((schema as Schema).items);
    return {
      type,
      items: SCALARS.has(itemType) ? { type: itemType } : { type: "string", description: "JSON-encoded value." },
      ...described(""),
    };
  }
  if (SCALARS.has(type)) return { type, ...described("") };
  return { type: "string", ...described(type === "object" ? "JSON-encoded object." : "JSON-encoded value.") };
}

/** One level of scalar (or array of scalar) parameters; anything richer is declared as JSON text. */
export function flattenInputSchema(schema: unknown): Schema {
  const source = isSchema(schema) && isSchema(schema.properties) ? schema.properties : {};
  const properties = Object.fromEntries(
    Object.entries(source).map(([name, value]) => [name, flatProperty(value)])
  );
  const required = (isSchema(schema) && Array.isArray(schema.required) ? schema.required : []).filter(
    (name): name is string => typeof name === "string" && Object.hasOwn(properties, name)
  );
  return { type: "object", properties, ...(required.length > 0 ? { required } : {}) };
}

function parsedJson(value: unknown): unknown {
  if (typeof value !== "string") return value;
  try {
    return JSON.parse(value) as unknown;
  } catch {
    return value;
  }
}

/** Turns the arguments of a call made against a flattened schema back into the shape the tool declares. */
export function unflattenArguments(
  args: Record<string, unknown>,
  schema: unknown
): Record<string, unknown> {
  const properties = isSchema(schema) && isSchema(schema.properties) ? schema.properties : {};
  return Object.fromEntries(
    Object.entries(args).map(([name, value]) => {
      if (!Object.hasOwn(properties, name)) return [name, value];
      const declared = properties[name];
      const type = typeOf(declared);
      if (SCALARS.has(type)) return [name, value];
      if (type === "array") {
        const list = parsedJson(value);
        if (!Array.isArray(list)) return [name, value];
        return [name, SCALARS.has(typeOf((declared as Schema).items)) ? list : list.map(parsedJson)];
      }
      return [name, type === "object" ? parsedJson(value) : value];
    })
  );
}
