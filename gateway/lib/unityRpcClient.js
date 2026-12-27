const axios = require("axios");

// Unity tears down its MCP listeners on every script recompile / domain reload
// (and when entering Play Mode with domain reload enabled). During that window
// the port refuses connections. We wait for Unity to come back instead of
// failing the tool call immediately.
const DEFAULT_RPC_URL = "http://localhost:17890/mcp/rpc";
const DEFAULT_RELOAD_WAIT_MS = 90000;
const DEFAULT_RPC_TIMEOUT_MS = 130000; // Unity-side default is 120s
const LONG_RPC_TIMEOUT_MS = 610000; // Unity-side long-running is 600s
const LONG_RUNNING_MARKERS = ["build", "bake", "navmesh", "package", "import", "refresh", "lightmap"];
const UNITY_ERR_RELOADING = -32001; // request was NOT executed; safe to retry
const UNITY_ERR_TIMEOUT = -32002;

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function rpcTimeoutFor(method, defaultTimeoutMs = DEFAULT_RPC_TIMEOUT_MS, longTimeoutMs = LONG_RPC_TIMEOUT_MS) {
  const m = String(method || "").toLowerCase();
  return LONG_RUNNING_MARKERS.some((k) => m.includes(k)) ? longTimeoutMs : defaultTimeoutMs;
}

function isConnectionRefused(error) {
  return Boolean(
    error && (error.code === "ECONNREFUSED" || error.code === "ENOTFOUND" || error.code === "EADDRNOTAVAIL")
  );
}

function isConnectionDropped(error) {
  return Boolean(
    error &&
      (error.code === "ECONNRESET" ||
        error.code === "EPIPE" ||
        (typeof error.message === "string" && error.message.includes("socket hang up")))
  );
}

function createUnityRpcClient(options = {}) {
  const rpcUrl = (options.rpcUrl || DEFAULT_RPC_URL).replace(/\/+$/, "");
  const healthUrl = options.healthUrl || `${rpcUrl}/health`;
  const reloadWaitMs = options.reloadWaitMs ?? Number(process.env.UNITY_MCP_RELOAD_WAIT_MS || DEFAULT_RELOAD_WAIT_MS);
  const defaultTimeoutMs = options.defaultTimeoutMs ?? DEFAULT_RPC_TIMEOUT_MS;
  const longTimeoutMs = options.longTimeoutMs ?? LONG_RPC_TIMEOUT_MS;
  const healthTimeoutMs = options.healthTimeoutMs ?? 2000;
  const initialRetryDelayMs = options.initialRetryDelayMs ?? 250;
  const maxRetryDelayMs = options.maxRetryDelayMs ?? 2000;
  const logger = options.logger ?? ((msg) => console.error(msg));

  async function getUnityHealth() {
    try {
      const res = await axios.get(healthUrl, { timeout: healthTimeoutMs });
      return res.data || { status: "ok" };
    } catch (err) {
      // Older Unity package versions don't expose /health (405/404) but are alive.
      if (err.response && (err.response.status === 404 || err.response.status === 405)) {
        return { status: "ok" };
      }
      return null;
    }
  }

  /** Wait until Unity accepts requests again, up to `maxWaitMs`. Returns true if ready. */
  async function waitForUnityReady(maxWaitMs) {
    const deadline = Date.now() + maxWaitMs;
    let delay = initialRetryDelayMs;
    while (Date.now() < deadline) {
      const health = await getUnityHealth();
      if (health && health.status === "ok") return true;
      await sleep(Math.min(delay, Math.max(0, deadline - Date.now())));
      delay = Math.min(delay * 2, maxRetryDelayMs);
    }
    return false;
  }

  async function postUnityRpc(method, params) {
    const deadline = Date.now() + reloadWaitMs;
    let attempt = 0;

    for (;;) {
      attempt++;
      try {
        const response = await axios.post(
          rpcUrl,
          { jsonrpc: "2.0", method, params, id: Date.now() },
          { timeout: rpcTimeoutFor(method, defaultTimeoutMs, longTimeoutMs) }
        );

        const rpcError = response.data && response.data.error;
        if (rpcError && rpcError.code === UNITY_ERR_RELOADING && Date.now() < deadline) {
          // Unity explicitly told us the request was not executed (reloading / queue drained).
          await waitForUnityReady(Math.max(0, deadline - Date.now()));
          continue;
        }
        return response;
      } catch (error) {
        if (isConnectionRefused(error) && Date.now() < deadline) {
          // Nothing reached Unity, so retrying cannot double-apply the operation.
          if (attempt === 1 && logger) {
            logger(`[MCP Gateway] Unity not reachable (reloading?), waiting up to ${Math.round(reloadWaitMs / 1000)}s...`);
          }
          await waitForUnityReady(Math.max(0, deadline - Date.now()));
          continue;
        }
        throw error;
      }
    }
  }

  async function callUnity(method, params) {
    try {
      const response = await postUnityRpc(method, params);

      if (response.data.error) {
        const err = new Error(response.data.error.message || "Unknown Unity Error");
        err.rpcCode = response.data.error.code;
        throw err;
      }

      return response.data.result;
    } catch (error) {
      if (isConnectionRefused(error)) {
        throw new Error(
          `Unity Editor is not reachable after waiting ${Math.round(reloadWaitMs / 1000)}s. ` +
            "It may still be compiling/reloading, or the Editor/MCP server is not running."
        );
      }
      if (isConnectionDropped(error)) {
        throw new Error(
          "Connection to Unity was dropped while the request was in progress (likely a script reload). " +
            "The operation may or may not have been applied - verify the scene state before retrying."
        );
      }
      if (error.code === "ECONNABORTED" || error.rpcCode === UNITY_ERR_TIMEOUT) {
        throw new Error(
          `Unity did not respond to '${method}' in time. The Editor may be busy (compiling, importing, or a long operation). ` +
            "The operation may still complete - check state before retrying."
        );
      }
      throw error;
    }
  }

  return {
    rpcUrl,
    healthUrl,
    getUnityHealth,
    waitForUnityReady,
    postUnityRpc,
    callUnity,
  };
}

module.exports = {
  UNITY_ERR_RELOADING,
  UNITY_ERR_TIMEOUT,
  rpcTimeoutFor,
  isConnectionRefused,
  isConnectionDropped,
  createUnityRpcClient,
};
