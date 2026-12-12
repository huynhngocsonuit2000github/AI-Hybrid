const crypto = require("node:crypto");

const EXCLUDED_TOP_LEVEL_HASH_FIELDS = new Set(["status", "payloadHash", "approval"]);

function canonicalJson(value, isTopLevel = false, excludeHashFields = false) {
  if (value === null) return "null";
  if (typeof value === "string") {
    for (const ch of value) {
      const code = ch.codePointAt(0);
      if (code >= 0xd800 && code <= 0xdfff) throw new Error("Unpaired Unicode surrogate");
    }
    return JSON.stringify(value);
  }
  if (typeof value === "boolean") return JSON.stringify(value);
  if (typeof value === "number") {
    if (!Number.isSafeInteger(value)) throw new Error("Only safe integer numbers are allowed");
    return JSON.stringify(value);
  }
  if (Array.isArray(value)) {
    return "[" + value.map((item) => canonicalJson(item, false, false)).join(",") + "]";
  }
  if (value && typeof value === "object") {
    const keys = Object.keys(value)
      .filter((k) => !isTopLevel || !excludeHashFields || !EXCLUDED_TOP_LEVEL_HASH_FIELDS.has(k))
      .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
    return "{" + keys.map((k) => canonicalJson(k) + ":" + canonicalJson(value[k], false, false)).join(",") + "}";
  }
  throw new Error("Unsupported JSON value");
}

function canonicalizeForHash(doc) {
  return canonicalJson(doc, true, true);
}

function computePayloadHash(doc) {
  return crypto.createHash("sha256").update(canonicalizeForHash(doc), "utf8").digest("hex");
}

function validateShape(schema, value, path = "$") {
  if ("const" in schema && value !== schema.const) {
    throw new Error(`${path} invalid constant (expected ${JSON.stringify(schema.const)})`);
  }
  if (schema.enum && !schema.enum.includes(value)) {
    throw new Error(`${path} invalid enum value '${value}'`);
  }
  if (schema.anyOf) {
    for (const branch of schema.anyOf) {
      try {
        validateShape(branch, value, path);
        return;
      } catch {}
    }
    throw new Error(`${path} matched none of schema.anyOf`);
  }

  const expectedTypes = Array.isArray(schema.type) ? schema.type : schema.type ? [schema.type] : [];
  if (expectedTypes.length > 0) {
    const matchesNull = expectedTypes.includes("null") && value === null;
    const matchesObject = expectedTypes.includes("object") && value !== null && typeof value === "object" && !Array.isArray(value);
    const matchesArray = expectedTypes.includes("array") && Array.isArray(value);
    const matchesString = expectedTypes.includes("string") && typeof value === "string";
    const matchesInteger = expectedTypes.includes("integer") && Number.isSafeInteger(value);

    if (!matchesNull && !matchesObject && !matchesArray && !matchesString && !matchesInteger) {
      throw new Error(`${path} expected type ${expectedTypes.join("|")}`);
    }
  }

  if (value === null) return;

  if (typeof value === "object" && !Array.isArray(value)) {
    for (const req of schema.required || []) {
      if (!Object.hasOwn(value, req)) throw new Error(`${path} missing required field '${req}'`);
    }
    if (schema.additionalProperties === false) {
      for (const key of Object.keys(value)) {
        if (!Object.hasOwn(schema.properties || {}, key)) throw new Error(`${path} unexpected property '${key}'`);
      }
    }
    for (const key of Object.keys(value)) {
      if (schema.properties && Object.hasOwn(schema.properties, key)) {
        validateShape(schema.properties[key], value[key], `${path}.${key}`);
      }
    }
  } else if (Array.isArray(value)) {
    if (schema.minItems !== undefined && value.length < schema.minItems) throw new Error(`${path} requires at least ${schema.minItems} item(s)`);
    if (schema.maxItems !== undefined && value.length > schema.maxItems) throw new Error(`${path} exceeds maxItems ${schema.maxItems}`);
    if (schema.uniqueItems && new Set(value).size !== value.length) throw new Error(`${path} contains duplicate items`);
    value.forEach((item, index) => validateShape(schema.items, item, `${path}[${index}]`));
  } else if (typeof value === "string") {
    if (schema.minLength !== undefined && value.trim().length < schema.minLength) throw new Error(`${path} string shorter than minLength ${schema.minLength}`);
    if (schema.pattern && !new RegExp(schema.pattern).test(value)) throw new Error(`${path} failed pattern ${schema.pattern}`);
  } else if (Number.isSafeInteger(value)) {
    if (schema.minimum !== undefined && value < schema.minimum) throw new Error(`${path} integer < minimum ${schema.minimum}`);
    if (schema.maximum !== undefined && value > schema.maximum) throw new Error(`${path} integer > maximum ${schema.maximum}`);
  }
}

function validateApprovedRequirement(doc, schema, knowledgeManifest = null) {
  validateShape(schema, doc, "$");

  if (doc.version === 1 && doc.supersedes !== null) {
    throw new Error("$.supersedes must be null when version is 1");
  }
  if (doc.version > 1 && doc.supersedes !== doc.version - 1) {
    throw new Error("$.supersedes must equal version - 1 when version > 1");
  }

  const expectedHash = computePayloadHash(doc);
  if (doc.payloadHash !== expectedHash) {
    throw new Error(`Payload hash mismatch: expected ${expectedHash}, got ${doc.payloadHash}`);
  }
  if (doc.approval.approvedPayloadHash !== expectedHash) {
    throw new Error(`Approval hash mismatch: expected ${expectedHash}, got ${doc.approval.approvedPayloadHash}`);
  }
  const expectedStmt = `APPROVE ${doc.id} v${doc.version} sha256:${expectedHash}`;
  if (doc.approval.statement !== expectedStmt) {
    throw new Error(`Approval statement mismatch: expected '${expectedStmt}'`);
  }

  const impactedSet = new Set(doc.impactedModules);
  for (const nm of doc.newModules) {
    if (!impactedSet.has(nm)) throw new Error(`newModules entry '${nm}' must appear in impactedModules`);
  }

  if (knowledgeManifest) {
    const project = (knowledgeManifest.projects || []).find((p) => p.projectId === doc.projectId);
    if (!project) throw new Error(`Unknown projectId '${doc.projectId}' in knowledge manifest`);
    if (knowledgeManifest.revision !== undefined && knowledgeManifest.revision !== doc.knowledgeRevision) {
      throw new Error(`Stale knowledgeRevision ${doc.knowledgeRevision}; expected ${knowledgeManifest.revision}`);
    }
    if (project.source?.commit && project.source.commit !== doc.sourceCommit) {
      throw new Error(`Stale sourceCommit '${doc.sourceCommit}'; expected '${project.source.commit}'`);
    }
    if (Array.isArray(project.moduleRecords)) {
      const validModuleIds = new Set(project.moduleRecords.map((m) => m.id));
      const newSet = new Set(doc.newModules);
      for (const nm of doc.newModules) {
        if (validModuleIds.has(nm)) throw new Error(`newModules '${nm}' already exists in knowledge snapshot`);
      }
      for (const m of doc.impactedModules) {
        if (!validModuleIds.has(m) && !newSet.has(m)) throw new Error(`Unknown impacted module '${m}'`);
      }
    }
  }

  const taskIds = new Set();
  const usedModules = new Set();
  for (const task of doc.tasks) {
    if (taskIds.has(task.id)) throw new Error(`Duplicate task id '${task.id}'`);
    taskIds.add(task.id);
    for (const mod of task.moduleIds) {
      if (!impactedSet.has(mod)) throw new Error(`Task '${task.id}' references undeclared module '${mod}'`);
      usedModules.add(mod);
    }
  }
  for (const mod of doc.impactedModules) {
    if (!usedModules.has(mod)) throw new Error(`Impacted module '${mod}' is not assigned to any task`);
  }

  const remainingDeps = new Map();
  for (const task of doc.tasks) {
    for (const dep of task.dependsOn) {
      if (!taskIds.has(dep)) throw new Error(`Task '${task.id}' depends on unknown task '${dep}'`);
      if (dep === task.id) throw new Error(`Task '${task.id}' cannot depend on itself`);
    }
    remainingDeps.set(task.id, new Set(task.dependsOn));
  }

  while (remainingDeps.size > 0) {
    const ready = [...remainingDeps.entries()].filter(([, deps]) => deps.size === 0).map(([id]) => id);
    if (ready.length === 0) throw new Error("Task dependency cycle detected");
    for (const id of ready) remainingDeps.delete(id);
    for (const deps of remainingDeps.values()) {
      for (const id of ready) deps.delete(id);
    }
  }

  return true;
}

module.exports = {
  canonicalJson,
  canonicalizeForHash,
  computePayloadHash,
  validateApprovedRequirement
};
