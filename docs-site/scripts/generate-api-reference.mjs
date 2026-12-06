import { mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..', '..');
const specPath = join(root, 'docs', 'public-api', 'openapi-v1.json');
const outDir = join(root, 'docs', 'user-guide', 'api', 'reference');
const methods = ['get', 'post', 'put', 'patch', 'delete'];
const maxDepth = 3;

const resourceTitles = {
  agents: 'Agents',
  avatarLibrary: 'Avatar library',
  catalog: 'Step catalog',
  files: 'Files',
  marketplace: 'Marketplace',
  me: 'Current key',
  media: 'Media',
  oauth: 'Sign-in tokens',
  outputs: 'Outputs',
  pictureDocuments: 'Pictures',
  projectFolders: 'Project folders',
  projectTags: 'Project tags',
  projects: 'Projects',
  runRequests: 'Run requests',
  runs: 'Runs',
  socialAccounts: 'Social accounts',
  socialPosts: 'Social posts',
  soundEffects: 'Sound effects',
  styles: 'Styles',
  templates: 'Templates',
  timelines: 'Timelines',
  usage: 'Usage',
  voices: 'Voices',
  webhooks: 'Webhooks',
  workflows: 'Workflows',
};

const spec = JSON.parse(readFileSync(specPath, 'utf8'));
const schemas = spec.components?.schemas ?? {};

const compare = (a, b) => (a < b ? -1 : a > b ? 1 : 0);
const kebab = (name) => name.replace(/([a-z0-9])([A-Z])/g, '$1-$2').toLowerCase();
const humanize = (name) => {
  const words = name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
};
const slug = (text) => text.toLowerCase().replace(/[^\p{L}\p{N}\s_-]/gu, '').trim().replace(/\s+/g, '-');
const cell = (text) => String(text ?? '').replace(/\\/g, '\\\\').replace(/\|/g, '\\|').replace(/\s*\n\s*/g, ' ').trim();
const code = (text) => '`' + String(text).replace(/`/g, "'") + '`';
const json = (value) => JSON.stringify(value, null, 2);

const resolveRef = (node) => {
  let current = node;
  const seen = new Set();
  while (current && current.$ref) {
    const name = current.$ref.split('/').pop();
    if (seen.has(name)) return { node: {}, name };
    seen.add(name);
    current = schemas[name];
  }
  return { node: current ?? {}, name: node?.$ref ? node.$ref.split('/').pop() : undefined };
};

const typeLabel = (node) => {
  if (!node) return 'any';
  if (node.$ref) {
    const { node: target, name } = resolveRef(node);
    if (target.enum) return enumLabel(target);
    if (target.type && target.type !== 'object' && target.type !== 'array') return scalarLabel(target);
    return name;
  }
  if (node.enum) return enumLabel(node);
  if (node.type === 'array') return `array of ${typeLabel(node.items)}`;
  if (node.type === 'object') {
    if (node.additionalProperties && node.additionalProperties !== true) return `map of ${typeLabel(node.additionalProperties)}`;
    return 'object';
  }
  if (node.type) return scalarLabel(node);
  for (const key of ['oneOf', 'anyOf', 'allOf']) {
    if (node[key]) return node[key].map(typeLabel).join(' or ');
  }
  return 'any';
};
const scalarLabel = (node) => (node.format ? `${node.type} (${node.format})` : node.type);
const enumLabel = (node) => `${node.type ?? 'string'}: ${node.enum.map((value) => JSON.stringify(value)).join(', ')}`;

const fieldRows = (node, prefix, depth, trail, rows) => {
  const { node: target, name } = resolveRef(node);
  if (name && trail.includes(name)) return;
  const nextTrail = name ? [...trail, name] : trail;
  if (target.type === 'array' && target.items) {
    fieldRows(target.items, `${prefix}[]`, depth, nextTrail, rows);
    return;
  }
  const properties = target.properties ?? {};
  const required = new Set(target.required ?? []);
  for (const key of Object.keys(properties).sort(compare)) {
    const property = properties[key];
    const path = prefix ? `${prefix}.${key}` : key;
    const { node: inner } = resolveRef(property);
    const nullable = property.nullable || inner.nullable;
    const note = [required.has(key) ? 'required' : '', nullable ? 'nullable' : '', property.description ?? inner.description ?? '']
      .filter(Boolean)
      .join('. ');
    rows.push(`| ${code(path)} | ${cell(typeLabel(property))} | ${cell(note)} |`);
    const hasChildren = inner.properties || (inner.type === 'array' && inner.items);
    if (hasChildren && depth < maxDepth) fieldRows(property, path, depth + 1, nextTrail, rows);
  }
};

const schemaTable = (node) => {
  const rows = [];
  fieldRows(node, '', 1, [], rows);
  if (rows.length === 0) return '';
  return ['| Field | Type | Notes |', '| --- | --- | --- |', ...rows].join('\n');
};

const bodyChoice = (content) => {
  const types = Object.keys(content ?? {}).sort(compare);
  const media = types.includes('application/json') ? 'application/json' : types[0];
  return media ? { media, entry: content[media] } : undefined;
};

const splitError = (description) => {
  const match = /^([a-z][a-z0-9_]*):\s*(.*)$/i.exec(description ?? '');
  return match ? { code: match[1], meaning: match[2] } : { code: '', meaning: description ?? '' };
};

const exampleOf = (entry) => (entry && entry.example !== undefined ? entry.example : undefined);

const curlFor = (operation) => {
  const path = operation.path.replace('/api/public/v1', '').replace(/\{(\w+)\}/g, (_, name) => `$${name.replace(/([a-z0-9])([A-Z])/g, '$1_$2').toUpperCase()}`);
  const lines = [`curl -s -X ${operation.method.toUpperCase()} "$REELBOLT${path}" \\`, '  -H "Authorization: Bearer $REELBOLT_KEY"'];
  const chosen = bodyChoice(operation.requestBody?.content);
  if (chosen && chosen.media === 'application/json') {
    lines[1] += ' \\';
    lines.push('  -H "Content-Type: application/json" \\', "  -d '<body>'");
  }
  return lines.join('\n');
};

const operations = [];
for (const path of Object.keys(spec.paths).sort(compare)) {
  for (const method of methods) {
    const operation = spec.paths[path][method];
    if (!operation) continue;
    operations.push({ ...operation, path, method });
  }
}

const groups = new Map();
for (const operation of operations) {
  const resource = operation.operationId.split('.')[0];
  if (!groups.has(resource)) groups.set(resource, []);
  groups.get(resource).push(operation);
}
const resources = [...groups.keys()].sort((a, b) => compare(resourceTitles[a] ?? humanize(a), resourceTitles[b] ?? humanize(b)));
const pageFile = (resource) => `${kebab(resource)}.md`;
const titleOf = (resource) => resourceTitles[resource] ?? humanize(resource);

const renderOperation = (operation) => {
  const out = [];
  out.push(`## ${operation.operationId}`, '');
  out.push(`${code(operation.method.toUpperCase() + ' ' + operation.path)}`, '');
  if (operation.description) out.push(operation.description.trim(), '');
  const scopes = operation['x-required-scopes'] ?? [];
  out.push(`Scopes: ${scopes.length ? scopes.map(code).join(', ') : 'none'}`, '');

  const parameters = operation.parameters ?? [];
  if (parameters.length) {
    out.push('Parameters', '', '| Name | In | Type | Required | Notes |', '| --- | --- | --- | --- | --- |');
    for (const parameter of parameters) {
      out.push(`| ${code(parameter.name)} | ${parameter.in} | ${cell(typeLabel(parameter.schema))} | ${parameter.required ? 'yes' : 'no'} | ${cell(parameter.description)} |`);
    }
    out.push('');
  }

  const chosen = bodyChoice(operation.requestBody?.content);
  if (chosen) {
    out.push(`Request body (${code(chosen.media)}${operation.requestBody.required ? ', required' : ''})`, '');
    const table = chosen.entry.schema ? schemaTable(chosen.entry.schema) : '';
    if (table) out.push(table, '');
    const example = exampleOf(chosen.entry);
    if (example !== undefined) out.push('```json', json(example), '```', '');
  }

  out.push('Request', '', '```bash', curlFor(operation), '```', '');

  const success = Object.keys(operation.responses).filter((status) => status.startsWith('2')).sort(compare);
  const failures = Object.keys(operation.responses).filter((status) => !status.startsWith('2')).sort(compare);
  for (const status of success) {
    const response = operation.responses[status];
    const picked = bodyChoice(response.content);
    out.push(`Response ${status}${response.description ? ` ${cell(response.description)}` : ''}`, '');
    if (!picked) continue;
    const table = picked.entry.schema ? schemaTable(picked.entry.schema) : '';
    if (table) out.push(table, '');
    const example = exampleOf(picked.entry);
    if (example !== undefined) out.push('```json', json(example), '```', '');
  }
  if (failures.length) {
    out.push('Errors', '', '| Status | Code | Meaning |', '| --- | --- | --- |');
    for (const status of failures) {
      const { code: errorCode, meaning } = splitError(operation.responses[status].description);
      out.push(`| ${status} | ${errorCode ? code(errorCode) : ''} | ${cell(meaning)} |`);
    }
    out.push('');
  }
  return out.join('\n');
};

const frontMatter = (title, position, description) =>
  ['---', `title: ${JSON.stringify(title)}`, `sidebar_position: ${position}`, `description: ${JSON.stringify(description)}`, '---', ''].join('\n');

const pages = new Map();
resources.forEach((resource, index) => {
  const list = groups.get(resource).slice().sort((a, b) => compare(a.operationId, b.operationId));
  const title = titleOf(resource);
  const body = [
    frontMatter(title, index + 2, `Every ${title.toLowerCase()} operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes.`),
    `# ${title}`,
    '',
    'This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.',
    '',
    'All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.',
    '',
    ...list.map(renderOperation),
  ].join('\n');
  pages.set(pageFile(resource), body.replace(/\n{3,}/g, '\n\n').trimEnd() + '\n');
});

const overview = [
  frontMatter('All operations', 1, 'Every operation of the ReelBolt API by name, method, path and scope, with links to the generated reference pages.'),
  '# All operations',
  '',
  `This page is generated from the published API description (${operations.length} operations). Do not edit it by hand.`,
  '',
  'Each row links to the operation on its resource page. The same names are the command names of the `reelbolt` command-line tool.',
  '',
  ...resources.flatMap((resource) => {
    const list = groups.get(resource).slice().sort((a, b) => compare(a.operationId, b.operationId));
    return [
      `## ${titleOf(resource)}`,
      '',
      '| Operation | Method and path | Scopes |',
      '| --- | --- | --- |',
      ...list.map(
        (operation) =>
          `| [${code(operation.operationId)}](./${kebab(resource)}.md#${slug(operation.operationId)}) | ${code(operation.method.toUpperCase() + ' ' + operation.path.replace('/api/public/v1', ''))} | ${(operation['x-required-scopes'] ?? []).map(code).join(', ')} |`,
      ),
      '',
    ];
  }),
]
  .join('\n')
  .replace(/\n{3,}/g, '\n\n')
  .trimEnd() + '\n';
pages.set('operations.md', overview);

const category = json({ label: 'Generated reference', position: 8, link: null }) + '\n';

mkdirSync(outDir, { recursive: true });
for (const file of readdirSync(outDir)) rmSync(join(outDir, file), { recursive: true, force: true });
writeFileSync(join(outDir, '_category_.json'), category);
for (const [file, content] of [...pages].sort((a, b) => compare(a[0], b[0]))) writeFileSync(join(outDir, file), content);
console.log(`generate-api-reference: ${operations.length} operations, ${pages.size} pages`);
