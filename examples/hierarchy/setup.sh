#!/usr/bin/env bash
set -euo pipefail

# Publishes the Application -> Module -> Feature/Bug statecharts and seeds the
# example entity hierarchy into a running Shokunin host.
#
# Usage:
#   ./examples/hierarchy/setup.sh [SHOKUNIN_URL] [--no-commands]
#
# Environment variables:
#   SHOKUNIN_URL    Base URL of the Shokunin host (default: http://127.0.0.1:5055)
#   SHOKUNIN_TOKEN  Optional bearer token sent as Authorization: Bearer <token>

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BASE_URL="${SHOKUNIN_URL:-http://127.0.0.1:5055}"
RUN_COMMANDS=true

for arg in "$@"; do
  case "$arg" in
    --no-commands)
      RUN_COMMANDS=false
      ;;
    http://*|https://*)
      BASE_URL="${arg%/}"
      ;;
    *)
      echo "Unknown argument: $arg" >&2
      echo "Usage: $0 [SHOKUNIN_URL] [--no-commands]" >&2
      exit 1
      ;;
  esac
done

BASE_URL="${BASE_URL%/}"

if ! command -v curl >/dev/null 2>&1 || ! command -v jq >/dev/null 2>&1; then
  echo "Error: curl and jq are required." >&2
  exit 1
fi

AUTH_ARGS=()
if [[ -n "${SHOKUNIN_TOKEN:-}" ]]; then
  AUTH_ARGS=(-H "Authorization: Bearer ${SHOKUNIN_TOKEN}")
fi

post_json() {
  local path="$1"
  local body="$2"
  local tmp
  tmp="$(mktemp)"
  local code
  code="$(curl -sS -o "$tmp" -w "%{http_code}" \
    -X POST \
    -H "Content-Type: application/json" \
    "${AUTH_ARGS[@]}" \
    -d "$body" \
    "${BASE_URL}${path}")"
  local resp
  resp="$(cat "$tmp")"
  rm -f "$tmp"
  printf '%s\n%s' "$code" "$resp"
}

echo "Setting up hierarchy example against ${BASE_URL}..."

for id in application module feature bug; do
  file="${DIR}/${id}.statechart.json"
  payload="$(jq -n --arg id "$id" --rawfile text "$file" '{id: $id, kind: "Statechart", text: $text}')"
  result="$(post_json "/v1/definitions" "$payload")"
  code="$(printf '%s\n' "$result" | head -n1)"
  body="$(printf '%s\n' "$result" | tail -n +2)"
  if [[ "$code" == "200" || "$code" == "201" ]]; then
    ver="$(printf '%s' "$body" | jq -r '.version // "?"')"
    echo "  [definition] ${id}@v${ver} (HTTP ${code})"
  else
    echo "  [definition] FAILED ${id} (HTTP ${code}): ${body}" >&2
    exit 1
  fi
done

while IFS= read -r entity; do
  id="$(printf '%s' "$entity" | jq -r '.id')"
  result="$(post_json "/v1/entities" "$entity")"
  code="$(printf '%s\n' "$result" | head -n1)"
  body="$(printf '%s\n' "$result" | tail -n +2)"
  if [[ "$code" == "200" || "$code" == "201" ]]; then
    state="$(printf '%s' "$body" | jq -r '.state // "?"')"
    echo "  [entity]     ${id} -> ${state} (HTTP ${code})"
  elif [[ "$code" == "409" ]]; then
    echo "  [entity]     ${id} already exists (HTTP 409, skipped)"
  else
    echo "  [entity]     FAILED ${id} (HTTP ${code}): ${body}" >&2
    exit 1
  fi
done < <(jq -c '.[]' "${DIR}/entities.json")

if [[ "$RUN_COMMANDS" == "true" ]]; then
  while IFS= read -r cmd; do
    entity_id="$(printf '%s' "$cmd" | jq -r '.entityId')"
    event="$(printf '%s' "$cmd" | jq -r '.event')"
    req="$(printf '%s' "$cmd" | jq -c '{commandId, event, payload}')"
    result="$(post_json "/v1/entities/${entity_id}/commands" "$req")"
    code="$(printf '%s\n' "$result" | head -n1)"
    body="$(printf '%s\n' "$result" | tail -n +2)"
    if [[ "$code" == "200" || "$code" == "201" || "$code" == "202" ]]; then
      echo "  [command]    ${entity_id} <- ${event} (HTTP ${code})"
    else
      echo "  [command]    FAILED ${entity_id} <- ${event} (HTTP ${code}): ${body}" >&2
      exit 1
    fi
  done < <(jq -c '.[]' "${DIR}/commands.json")
fi

echo "Done. Current entities:"
curl -sS "${AUTH_ARGS[@]}" "${BASE_URL}/v1/entities" | jq -r '.items[] | "  \(.id) (\(.entityType), parent=\(.parentId // "root")) -> \(.state) [\(.status)]"'
