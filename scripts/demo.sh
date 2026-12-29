#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
MCP_DIR="${REPO_ROOT}/src/IdempotencyEngine.Mcp"
CONTAINER_NAME="idempotency_demo_$$"
PG_PORT="${PG_PORT:-55433}"
API_PORT="${API_PORT:-5081}"
BASE_URL="http://127.0.0.1:${API_PORT}"

API_PID=""
cleanup() {
    if [ -n "${API_PID}" ] && kill -0 "${API_PID}" >/dev/null 2>&1; then
        kill "${API_PID}" >/dev/null 2>&1 || true
        wait "${API_PID}" >/dev/null 2>&1 || true
    fi
    podman rm -f "${CONTAINER_NAME}" >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "1. Starting pgvector/pgvector:pg16 on 127.0.0.1:${PG_PORT}..."
podman run -d --name "${CONTAINER_NAME}" \
    -p "127.0.0.1:${PG_PORT}:5432" \
    -e POSTGRES_DB=develop \
    -e POSTGRES_USER=dev \
    -e POSTGRES_PASSWORD=dev \
    pgvector/pgvector:pg16 >/dev/null

for _ in $(seq 1 40); do
    if python3 -c "import socket; s=socket.create_connection(('127.0.0.1', ${PG_PORT}), 1); s.close()" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done
sleep 1

echo "2. Building & launching API on ${BASE_URL}..."
dotnet build "${REPO_ROOT}/src/IdempotencyEngine.Api" --nologo -v q
(cd "${MCP_DIR}" && npm run build --silent)

ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=${PG_PORT};Database=develop;Username=dev;Password=dev;" \
OnnxHardwareOptions__ExecutionProvider="CPU" \
OnnxHardwareOptions__DeviceType="CPU" \
dotnet run --no-build --project "${REPO_ROOT}/src/IdempotencyEngine.Api" -- --urls "${BASE_URL}" \
    >/tmp/demo-api-$$.log 2>&1 &
API_PID=$!

for _ in $(seq 1 40); do
    if curl -fsS "${BASE_URL}/domains" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done

echo "3. Curl flow: ingest -> lookup (no fix) -> record solution -> lookup (fix returned)..."
INGEST_RES="$(curl -fsS -X POST "${BASE_URL}/ingest/sync" -H "content-type: application/json" \
    -d '{"kind":"error","domain":"database","origin":"agent","samples":[{"event_id":"demo-evt-1","raw_text":"psql connection to localhost port 5432 refused","context":{"host":"devbox","service":"postgresql"},"collapsed_count":1}]}')"
echo "${INGEST_RES}" | python3 -m json.tool
VARIANT_ID="$(python3 -c 'import json,sys; print(json.loads(sys.stdin.read())["samples"][0]["variant_id"])' <<< "${INGEST_RES}")"

echo "Lookup before solution:"
curl -fsS -X POST "${BASE_URL}/lookup" -H "content-type: application/json" \
    -d '{"kind":"error","domain":"database","text":"psql connection to localhost port 5432 refused","context":{"host":"devbox","service":"postgresql"}}' | python3 -m json.tool

echo "Record solution:"
curl -fsS -X POST "${BASE_URL}/variants/${VARIANT_ID}/solutions" -H "content-type: application/json" \
    -d '{"text":"systemctl start postgresql","recorded_by":"human"}' | python3 -m json.tool

echo "Lookup after solution:"
curl -fsS -X POST "${BASE_URL}/lookup" -H "content-type: application/json" \
    -d '{"kind":"error","domain":"database","text":"psql connection to localhost port 5432 refused","context":{"host":"devbox","service":"postgresql"}}' | python3 -m json.tool

echo "4. MCP Inspector round-trip:"
ENGINE_URL="${BASE_URL}" npx -y @modelcontextprotocol/inspector --cli -e "ENGINE_URL=${BASE_URL}" \
    node "${MCP_DIR}/dist/index.js" \
    --method tools/call --tool-name lookup_error \
    --tool-arg text="psql connection to localhost port 5432 refused" \
    --tool-arg kind=error --tool-arg domain=database \
    --tool-arg 'context={"host":"devbox","service":"postgresql"}'

rm -f "/tmp/demo-api-$$.log"
echo "Demo completed cleanly!"
