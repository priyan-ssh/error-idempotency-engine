#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
MCP_DIR="${REPO_ROOT}/src/IdempotencyEngine.Mcp"
CONTAINER_NAME="idempotency_mcp_e2e_$$"
PG_PORT="${PG_PORT:-55432}"
API_PORT="${API_PORT:-5089}"
export ENGINE_URL="http://127.0.0.1:${API_PORT}"

API_PID=""
cleanup() {
    if [ -n "${API_PID}" ] && kill -0 "${API_PID}" >/dev/null 2>&1; then
        kill "${API_PID}" >/dev/null 2>&1 || true
        wait "${API_PID}" >/dev/null 2>&1 || true
    fi
    podman rm -f "${CONTAINER_NAME}" >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "--> Starting ephemeral pgvector/pgvector:pg16 on port ${PG_PORT}..."
podman run -d --name "${CONTAINER_NAME}" \
    -p "127.0.0.1:${PG_PORT}:5432" \
    -e POSTGRES_DB=idempotency \
    -e POSTGRES_USER=dev \
    -e POSTGRES_PASSWORD=dev \
    pgvector/pgvector:pg16 >/dev/null

echo "--> Waiting for Postgres TCP port ${PG_PORT}..."
for _ in $(seq 1 40); do
    if python3 -c "import socket; s=socket.create_connection(('127.0.0.1', ${PG_PORT}), 1); s.close()" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done
sleep 1

echo "--> Building API & MCP server..."
dotnet build "${REPO_ROOT}/src/IdempotencyEngine.Api" --nologo -v q
(cd "${MCP_DIR}" && npm run build --silent)

echo "--> Starting IdempotencyEngine.Api on ${ENGINE_URL}..."
ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=${PG_PORT};Database=idempotency;Username=dev;Password=dev;" \
OnnxHardwareOptions__ExecutionProvider="CPU" \
OnnxHardwareOptions__DeviceType="CPU" \
dotnet run --no-build --project "${REPO_ROOT}/src/IdempotencyEngine.Api" -- --urls "${ENGINE_URL}" \
    >/tmp/mcp-e2e-api-$$.log 2>&1 &
API_PID=$!

for _ in $(seq 1 40); do
    if curl -fsS "${ENGINE_URL}/domains" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done
curl -fsS "${ENGINE_URL}/domains" >/dev/null

INSPECTOR=(npx -y @modelcontextprotocol/inspector --cli -e "ENGINE_URL=${ENGINE_URL}" node "${MCP_DIR}/dist/index.js")

echo "--> MCP tools/list"
"${INSPECTOR[@]}" --method tools/list | grep -q "lookup_error"

echo "--> MCP list_domains"
"${INSPECTOR[@]}" --method tools/call --tool-name list_domains | grep -q "default"

echo "--> MCP record_problem"
REC_OUT="$("${INSPECTOR[@]}" --method tools/call --tool-name record_problem --tool-arg text="psql connection to localhost refused" --tool-arg domain=default)"
echo "${REC_OUT}"
VARIANT_ID="$(python3 -c 'import json,sys; d=json.loads(sys.stdin.read()); t=json.loads(d["content"][0]["text"]); print(t["variant_id"])' <<< "${REC_OUT}")"

echo "--> MCP record_solution (variant_id=${VARIANT_ID})"
SOL_OUT="$("${INSPECTOR[@]}" --method tools/call --tool-name record_solution --tool-arg "variant_id=${VARIANT_ID}" --tool-arg text="systemctl start postgresql")"
echo "${SOL_OUT}"

echo "--> MCP lookup_error"
LOOK_OUT="$("${INSPECTOR[@]}" --method tools/call --tool-name lookup_error --tool-arg text="psql connection to localhost refused" --tool-arg domain=default)"
echo "${LOOK_OUT}"
grep -q "systemctl start postgresql" <<< "${LOOK_OUT}"

rm -f "/tmp/mcp-e2e-api-$$.log"
echo "MCP E2E PASSED!"
