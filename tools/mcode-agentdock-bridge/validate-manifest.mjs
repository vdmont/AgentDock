// validate-manifest.mjs
// 校验连接器清单是否符合 AgentDock 最新的 connector-manifest.schema.json，
// 并按 AgentRegistrationPolicy 校验由清单推导出的注册请求。
import { readFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SCHEMA_PATH = path.resolve(HERE, "..", "..", "docs", "connector-manifest.schema.json");
const NL = String.fromCharCode(10);
const DEFAULT_CAPABILITIES = {
  canLead: true,
  canCode: true,
  canReview: true,
  canUseTools: true,
  supportsStreaming: true,
  supportsApproval: true,
};

function resolveRef(root, ref) {
  if (!ref.startsWith("#/")) {
    return null;
  }
  let node = root;
  for (const part of ref.slice(2).split("/")) {
    node = node[part.replace(/~1/g, "/").replace(/~0/g, "~")];
    if (node === undefined || node === null) {
      return null;
    }
  }
  return node;
}

function typeMatches(type, value) {
  switch (type) {
    case "object":
      return typeof value === "object" && value !== null && !Array.isArray(value);
    case "array":
      return Array.isArray(value);
    case "string":
      return typeof value === "string";
    case "number":
      return typeof value === "number";
    case "integer":
      return typeof value === "number" && Number.isInteger(value);
    case "boolean":
      return typeof value === "boolean";
    case "null":
      return value === null;
    default:
      return true;
  }
}

function validate(schema, root, value, pointer, errors) {
  if (schema.$ref) {
    const target = resolveRef(root, schema.$ref);
    if (!target) {
      errors.push(pointer + ": unresolved $ref " + schema.$ref);
      return;
    }
    validate(target, root, value, pointer, errors);
    return;
  }

  if (schema.oneOf) {
    const branches = schema.oneOf.map((branch) => {
      const sub = [];
      validate(branch, root, value, pointer, sub);
      return sub;
    });
    const passing = branches.filter((branch) => branch.length === 0).length;
    if (passing !== 1) {
      errors.push(pointer + ": expected exactly 1 oneOf branch to match, " + passing + " matched");
      for (const branch of branches) {
        for (const message of branch) {
          errors.push("    " + message);
        }
      }
    }
    return;
  }

  if (schema.const !== undefined && JSON.stringify(value) !== JSON.stringify(schema.const)) {
    errors.push(pointer + ": expected const " + JSON.stringify(schema.const) + ", got " + JSON.stringify(value));
  }

  if (schema.enum && !schema.enum.some((option) => JSON.stringify(option) === JSON.stringify(value))) {
    errors.push(pointer + ": value not in enum " + JSON.stringify(schema.enum));
  }

  if (schema.type && !typeMatches(schema.type, value)) {
    errors.push(pointer + ": expected type " + schema.type + ", got " + JSON.stringify(value));
    return;
  }

  if (schema.type === "object" || schema.properties) {
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
      return;
    }
    for (const key of schema.required || []) {
      if (!(key in value)) {
        errors.push(pointer + ": missing required property '" + key + "'");
      }
    }
    const properties = schema.properties || {};
    if (schema.additionalProperties === false) {
      for (const key of Object.keys(value)) {
        if (!(key in properties)) {
          errors.push(pointer + ": additional property '" + key + "' is not allowed");
        }
      }
    } else if (schema.additionalProperties && typeof schema.additionalProperties === "object") {
      for (const key of Object.keys(value)) {
        if (!(key in properties)) {
          validate(schema.additionalProperties, root, value[key], pointer + "/" + key, errors);
        }
      }
    }
    for (const key of Object.keys(properties)) {
      if (key in value) {
        validate(properties[key], root, value[key], pointer + "/" + key, errors);
      }
    }
  }

  if (schema.type === "array" && Array.isArray(value) && schema.items) {
    value.forEach((item, index) => {
      validate(schema.items, root, item, pointer + "/" + index, errors);
    });
  }

  if (typeof value === "string") {
    if (schema.minLength !== undefined && value.length < schema.minLength) {
      errors.push(pointer + ": shorter than minLength " + schema.minLength);
    }
    if (schema.maxLength !== undefined && value.length > schema.maxLength) {
      errors.push(pointer + ": longer than maxLength " + schema.maxLength);
    }
    if (schema.pattern && !new RegExp(schema.pattern).test(value)) {
      errors.push(pointer + ": does not match pattern " + schema.pattern);
    }
  }

  if (typeof value === "number") {
    if (schema.minimum !== undefined && value < schema.minimum) {
      errors.push(pointer + ": below minimum " + schema.minimum);
    }
    if (schema.maximum !== undefined && value > schema.maximum) {
      errors.push(pointer + ": above maximum " + schema.maximum);
    }
  }
}

function registrationFromManifest(manifest) {
  const metadata = manifest.metadata || {};
  const callback = manifest.callback || {};
  const extra = Array.isArray(metadata.extraAgents) ? metadata.extraAgents : [];
  const agents = [
    {
      id: manifest.agent.id,
      displayName: manifest.agent.displayName,
      kind: manifest.agent.kind,
      avatarGlyph: metadata.avatarGlyph || "",
      accentHex: metadata.accentHex || "",
      capabilities: metadata.capabilities || DEFAULT_CAPABILITIES,
    },
    ...extra.map((item) => ({
      id: item.id,
      displayName: item.displayName || item.id,
      kind: item.kind || "mock",
      avatarGlyph: item.avatarGlyph || "",
      accentHex: item.accentHex || "",
      capabilities: item.capabilities || DEFAULT_CAPABILITIES,
    })),
  ];
  return { agents, heartbeatSeconds: callback.heartbeatSeconds || 30, executionTimeoutSeconds: callback.executionTimeoutSeconds || 1800, callbackUrl: callback.url || "" };
}

function checkPolicy(manifest, errors) {
  const projected = registrationFromManifest(manifest);
  for (const agent of projected.agents) {
    if (!/^[a-z0-9][a-z0-9._-]{1,63}$/.test(agent.id)) {
      errors.push("agent id '" + agent.id + "' does not match the registration id rule");
    }
    if (!agent.displayName || agent.displayName.length > 80) {
      errors.push("agent '" + agent.id + "' displayName must be 1-80 chars");
    }
    if (!agent.kind || agent.kind.length > 80) {
      errors.push("agent '" + agent.id + "' kind must be 1-80 chars");
    }
    if (!agent.avatarGlyph || agent.avatarGlyph.length > 8) {
      errors.push("agent '" + agent.id + "' avatarGlyph must be 1-8 chars (put it in metadata)");
    }
    if (!/^#?[0-9a-fA-F]{6}$/.test(agent.accentHex)) {
      errors.push("agent '" + agent.id + "' accentHex must be a 6-digit hex colour (put it in metadata)");
    }
  }
  if (projected.callbackUrl) {
    let parsed = null;
    try {
      parsed = new URL(projected.callbackUrl);
    } catch {
      errors.push("callback.url is not a valid URL");
    }
    if (parsed && !(parsed.hostname === "127.0.0.1" || parsed.hostname === "localhost" || parsed.hostname === "[::1]")) {
      errors.push("callback.url must point at a loopback address");
    }
  } else {
    errors.push("callback.url is required for remote-callback execution");
  }
  if (projected.heartbeatSeconds < 5 || projected.heartbeatSeconds > 300) {
    errors.push("heartbeatSeconds must be 5-300");
  }
  if (projected.executionTimeoutSeconds < 30 || projected.executionTimeoutSeconds > 86400) {
    errors.push("executionTimeoutSeconds must be 30-86400");
  }
}

const schema = JSON.parse(await readFile(SCHEMA_PATH, "utf8"));
const target = process.argv[2] || path.join(HERE, "agentdock.connector.json");
const manifest = JSON.parse(await readFile(target, "utf8"));

const errors = [];
validate(schema, schema, manifest, "", errors);
checkPolicy(manifest, errors);

if (errors.length > 0) {
  console.log("MANIFEST INVALID: " + target);
  for (const message of errors) {
    console.log("  - " + message);
  }
  process.exit(1);
}

console.log("MANIFEST VALID: " + target);
console.log("  schema: " + SCHEMA_PATH);
console.log("  agent: " + manifest.agent.id + " (protocol 2, " + manifest.execution.mode + ")");
console.log("  callback: " + manifest.callback.url);
console.log("  connection: " + manifest.connection.type);
