const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const gatewayIndexPath = path.join(__dirname, "../../../index.js");
const OBJECT_ID_FIELDS = new Set(["id", "parentId", "parent", "objectId"]);

function loadToolsFromGatewayIndex() {
  const src = fs.readFileSync(gatewayIndexPath, "utf8");
  const startMatch = src.match(/^const TOOLS = \[/m);
  assert.ok(startMatch, "Could not find `const TOOLS = [` in gateway/index.js");

  const startIdx = startMatch.index;
  const endMatch = src.slice(startIdx).match(/^\];/m);
  assert.ok(endMatch, "Could not find closing `];` for TOOLS in gateway/index.js");

  const toolsSnippet = src.slice(startIdx, startIdx + endMatch.index + endMatch[0].length);
  return vm.runInNewContext(`${toolsSnippet}\nTOOLS;`);
}

test("all object-ID tool schema parameters use type 'string' to avoid JS 64-bit EntityId truncation", () => {
  const tools = loadToolsFromGatewayIndex();
  assert.ok(Array.isArray(tools) && tools.length >= 80, `Expected >= 80 tools, got ${tools?.length}`);

  const violations = [];
  let checkedFields = 0;

  for (const tool of tools) {
    const props = tool?.inputSchema?.properties;
    if (!props || typeof props !== "object") continue;

    for (const [propName, schema] of Object.entries(props)) {
      if (OBJECT_ID_FIELDS.has(propName)) {
        checkedFields++;
        if (schema?.type !== "string") {
          violations.push(`${tool.name}.${propName}: expected type "string", got ${JSON.stringify(schema?.type)}`);
        }
      } else if (propName === "ids") {
        checkedFields++;
        if (schema?.type !== "array" || schema?.items?.type !== "string") {
          violations.push(
            `${tool.name}.ids: expected array of "string", got ${JSON.stringify(schema)}`
          );
        }
      }
    }
  }

  assert.ok(checkedFields >= 45, `Expected to validate at least 45 object-ID fields, only saw ${checkedFields}`);
  assert.deepEqual(
    violations,
    [],
    `Object-ID fields must use type "string" so Unity 6.5+ 64-bit EntityIds are not rounded by JS/LLM clients:\n${violations.join("\n")}`
  );
});
