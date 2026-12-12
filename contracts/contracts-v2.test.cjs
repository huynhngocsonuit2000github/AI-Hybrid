const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { computePayloadHash, validateApprovedRequirement } = require("./validate-approved-requirement.cjs");

const schema = JSON.parse(fs.readFileSync(path.join(__dirname, "approved-requirement.schema.json"), "utf8"));
const example = JSON.parse(fs.readFileSync(path.join(__dirname, "requirement.approved.example.json"), "utf8"));

assert.equal(validateApprovedRequirement(example, schema), true, "Official example must pass");
assert.equal(example.payloadHash, "b3f6d4ebf04c8a4f2141b7e62a538ceec89525880f70d0097a11546f187ec719");

function reapprove(d) {
  d.payloadHash = computePayloadHash(d);
  d.approval.approvedPayloadHash = d.payloadHash;
  d.approval.statement = `APPROVE ${d.id} v${d.version} sha256:${d.payloadHash}`;
}

const mutations = [
  ["tampered title", (d) => { d.title = "Tampered title"; }],
  ["wrong payloadHash", (d) => { d.payloadHash = "a".repeat(64); }],
  ["null approval", (d) => { d.approval = null; }],
  ["draft status", (d) => { d.status = "draft"; }],
  ["wrong schemaVersion", (d) => { d.schemaVersion = "1.0"; }],
  ["v1 with supersedes", (d) => { d.supersedes = 1; reapprove(d); }],
  ["v2 without supersedes", (d) => { d.version = 2; d.supersedes = null; reapprove(d); }],
  ["duplicate task id", (d) => { d.tasks[1].id = d.tasks[0].id; reapprove(d); }],
  ["unknown dependency", (d) => { d.tasks[0].dependsOn = ["TASK-999"]; reapprove(d); }],
  ["self dependency", (d) => { d.tasks[0].dependsOn = ["TASK-001"]; reapprove(d); }],
  ["dependency cycle", (d) => { d.tasks[0].dependsOn = ["TASK-002"]; reapprove(d); }],
  ["undeclared module", (d) => { d.tasks[0].moduleIds = ["unknown-mod"]; reapprove(d); }],
  ["empty tests", (d) => { d.tasks[0].tests = []; reapprove(d); }],
  ["unexpected extra field", (d) => { d.extraField = true; reapprove(d); }]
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
