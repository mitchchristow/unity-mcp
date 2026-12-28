# Unity MCP Gateway

This Node.js server bridges MCP clients (Cursor, Antigravity, VS Code with Claude Code/Copilot/Kilo, ChatGPT, etc.) to a running Unity Editor instance.

## How It Works

1. **MCP Client** spawns `gateway/index.js` over `stdio`.
2. **RPC Transport (`lib/unityRpcClient.js`)** translates MCP tool calls into HTTP JSON-RPC requests (`http://localhost:17890/mcp/rpc`) with per-method timeouts (`130s` default, `610s` for builds/bakes/imports/refreshes) and automatic reload recovery via `GET /mcp/rpc/health`.
3. **Tool Routing & Batching (`lib/toolResolver.js`, `lib/batchUtils.js`)** maps 81 MCP tools (including `unity_batch` with `$N`/`$N.field` interpolation, single undo group, and `dryRun: true`) to Unity's `unity.*` RPC methods and records recent operations in `unity://operations/history`.
4. **WebSocket Event Client (`index.js`)** connects to Unity's event stream (`ws://localhost:17891/mcp/events`) with ping/pong heartbeats and exponential backoff reconnects (`1s`–`10s`), buffering the last 100 events locally for `unity://events/recent` and `unity://events/status`.

## Setup

1. Ensure **Node.js 18+** is installed.
2. Install dependencies:
   ```bash
   npm install
   ```

## Running

The gateway is normally launched automatically by your MCP client. To start it manually:

```bash
npm start
# or
node index.js
```

### Environment Variables

| Variable | Default | Purpose |
|----------|---------|---------|
| `UNITY_MCP_RELOAD_WAIT_MS` | `90000` | Max time (ms) to wait for Unity to finish a script recompile / domain reload before failing an unreachable RPC request |
| `UNITY_RPC_URL` | `http://localhost:17890/mcp/rpc` | Override RPC endpoint in E2E smoke tests (`test:e2e`) |
| `UNITY_E2E` | unset | Set to `1` in `test:e2e` to fail instead of skipping when Unity is not running |

## Configuration

### Cursor (`.cursor/mcp.json`) & Claude Code (`.mcp.json`)

```json
{
  "mcpServers": {
    "unity": {
      "command": "node",
      "args": ["./gateway/index.js"],
      "cwd": "${workspaceFolder}"
    }
  }
}
```

### Antigravity (Global `mcp_config.json`)

```json
{
  "mcpServers": {
    "unity": {
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/gateway/index.js"],
      "cwd": "/absolute/path/to/unity-mcp"
    }
  }
}
```

### VS Code Copilot / Kilo (`.vscode/mcp.json`)

```json
{
  "servers": {
    "unity": {
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/gateway/index.js"],
      "type": "stdio"
    }
  }
}
```

## Module Layout

```
gateway/
├── index.js                         # MCP stdio server, 81 tools, 43 resources, 8 prompts & WS event client
├── lib/
│   ├── unityRpcClient.js            # Resilient HTTP JSON-RPC client (/health polling, reload retry, timeouts)
│   ├── toolResolver.js              # Action-based tool-to-RPC method resolution
│   └── batchUtils.js                # Batch $N interpolation and audit log summarization
└── tests/
    ├── shared/unit/                 # batchUtils.test.js, unityRpcClient.test.js
    ├── shared/contract/             # gatewayRpcMap.test.js, objectIdSchema.test.js, toolResolver.test.js
    ├── e2e/                         # unityHttpSmoke.test.js
    └── fixtures/                    # gateway-tools.json, gateway-rpc-map.json, tool-minimal-args.json
```

## Reload Resilience & Object IDs

- **Reload-safe retries:** When Unity refuses connections (`ECONNREFUSED`) or explicitly returns JSON-RPC `-32001` (queued request aborted before execution during reload), `unityRpcClient.js` polls `/mcp/rpc/health` and retries once Unity is ready. Mid-flight connection drops (`ECONNRESET` / `EPIPE`) are **not** blindly retried so mutating operations are never double-applied.
- **Lossless 64-bit Object IDs (Unity 6.5+):** All object-ID tool parameters (`id`, `parentId`, `parent`, `objectId`, `ids` items) are declared as `type: "string"` (enforced by `objectIdSchema.test.js`) so Unity 6.5's 64-bit `EntityId` strings are never rounded by JavaScript's 53-bit `Number` parser. Unity 6.2–6.4 32-bit `int` InstanceIDs and stringified integers both work transparently.

## Available Tools (81)

The gateway exposes **81 tools** (80 Unity RPC tools + `unity_batch`):

- **Core Hierarchy & Objects:** `unity_list_objects`, `unity_create_object`, `unity_create_primitive`, `unity_set_transform`, `unity_delete_object`, `unity_get_object_details`, `unity_find_objects`, `unity_selection`, `unity_execute_menu`, `unity_search_assets`
- **Action-Consolidated Tools:** `unity_playmode`, `unity_undo_action`, `unity_component`, `unity_file`, `unity_capture`, `unity_animator`, `unity_audio_playback`, `unity_particle_playback`, `unity_set_particle_module`, `unity_terrain_height`, `unity_navmesh_build`, `unity_build`, `unity_package`, `unity_window`, `unity_open_panel`, `unity_sprite`, `unity_tilemap`, `unity_physics_2d_body`, `unity_physics_2d_query`, `unity_batch`
- **Domain Tools:** Materials (`unity_set_material`, `unity_create_material`, `unity_set_material_property`), Prefabs, Lighting, Cameras & Scene View, 3D Physics, Tags/Layers/Sorting Layers, Audio Sources, uGUI Canvas & UI Elements, Terrain, Particles, NavMesh Agents/Obstacles/Paths, Scripting (`unity_create_script`, `unity_get_component_api`)

## Available Resources (43)

| Category | Resource URIs |
|----------|---------------|
| **Project & Assets** | `unity://project/info`, `unity://assets`, `unity://assets/stats`, `unity://packages` |
| **Scene & Stats** | `unity://scene/hierarchy`, `unity://scene/list`, `unity://scene/stats`, `unity://scene/analysis`, `unity://memory/stats` |
| **Editor & Selection** | `unity://selection`, `unity://console/logs`, `unity://menu/items`, `unity://editor/windows` |
| **Scene Objects** | `unity://lights`, `unity://cameras`, `unity://terrains`, `unity://particle-systems`, `unity://ui/elements` |
| **Systems** | `unity://physics/settings`, `unity://tags`, `unity://layers`, `unity://animation/clips`, `unity://audio/clips`, `unity://audio/settings` |
| **Navigation** | `unity://navmesh/settings`, `unity://navmesh/agents` |
| **Build** | `unity://build/settings`, `unity://build/targets` |
| **2D** | `unity://sprites`, `unity://tilemaps`, `unity://tiles`, `unity://2d/physics` |
| **Scripting** | `unity://files/scripts`, `unity://scripts/status`, `unity://scripts/errors`, `unity://scripts/warnings`, `unity://scripts/templates`, `unity://components/types` |
| **Events & Progress** | `unity://events/recent`, `unity://events/types`, `unity://events/status`, `unity://progress` |
| **Gateway Audit Log** | `unity://operations/history` |

## Available Prompts (8)

`create_2d_character`, `setup_turn_based_system`, `create_grid_map`, `create_ui_menu`, `setup_unit_stats`, `create_audio_manager`, `optimize_scene`, `setup_save_system`.

## Testing

```bash
# Unit & contract tests (95 tests, no Unity Editor required)
npm test

# Regenerate tests/fixtures/gateway-rpc-map.json after adding/renaming tools
npm run sync:contract

# Live HTTP E2E smoke test (requires Unity Editor running on port 17890)
npm run test:e2e
```

## Requirements

- **Node.js 18+**
- **Unity 6.2, 6.3 LTS, or 6.5** with the `org.christowm.unity.mcp` package installed (HTTP RPC on `17890`, WebSocket events on `17891`)
