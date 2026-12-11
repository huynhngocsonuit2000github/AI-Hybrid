const crypto = require("node:crypto");

const EXCLUDED_TOP_LEVEL_HASH_FIELDS = new Set(["payloadHash", "approval"]);

function sortObjectKeys(value, isTopLevel = false) {
  if (Array.isArray(value)) {
    return value.map((item) => sortObjectKeys(item, false));
  }
  if (value && typeof value === "object") {
    const sorted = {};
    const keys = Object.keys(value)
      .filter((k) => !isTopLevel || !EXCLUDED_TOP_LEVEL_HASH_FIELDS.has(k))
      .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
    for (const k of keys) {
      sorted[k] = sortObjectKeys(value[k], false);
    }
    return sorted;
  }
  return value;
}

function canonicalizeForHash(doc) {
  return JSON.stringify(sortObjectKeys(doc, true));
}

function computePayloadHash(doc) {
  return crypto.createHash("sha256").update(canonicalizeForHash(doc), "utf8").digest("hex");
}

function validateShape(schema, value, path = "$") {
  if ("const" in schema && value !== schema.const) {
    throw new Error(`${path} invalid constant (expected ${JSON.stringify(schema.const)})`);
  }

  const expectedTypes = Array.isArray(schema.type) ? schema.type : schema.type ? [schema.type] : [];
  if (expectedTypes.length > 0) {
    const matchesNull = expectedTypes.includes("null") && value === null;
    const matchesObject = expectedTypes.includes("object") && value !== null && typeof value === "object" && !Array.isArray(value);
    const matchesArray = expectedTypes.includes("array") && Array.isArray(value);
    const matchesString = expectedTypes.includes("string") && typeof value === "string";
    const matchesInteger = expectedTypes.includes("integer") && Number.isInteger(value);

    if (!matchesNull && !matchesObject && !matchesArray && !matchesString && !matchesInteger) {
      throw new Error(`${path} expected type ${expectedTypes.join("|")}`);
    }
  }

  if (value === null) {
    return;
  }

  if (typeof value === "object" && !Array.isArray(value)) {
    for (const req of schema.required || []) {
      if (!Object.hasOwn(value, req)) {
        throw new Error(`${path} missing required field '${req}'`);
      }
    }
    if (schema.additionalProperties === false) {
      for (const key of Object.keys(value)) {
        if (!Object.hasOwn(schema.properties || {}, key)) {
          throw new Error(`${path} unexpected property '${key}'`);
        }
      }
    }
    for (const key of Object.keys(value)) {
      if (schema.properties && Object.hasOwn(schema.properties, key)) {
        validateShape(schema.properties[key], value[key], `${path}.${key}`);
      }
    }
  } else if (Array.isArray(value)) {
    if (schema.minItems !== undefined && value.length < schema.minItems) {
      throw new Error(`${path} requires at least ${schema.minItems} item(s)`);
    }
    if (schema.maxItems !== undefined && value.length > schema.maxItems) {
      throw new Error(`${path} exceeds maxItems ${schema.maxItems}`);
    }
    if (schema.uniqueItems && new Set(value).size !== value.length) {
      throw new Error(`${path} contains duplicate items`);
    }
    value.forEach((item, index) => validateShape(schema.items, item, `${path}[${index}]`));
  } else if (typeof value === "string") {
    if (schema.minLength !== undefined && value.trim().length < schema.minLength) {
      throw new Error(`${path} string shorter than minLength ${schema.minLength}`);
    }
    if (schema.pattern && !new RegExp(schema.pattern).test(value)) {
      throw new Error(`${path} failed pattern ${schema.pattern}`);
    }
  } else if (Number.isInteger(value)) {
    if (schema.minimum !== undefined && value < schema.minimum) {
      throw new Error(`${path} integer < minimum ${schema.minimum}`);
    }
  }
}

function validateApprovedRequirement(doc, schema, knowledgeManifest = null) {
  validateShape(schema, doc, "$");

  if (doc.version === 1 && doc.supersedesVersion !== null) {
    throw new Error("$.supersedesVersion must be null when version is 1");
  }
  if (doc.version > 1 && (doc.supersedesVersion === null || doc.supersedesVersion >= doc.version)) {
    throw new Error("$.supersedesVersion must be an integer < version when version > 1");
  }

  const expectedHash = computePayloadHash(doc);
  if (doc.payloadHash !== expectedHash) {
    throw new Error(`Payload hash mismatch: expected ${expectedHash}, got ${doc.payloadHash}`);
  }

  if (knowledgeManifest) {
    const project = (knowledgeManifest.projects || []).find((p) => p.projectId === doc.projectId || p.id === doc.projectId);
    if (!project) {
      throw new Error(`Unknown projectId '${doc.projectId}' in knowledge manifest`);
    }
    if (knowledgeManifest.revision !== undefined && knowledgeManifest.revision !== doc.knowledgeRevision) {
      throw new Error(`Stale knowledgeRevision ${doc.knowledgeRevision}; expected ${knowledgeManifest.revision}`);
    }
    if (project.source?.commit && project.source.commit !== doc.sourceCommit) {
      throw new Error(`Stale sourceCommit '${doc.sourceCommit}'; expected '${project.source.commit}'`);
    }
    if (Array.isArray(project.moduleRecords)) {
      const validModuleIds = new Set(project.moduleRecords.map((m) => m.id));
      for (const m of doc.impactedModules) {
        if (!validModuleIds.has(m)) {
          throw new Error(`Unknown impacted module '${m}'`);
        }
      }
    }
  }

  const impactedSet = new Set(doc.impactedModules);
  const taskIds = new Set();
  for (const task of doc.tasks) {
    if (taskIds.has(task.id)) {
      throw new Error(`Duplicate task id '${task.id}'`);
    }
    taskIds.add(task.id);
    for (const mod of task.impactedModules) {
      if (!impactedSet.has(mod)) {
        throw new Error(`Task '${task.id}' references undeclared impacted module '${mod}'`);
      }
    }
  }

  const remainingDeps = new Map();
  for (const task of doc.tasks) {
    for (const dep of task.dependsOn) {
      if (!taskIds.has(dep)) {
        throw new Error(`Task '${task.id}' depends on unknown task '${dep}'`);
      }
      if (dep === task.id) {
        throw new Error(`Task '${task.id}' cannot depend on itself`);
      }
    }
    remainingDeps.set(task.id, new Set(task.dependsOn));
  }

  while (remainingDeps.size > 0) {
    const ready = [...remainingDeps.entries()].filter(([, deps]) => deps.size === 0).map(([id]) => id);
    if (ready.length === 0) {
      throw new Error("Task dependency cycle detected");
    }
    for (const id of ready) {
      remainingDeps.delete(id);
    }
    for (const deps of remainingDeps.values()) {
      for (const id of ready) {
        deps.delete(id);
      }
    }
  }

  return true;
}

module.exports = {
  canonicalizeForHash,
  computePayloadHash,
  validateApprovedRequirement
};

if (require.main === module) {
  try {
    const fs = require("node:fs");
    const path = require("node:path");
    const fileArg = process.argv[2];
    if (!fileArg) {
      throw new Error("Usage: node validate-approved-requirement.cjs <requirement.json> [knowledge.json]");
    }
    const readJson = (p) => JSON.parse(fs.readFileSync(p, "utf8"));
    const schema = readJson(path.join(__dirname, "approved-requirement.schema.json"));
    const doc = readJson(fileArg);
    const knowledge = process.argv[3] ? readJson(process.argv[3]) : null;
    validateApprovedRequirement(doc, schema, knowledge);
    console.log(`PASS: approved requirement ${doc.id} v${doc.version} valid (hash ${doc.payloadHash.slice(0, 12)}...)`);
  } catch (err) {
    console.error(`FAIL: ${err.message}`);
    process.exitCode = 1;
  }
}
