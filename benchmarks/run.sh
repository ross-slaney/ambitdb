#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
IMAGE="${AMBIT_IMAGE:-ambitdb:dev}"
CONTAINER="ambitdb-bench-1m"
PORT="${BENCH_PG_PORT:-55433}"

cleanup() {
    docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
}
trap cleanup EXIT

cleanup

echo "Starting benchmark container ($IMAGE) on port $PORT..."
docker run -d \
    --name "$CONTAINER" \
    --shm-size=2g \
    -e POSTGRES_HOST_AUTH_METHOD=trust \
    -p "${PORT}:5432" \
    "$IMAGE" \
    -c shared_buffers=512MB \
    -c work_mem=64MB \
    -c maintenance_work_mem=512MB \
    -c effective_cache_size=2GB \
    >/dev/null

sleep 2
for _ in $(seq 1 40); do
    if docker exec "$CONTAINER" psql -h localhost -U postgres -c "SELECT 1;" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done

BENCH_PG_HOST=localhost BENCH_PG_PORT="$PORT" \
    uv run --python 3.12 --with "psycopg[binary]>=3.2,<4.0" \
    python "$SCRIPT_DIR/benchmark.py"
