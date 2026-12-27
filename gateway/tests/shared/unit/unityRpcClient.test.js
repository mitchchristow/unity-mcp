const test = require("node:test");
const assert = require("node:assert/strict");
const http = require("node:http");
const {
  UNITY_ERR_RELOADING,
  createUnityRpcClient,
} = require("../../../lib/unityRpcClient");

function startMockServer(handler) {
  return new Promise((resolve, reject) => {
    const server = http.createServer(handler);
    server.on("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const { port } = server.address();
      resolve({
        server,
        port,
        rpcUrl: `http://127.0.0.1:${port}/mcp/rpc`,
        close: () => new Promise((res) => server.close(() => res())),
      });
    });
  });
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on("data", (c) => chunks.push(c));
    req.on("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
    req.on("error", reject);
  });
}

test("JS JSON.parse corrupts raw unquoted 64-bit EntityIds, proving string wire format is required", () => {
  // Real Unity 6.5 EntityId values observed in scene hierarchies (> Number.MAX_SAFE_INTEGER = 2^53 - 1).
  const rawNumericJson = '{"a":568105584918844106,"b":568105584918844098}';
  const parsedNumeric = JSON.parse(rawNumericJson);
  assert.equal(parsedNumeric.a, parsedNumeric.b, "Unquoted 59-bit integers collide under JS Number parsing");

  const rawStringJson = '{"a":"568105584918844106","b":"568105584918844098"}';
  const parsedString = JSON.parse(rawStringJson);
  assert.notEqual(parsedString.a, parsedString.b);
  assert.equal(parsedString.a, "568105584918844106");
  assert.equal(parsedString.b, "568105584918844098");
});

test("callUnity preserves 64-bit Unity 6.5 string EntityIds losslessly across HTTP/JSON", async () => {
  const receivedRawBodies = [];
  const entityIds = [
    "568105584918844106",
    "568105584918844152",
    "568105584918844098",
    "18446744073709551615", // UInt64.MaxValue
  ];

  const mock = await startMockServer(async (req, res) => {
    const raw = await readBody(req);
    receivedRawBodies.push(raw);
    const rpc = JSON.parse(raw);

    res.writeHead(200, { "Content-Type": "application/json" });
    if (rpc.method === "unity.list_objects") {
      res.end(
        JSON.stringify({
          jsonrpc: "2.0",
          id: rpc.id,
          result: {
            objects: entityIds.map((id, i) => ({ id, name: `Obj_${i}`, children: [] })),
          },
        })
      );
      return;
    }

    if (rpc.method === "unity.get_object_details") {
      res.end(
        JSON.stringify({
          jsonrpc: "2.0",
          id: rpc.id,
          result: { id: rpc.params.id, name: "Matched" },
        })
      );
      return;
    }

    res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, error: { code: -32601, message: "Not found" } }));
  });

  try {
    const client = createUnityRpcClient({ rpcUrl: mock.rpcUrl, reloadWaitMs: 2000, logger: null });
    const list = await client.callUnity("unity.list_objects", {});
    const returnedIds = list.objects.map((o) => o.id);

    assert.deepEqual(returnedIds, entityIds);
    assert.equal(new Set(returnedIds).size, entityIds.length, "All 64-bit EntityIds must remain unique");

    const details = await client.callUnity("unity.get_object_details", { id: returnedIds[0] });
    assert.equal(details.id, "568105584918844106");
    assert.ok(
      receivedRawBodies[1].includes('"id":"568105584918844106"'),
      `Expected exact string ID in outgoing HTTP body, got: ${receivedRawBodies[1]}`
    );
  } finally {
    await mock.close();
  }
});

test("callUnity preserves Unity 6.2-6.4 32-bit integer InstanceIDs and stringified inputs", async () => {
  const receivedParams = [];
  const mock = await startMockServer(async (req, res) => {
    const rpc = JSON.parse(await readBody(req));
    receivedParams.push(rpc.params);

    res.writeHead(200, { "Content-Type": "application/json" });
    if (rpc.method === "unity.list_objects") {
      res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, result: { objects: [{ id: -12345, name: "Cam" }] } }));
      return;
    }
    res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, result: { id: -12345, name: "Cam" } }));
  });

  try {
    const client = createUnityRpcClient({ rpcUrl: mock.rpcUrl, reloadWaitMs: 2000, logger: null });
    const list = await client.callUnity("unity.list_objects", {});
    assert.equal(list.objects[0].id, -12345);

    await client.callUnity("unity.get_object_details", { id: "-12345" });
    await client.callUnity("unity.get_object_details", { id: -12345 });
    assert.equal(receivedParams[1].id, "-12345");
    assert.equal(receivedParams[2].id, -12345);
  } finally {
    await mock.close();
  }
});

test("callUnity retries when Unity reports reloading (-32001) and succeeds after /health is ok", async () => {
  let rpcAttempts = 0;
  let healthChecks = 0;

  const mock = await startMockServer(async (req, res) => {
    if (req.method === "GET" && req.url.endsWith("/health")) {
      healthChecks++;
      const status = healthChecks < 2 ? "reloading" : "ok";
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ status }));
      return;
    }

    const rpc = JSON.parse(await readBody(req));
    rpcAttempts++;
    res.writeHead(200, { "Content-Type": "application/json" });
    if (rpcAttempts === 1) {
      res.end(
        JSON.stringify({
          jsonrpc: "2.0",
          id: rpc.id,
          error: { code: UNITY_ERR_RELOADING, message: "Unity is reloading scripts" },
        })
      );
      return;
    }

    res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, result: { recovered: true } }));
  });

  try {
    const client = createUnityRpcClient({
      rpcUrl: mock.rpcUrl,
      reloadWaitMs: 3000,
      initialRetryDelayMs: 25,
      maxRetryDelayMs: 50,
      logger: null,
    });
    const result = await client.callUnity("unity.list_objects", {});
    assert.deepEqual(result, { recovered: true });
    assert.equal(rpcAttempts, 2);
    assert.ok(healthChecks >= 2);
  } finally {
    await mock.close();
  }
});

test("callUnity retries on ECONNREFUSED until Unity restarts on the port", async () => {
  // Reserve an ephemeral port, then close it so the first attempt hits ECONNREFUSED.
  const probe = await startMockServer((_req, res) => res.end());
  const port = probe.port;
  const rpcUrl = probe.rpcUrl;
  await probe.close();

  let restartedServer = null;
  const timer = setTimeout(() => {
    restartedServer = http.createServer(async (req, res) => {
      if (req.method === "GET" && req.url.endsWith("/health")) {
        res.writeHead(200, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ status: "ok" }));
        return;
      }
      const rpc = JSON.parse(await readBody(req));
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, result: { restarted: true } }));
    });
    restartedServer.listen(port, "127.0.0.1");
  }, 120);

  try {
    const client = createUnityRpcClient({
      rpcUrl,
      reloadWaitMs: 4000,
      initialRetryDelayMs: 30,
      maxRetryDelayMs: 100,
      logger: null,
    });
    const result = await client.callUnity("unity.list_objects", {});
    assert.deepEqual(result, { restarted: true });
  } finally {
    clearTimeout(timer);
    if (restartedServer) {
      await new Promise((res) => restartedServer.close(() => res()));
    }
  }
});

test("callUnity does NOT blindly retry on mid-flight connection drop (ECONNRESET)", async () => {
  let attempts = 0;
  const mock = await startMockServer(async (req) => {
    attempts++;
    await readBody(req);
    req.socket.destroy();
  });

  try {
    const client = createUnityRpcClient({
      rpcUrl: mock.rpcUrl,
      reloadWaitMs: 2000,
      initialRetryDelayMs: 25,
      logger: null,
    });
    await assert.rejects(
      () => client.callUnity("unity.create_object", { name: "DoNotDuplicate" }),
      /dropped while the request was in progress/i
    );
    assert.equal(attempts, 1, "Mid-flight dropped request must not be retried automatically");
  } finally {
    await mock.close();
  }
});
