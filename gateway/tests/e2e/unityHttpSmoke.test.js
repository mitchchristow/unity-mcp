const { test } = require("node:test");
const assert = require("node:assert/strict");
const axios = require("axios");

const RPC_URL = process.env.UNITY_RPC_URL || "http://localhost:17890/mcp/rpc";

async function callUnityRpc(method, params = {}) {
  const response = await axios.post(
    RPC_URL,
    {
      jsonrpc: "2.0",
      method,
      params,
      id: 1,
    },
    {
      headers: { "Content-Type": "application/json" },
      timeout: 10000,
      validateStatus: () => true,
    }
  );

  assert.equal(response.status, 200, `HTTP ${response.status} from Unity RPC endpoint`);
  assert.ok(response.data, "Response body missing");

  if (response.data.error) {
    throw new Error(
      `RPC '${method}' failed (${response.data.error.code}): ${response.data.error.message}`
    );
  }

  return response.data.result;
}

async function isUnityReachable() {
  try {
    await callUnityRpc("unity.get_project_info");
    return true;
  }
  catch {
    return false;
  }
}

test("unity.get_project_info returns editor metadata", async (t) => {
  if (process.env.UNITY_E2E !== "1") {
    const reachable = await isUnityReachable();
    if (!reachable) {
      t.skip("Unity MCP server not running (open Unity editor or set UNITY_E2E=1)");
      return;
    }
  }

  const result = await callUnityRpc("unity.get_project_info");
  assert.ok(result.unityVersion, "unityVersion missing");
  assert.ok(result.projectPath, "projectPath missing");
  assert.equal(typeof result.isPlaying, "boolean");
  assert.equal(typeof result.isCompiling, "boolean");
});

test("unity.list_objects returns objects array", async (t) => {
  if (process.env.UNITY_E2E !== "1") {
    const reachable = await isUnityReachable();
    if (!reachable) {
      t.skip("Unity MCP server not running (open Unity editor or set UNITY_E2E=1)");
      return;
    }
  }

  const result = await callUnityRpc("unity.list_objects");
  assert.ok(Array.isArray(result.objects), "objects should be an array");

  // Verify object IDs remain unique and resolve cleanly across the HTTP/JSON boundary
  // (catches 64-bit Unity 6.5 EntityId precision loss in JavaScript Number parsing).
  if (result.objects.length > 0) {
    const ids = new Set();
    const walk = (nodes) => {
      for (const obj of nodes) {
        assert.ok(
          typeof obj.id === "string" || typeof obj.id === "number",
          `Unexpected id type: ${typeof obj.id}`
        );
        assert.ok(!ids.has(obj.id), `Duplicate object ID detected (possible 64-bit precision loss): ${obj.id}`);
        ids.add(obj.id);
        if (Array.isArray(obj.children)) walk(obj.children);
      }
    };
    walk(result.objects);

    const first = result.objects[0];
    const details = await callUnityRpc("unity.get_object_details", { id: first.id });
    assert.equal(details.name, first.name);
  }
});
