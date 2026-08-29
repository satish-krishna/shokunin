#!/usr/bin/env bash
# Configures the shokunin realm on a running Keycloak, then exports it.
# Usage: ./setup-realm.sh [http://localhost:8080] [admin] [admin]
set -euo pipefail

KC_URL="${1:-http://localhost:8080}"
KC_USER="${2:-admin}"
KC_PASS="${3:-admin}"
REALM=shokunin
KCADM="docker exec shokunin-keycloak-1 /opt/keycloak/bin/kcadm.sh"

$KCADM config credentials --server "$KC_URL" --realm master --user "$KC_USER" --password "$KC_PASS"

$KCADM create realms -s realm="$REALM" -s enabled=true -s organizationsEnabled=true

# One client per principal kind. The UI client is public and uses the authorization-code flow;
# the service client is confidential and uses client credentials. Direct-access grants are enabled
# on the UI client so tests can mint a user token without a browser round trip.
$KCADM create clients -r "$REALM" \
  -s clientId=shokunin-ui -s publicClient=true -s standardFlowEnabled=true -s directAccessGrantsEnabled=true \
  -s 'redirectUris=["http://localhost:5000/*"]'

$KCADM create clients -r "$REALM" \
  -s clientId=shokunin-svc -s publicClient=false -s serviceAccountsEnabled=true \
  -s standardFlowEnabled=false -s secret=shokunin-svc-secret

# Scopes tests request explicitly (ServiceTokenAsync("entities:read"), UserTokenAsync(Scopes.All),
# ...). Keycloak rejects a scope name that is not a client scope of the realm with "invalid_scope",
# so each must exist before any test can ask for it. Optional, not default, since a real caller
# should ask for it by name too. One entry per Shokunin.SharedKernel.Scopes constant, granted to
# BOTH clients: CommandIntakeActorAttributionTests needs a real user token (UserTokenAsync,
# shokunin-ui) that still reaches definitions:publish/entities:write/commands:submit-gated
# endpoints, not just a service token.
SVC_CLIENT_ID=$($KCADM get clients -r "$REALM" -q clientId=shokunin-svc --fields id --format csv --noquotes)
UI_CLIENT_ID=$($KCADM get clients -r "$REALM" -q clientId=shokunin-ui --fields id --format csv --noquotes)
for SCOPE in entities:read definitions:read definitions:publish entities:write commands:submit commands:read; do
  $KCADM create client-scopes -r "$REALM" -s name="$SCOPE" -s protocol=openid-connect
  SCOPE_ID=$($KCADM get client-scopes -r "$REALM" --fields id,name --format csv --noquotes \
    | grep ",$SCOPE\$" | cut -d, -f1)
  $KCADM update clients/"$SVC_CLIENT_ID"/optional-client-scopes/"$SCOPE_ID" -r "$REALM"
  $KCADM update clients/"$UI_CLIENT_ID"/optional-client-scopes/"$SCOPE_ID" -r "$REALM"
done

# The audience claim: a DEFAULT (not optional) client scope on both clients, carrying a hardcoded
# "oidc-audience-mapper" that stamps aud=shokunin-api onto every access token regardless of which
# other scopes were requested. Without this, every Keycloak client's tokens carry aud=account (the
# realm's own built-in "account" client scope), which validates against ANY client's token and so
# validates nothing -- Security:Audience must be able to name a value that is actually specific to
# this API, and "account" is not that value (whole-branch review, Finding 4).
$KCADM create client-scopes -r "$REALM" -s name=shokunin-api -s protocol=openid-connect \
  -s 'attributes."include.in.token.scope"=false'
AUD_SCOPE_ID=$($KCADM get client-scopes -r "$REALM" --fields id,name --format csv --noquotes \
  | grep ",shokunin-api\$" | cut -d, -f1)
$KCADM create client-scopes/"$AUD_SCOPE_ID"/protocol-mappers/models -r "$REALM" \
  -s name=shokunin-api-audience -s protocol=openid-connect -s protocolMapper=oidc-audience-mapper \
  -s 'config."included.custom.audience"=shokunin-api' \
  -s 'config."id.token.claim"=false' \
  -s 'config."access.token.claim"=true'
$KCADM update clients/"$SVC_CLIENT_ID"/default-client-scopes/"$AUD_SCOPE_ID" -r "$REALM"
$KCADM update clients/"$UI_CLIENT_ID"/default-client-scopes/"$AUD_SCOPE_ID" -r "$REALM"

# The realm's declarative user profile rejects a 2-character username with error-invalid-length
# by default (minimum 3). UserTokenAsync's fixture username is "pm", so the minimum is relaxed to
# 1 before the user is created. kcadm has no way to edit one array element of users/profile in
# place, so the profile is fetched, patched with sed, and pushed back.
$KCADM get users/profile -r "$REALM" > /tmp/shokunin-users-profile.json
sed -i '0,/"min" : 3/{s/"min" : 3/"min" : 1/}' /tmp/shokunin-users-profile.json
cat /tmp/shokunin-users-profile.json | docker exec -i shokunin-keycloak-1 /opt/keycloak/bin/kcadm.sh update users/profile -r "$REALM" -f -
rm -f /tmp/shokunin-users-profile.json

# A human principal for UserTokenAsync's direct-grant flow. email/firstName/lastName are set
# because the realm's declarative user profile marks all three required -- a user missing any of
# them fails direct-grant login with "Account is not fully set up" (invalid_grant) regardless of
# password correctness, which reads as a broken fixture rather than an incomplete profile.
PM_ID=$($KCADM create users -r "$REALM" -s username=pm -s enabled=true -s emailVerified=true \
  -s email=pm@shokunin.test -s firstName=Product -s lastName=Manager -i)
$KCADM set-password -r "$REALM" --userid "$PM_ID" --new-password pm --temporary=false

# The organization that carries the tenant. Plan A does not consume the claim; it is created
# here so Plan B inherits a proven fixture rather than rebuilding one.
$KCADM create organizations -r "$REALM" -s name=acme -s alias=acme -s enabled=true

echo "Configured. Exporting..."
# `kc.sh export` cannot run via `docker exec` while the server is up: dev mode's embedded H2
# database file-locks against the running JVM, and the export process fails with
# "The file is locked". Kept containers persist their writable layer across `stop`/`start`, so the
# realm survives: stop the running server, snapshot its filesystem, run the export against the
# snapshot in a throwaway container, copy the result out, then resume the original container.
docker stop shokunin-keycloak-1
docker commit shokunin-keycloak-1 shokunin-keycloak-export-tmp
docker rm -f shokunin-keycloak-export >/dev/null 2>&1 || true
docker run --name shokunin-keycloak-export --entrypoint /opt/keycloak/bin/kc.sh \
  shokunin-keycloak-export-tmp export --dir /tmp/kcexport --realm "$REALM" --users realm_file
docker cp shokunin-keycloak-export:/tmp/kcexport/"$REALM"-realm.json tools/keycloak/shokunin-realm.json
docker rm shokunin-keycloak-export
docker rmi shokunin-keycloak-export-tmp
docker start shokunin-keycloak-1
echo "Exported to tools/keycloak/shokunin-realm.json"
