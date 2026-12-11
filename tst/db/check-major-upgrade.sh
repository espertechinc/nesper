#!/usr/bin/env bash
# Checks that moving the test database to a new PostgreSQL major starts on a fresh,
# schema-loaded database. Starts the previous major, then the pinned one, on the same
# volume. Uses its own compose project and port, so the shared database is not touched.
# Requires Docker. Run by hand.

set -u -o pipefail

# Keep container paths unchanged under Git Bash.
export MSYS_NO_PATHCONV=1
export NESPER_PG_PORT=55432

# Relative file names keep the paths valid for Docker under Git Bash.
cd "$(dirname "${BASH_SOURCE[0]}")" || { echo "FAILED: cannot enter the script directory" >&2; exit 1; }

PROJECT=nesper-pgupgrade
COMPOSE_FILE=docker-compose.yml
EXPECTED_ROWS=10
OVERRIDE=

compose() {
    docker compose -p "$PROJECT" -f "$COMPOSE_FILE" "$@"
}

previous() {
    docker compose -p "$PROJECT" -f "$COMPOSE_FILE" -f "$OVERRIDE" "$@"
}

query() {
    compose exec -T database psql -U esper -d esper -tAc "$1" | tr -d '\r'
}

fail() {
    echo "FAILED: $1" >&2
    exit 1
}

cleanup() {
    compose down -v >/dev/null 2>&1
    if [ -n "$OVERRIDE" ]; then
        rm -f "$OVERRIDE"
    fi
}

major=$(sed -n 's/^[[:space:]]*image:[[:space:]]*postgres:\([0-9][0-9]*\)[[:space:]]*$/\1/p' "$COMPOSE_FILE" | tr -d '\r')
[[ "$major" =~ ^[0-9]+$ ]] || fail "could not read one pinned major from $COMPOSE_FILE"
older=$((major - 1))

trap cleanup EXIT
trap 'exit 1' INT TERM

OVERRIDE=$(mktemp ./upgrade-override.XXXXXX) || fail "could not create the override file"
printf 'services:\n  database:\n    image: postgres:%s\n' "$older" > "$OVERRIDE" || fail "could not write the override file"

compose down -v || fail "could not remove a leftover $PROJECT project"

echo "Starting postgres:$older"
previous up -d --wait || fail "postgres:$older did not become healthy"
previous down || fail "could not stop postgres:$older"

echo "Starting postgres:$major on the same volume"
compose up -d --wait || fail "postgres:$major did not become healthy on the volume left by postgres:$older"

version=$(query "SHOW server_version_num") || fail "could not read the server version"
[[ "$version" == "$major"* ]] || fail "expected server major $major, server_version_num is '$version'"

rows=$(query "SELECT count(*) FROM mytesttable") || fail "could not count the rows of mytesttable"
[ "$rows" = "$EXPECTED_ROWS" ] || fail "expected $EXPECTED_ROWS rows in mytesttable, found '$rows'"

echo "OK: postgres:$older to postgres:$major starts on a fresh, loaded database"
