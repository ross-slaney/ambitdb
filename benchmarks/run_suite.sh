#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
IMAGE="${AMBIT_IMAGE:-ambitdb:v060}"
CONTAINER="${AMBIT_CONTAINER:-ambit_bench_v060}"
PORT="${BENCH_PG_PORT:-15439}"

cleanup() {
    docker rm -fv "$CONTAINER" >/dev/null 2>&1 || true
}
trap cleanup EXIT

cleanup

echo "Starting multi-axis suite container ($IMAGE) on port $PORT..."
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
    -c max_wal_size=2GB \
    -c checkpoint_timeout=30min \
    -c max_connections=100 \
    >/dev/null

for i in $(seq 1 60); do
    if docker exec "$CONTAINER" psql -h localhost -U postgres -tAc \
        "SELECT 1 FROM pg_database WHERE datname = 'ambit_template' AND datistemplate;" 2>/dev/null | grep -qx 1; then
        break
    fi
    sleep 0.5
    if [ "$i" -eq 60 ]; then
        echo "ERROR: Container did not become ready" >&2
        docker logs "$CONTAINER" >&2 || true
        exit 1
    fi
done

BENCH_PG_HOST=localhost BENCH_PG_PORT="$PORT" \
    uv run --python 3.12 --with "psycopg[binary]>=3.2,<4.0" \
    python "$SCRIPT_DIR/suite.py" "$@"
