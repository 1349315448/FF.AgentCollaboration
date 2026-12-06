import { createInterface } from 'node:readline';

export class ToolError extends Error {}

export function assert(condition, message) {
  if (!condition) throw new ToolError(message);
}

export function versionNumber(input) {
  assert(typeof input === 'string' && /^(?:0|[1-9]\d{0,8})(?:\.(?:0|[1-9]\d{0,8})){2,3}$/.test(input),
    '请填写版本号，例如 1.0.32');
  return input;
}

export function tool(description, properties, required, run) {
  return { description, inputSchema: { type: 'object', properties, required, additionalProperties: false }, run };
}

const protocolVersions = ['2024-11-05', '2025-03-26', '2025-06-18', '2025-11-25'];

export async function serve(name, tools) {
  const inventory = Object.entries(tools).map(([name, { description, inputSchema }]) => ({
    name, description, inputSchema,
  }));
  const lineReader = createInterface({ input: process.stdin, crlfDelay: Infinity });
  const send = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\n');
  const error = (id, code, message) => send({ id, error: { code, message } });

  for await (const line of lineReader) {
    let request;
    try {
      if (line.length > 262144) throw new Error();
      request = JSON.parse(line);
    } catch {
      error(null, -32700, 'JSON 请求格式无效或超过上限');
      continue;
    }
    if (request?.jsonrpc !== '2.0' || typeof request.method !== 'string' ||
        (request.id !== undefined && request.id !== null && !['string', 'number'].includes(typeof request.id))) {
      error(null, -32600, 'JSON-RPC 请求无效');
      continue;
    }
    if (!Object.hasOwn(request, 'id')) continue;
    const { id, method, params } = request;
    if (method === 'initialize') {
      const requested = params?.protocolVersion;
      send({ id, result: {
        protocolVersion: protocolVersions.includes(requested) ? requested : protocolVersions.at(-1),
        capabilities: { tools: {} }, serverInfo: { name, version: '1.0.0' },
      } });
    } else if (method === 'ping') {
      send({ id, result: {} });
    } else if (method === 'tools/list') {
      send({ id, result: { tools: inventory } });
    } else if (method === 'tools/call') {
      const entry = typeof params?.name === 'string' && Object.hasOwn(tools, params.name) && tools[params.name];
      if (!entry) {
        error(id, -32602, '工具名称无效');
        continue;
      }
      try {
        const args = params.arguments === undefined ? {} : params.arguments;
        validateArgs(entry.inputSchema, args);
        send({ id, result: { content: [{ type: 'text', text: JSON.stringify(await entry.run(args)) }] } });
      } catch (failure) {
        const message = failure instanceof ToolError ? failure.message : '操作失败，请检查本机配置或网络';
        send({ id, result: { isError: true, content: [{ type: 'text', text: message }] } });
      }
    } else {
      error(id, -32601, '不支持此 JSON-RPC 方法');
    }
  }
}

function validateArgs(schema, args) {
  assert(args && typeof args === 'object' && !Array.isArray(args), '工具参数必须是 JSON 对象');
  for (const key of schema.required)
    assert(Object.hasOwn(args, key), '缺少必填工具参数');
  for (const [key, value] of Object.entries(args)) {
    const field = Object.hasOwn(schema.properties, key) && schema.properties[key];
    assert(field && typeof value === field.type && (!field.enum || field.enum.includes(value)),
      '工具参数包含未知字段或无效类型');
    if (typeof value === 'string') assert(value.length <= 16000, '工具参数过长');
  }
}
