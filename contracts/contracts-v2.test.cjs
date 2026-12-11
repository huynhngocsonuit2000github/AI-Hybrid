const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { computePayloadHash, validateApprovedRequirement } = require("./validate-approved-requirement.cjs");

const schema = JSON.parse(fs.readFileSync(path.join(__dirname, "approved-requirement.schema.json"), "utf8"));
const example = JSON.parse(fs.readFileSync(path.join(__dirname, "requirement.approved.example.json"), "utf8"));

assert.equal(validateApprovedRequirement(example, schema), true, "Valid example must pass");

const mutations = [
  ["tampered title", (d) => { d.title = "Tampered title"; }],
  ["wrong payloadHash", (d) => { d.payloadHash = "a".repeat(64); }],
  ["null approval", (d) => { d.approval = null; }],
  ["draft status", (d) => { d.status = "draft"; }],
  ["wrong schemaVersion", (d) => { d.schemaVersion = "1.0"; }],
  ["v1 with supersedesVersion", (d) => { d.supersedesVersion = 1; d.payloadHash = computePayloadHash(d); }],
  ["v2 without supersedesVersion", (d) => { d.version = 2; d.supersedesVersion = null; d.payloadHash = computePayloadHash(d); }],
  ["duplicate task id", (d) => { d.tasks[1].id = d.tasks[0].id; d.payloadHash = computePayloadHash(d); }],
  ["unknown dependency", (d) => { d.tasks[0].dependsOn = ["TASK-999"]; d.payloadHash = computePayloadHash(d); }],
  ["self dependency", (d) => { d.tasks[0].dependsOn = ["TASK-001"]; d.payloadHash = computePayloadHash(d); }],
  ["dependency cycle", (d) => { d.tasks[0].dependsOn = ["TASK-002"]; d.payloadHash = computePayloadHash(d); }],
  ["undeclared module", (d) => { d.tasks[0].impactedModules = ["unknown-mod"]; d.payloadHash = computePayloadHash(d); }],
  ["empty testingRequirements", (d) => { d.tasks[0].testingRequirements = []; d.payloadHash = computePayloadHash(d); }],
  ["unexpected extra field", (d) => { d.extraField = true; d.payloadHash = computePayloadHash(d); }]
];

for (const [name, mutate] of mutations) {
  const clone = JSON.parse(JSON.stringify(example));
  mutate(clone);
  assert.throws(
    () => validateApprovedRequirement(clone, schema),
    `Expected failure for mutation: ${name}`
  );
}

console.log(`PASS: approved contract V2 valid example + ${mutations.length} rejection cases passed.`);
