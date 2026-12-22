#!/usr/bin/env bash
set -euo pipefail

if command -v systemctl >/dev/null 2>&1; then
    systemctl --user enable --now podman.socket >/dev/null 2>&1 || true
fi

if [ -z "${DOCKER_HOST:-}" ]; then
    PODMAN_SOCK="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/podman/podman.sock"
    if [ -S "${PODMAN_SOCK}" ]; then
        export DOCKER_HOST="unix://${PODMAN_SOCK}"
    fi
fi

export TESTCONTAINERS_RYUK_DISABLED="${TESTCONTAINERS_RYUK_DISABLED:-true}"

dotnet test --filter Category=Integration "$@"
