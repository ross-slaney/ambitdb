// Automated E2E + adversarial security suite against real AmbitDB v0.6.0 (pg_ambit 1.3)
// + stock postgrest/postgrest:v12.2.8 + OIDC PKCE (matching oidc-client-ts flow).
// Verifies the org -> list -> item resource tree with ZERO shadow org/tenant tables,
// ZERO tenant_id columns, ZERO manual create_sort_index calls, and EXPLAIN-verified
// Custom Scan (AmbitSubtreeIndexScan) under protect_table FORCE RLS!
import test from "node:test";
import assert from "node:assert/strict";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { createDevOidcServer } from "../local/dev-oidc/server.mjs";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const AMBIT_IMAGE =
  process.env.AMBIT_IMAGE ||
  process.env.AMBITDB_IMAGE ||
  "ghcr.io/ross-slaney/ambitdb:0.6.0";
const PGRST_IMAGE = process.env.POSTGREST_IMAGE || "postgrest/postgrest:v12.2.8";
const SUFFIX = `${process.pid}-${crypto.randomBytes(4).toString("hex")}`;
const NET = `ambit-todo-net-${SUFFIX}`;
const DB_CTR = `ambit-todo-db-${SUFFIX}`;
const PGRST_CTR = `ambit-todo-pgrst-${SUFFIX}`;

function docker(...args) {
  return execFileSync("docker", args, { encoding: "utf8", stdio: ["pipe", "pipe", "pipe"] }).trim();
}

async function waitFor(fn, label, timeoutMs = 45_000) {
  const start = Date.now();
  while (Date.now() - start < timeoutMs) {
    try {
      if (await fn()) return;
    } catch { /* retry */ }
    await new Promise((r) => setTimeout(r, 400));
  }
  throw new Error(`Timed out waiting for ${label}`);
}

async function pkceLogin(oidcUrl, userKey) {
  const meta = await (await fetch(`${oidcUrl}/.well-known/openid-configuration`)).json();
  const verifier = crypto.randomBytes(32).toString("base64url");
  const challenge = crypto.createHash("sha256").update(verifier).digest("base64url");
  const state = crypto.randomBytes(8).toString("hex");
  const nonce = crypto.randomBytes(8).toString("hex");
  const redirectUri = "http://127.0.0.1/callback";

  const authRes = await fetch(meta.authorization_endpoint, {
    method: "POST",
    redirect: "manual",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      user: userKey,
      client_id: "todo-local",
      redirect_uri: redirectUri,
      state,
      nonce,
      code_challenge: challenge,
      audience: "ambitdb:db:local",
    }),
  });
  assert.equal(authRes.status, 302);
  const cb = new URL(authRes.headers.get("location"));
  assert.equal(cb.searchParams.get("state"), state);

  const tokRes = await fetch(meta.token_endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      grant_type: "authorization_code",
      client_id: "todo-local",
      code: cb.searchParams.get("code"),
      redirect_uri: redirectUri,
      code_verifier: verifier,
    }),
  });
  assert.equal(tokRes.status, 200);
  const tokens = await tokRes.json();
  assert.ok(tokens.id_token, "Expected OIDC id_token for oidc-client-ts");
  const idClaims = JSON.parse(Buffer.from(tokens.id_token.split(".")[1], "base64url").toString("utf8"));
  assert.equal(idClaims.nonce, nonce);
  assert.equal(idClaims.aud, "todo-local");
  return tokens.access_token;
}

async function rest(baseUrl, token, reqPath, init = {}) {
  const headers = { "Content-Type": "application/json", Prefer: "return=representation", ...(init.headers || {}) };
  if (token) headers.Authorization = `Bearer ${token}`;
  const res = await fetch(`${baseUrl}${reqPath}`, { ...init, headers });
  const text = await res.text();
  let body = text;
  try { body = text ? JSON.parse(text) : null; } catch { /* raw */ }
  return { status: res.status, body };
}

test("Track 2B Resource-tree PostgREST + AmbitDB 0.6.0 OIDC & AmbitSubtreeIndexScan end-to-end", async (t) => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "ambit-todo-"));
  const jwksPath = path.join(tmpDir, "jwks.json");
  const oidc = createDevOidcServer({ defaultAudience: "ambitdb:db:local", jwksOutputPath: jwksPath });
  // Bind ephemeral port (0) on 127.0.0.1 — never collides with pre-existing local containers
  const addr = await oidc.listen(0, "127.0.0.1");
  const oidcUrl = `http://127.0.0.1:${addr.port}`;
  oidc.setIssuer(oidcUrl);

  let restUrl = "";
  t.after(async () => {
    for (const c of [PGRST_CTR, DB_CTR]) {
      try { docker("rm", "-f", c); } catch { /* ignore */ }
    }
    try { docker("network", "rm", NET); } catch { /* ignore */ }
    await oidc.close();
    fs.rmSync(tmpDir, { recursive: true, force: true });
  });

  // DB container stays strictly on the isolated Docker bridge network (no host port 5432 published)
  docker("network", "create", NET);
  docker(
    "run", "-d", "--name", DB_CTR, "--network", NET,
    "-e", "POSTGRES_DB=ambit_todos",
    "-e", "POSTGRES_PASSWORD=pgrst-e2e-admin",
    "-v", `${path.join(ROOT, "schema.sql")}:/docker-entrypoint-initdb.d/020-schema.sql:ro`,
    "-v", `${path.join(ROOT, "local", "seed.sql")}:/docker-entrypoint-initdb.d/030-seed.sql:ro`,
    AMBIT_IMAGE
  );

  // Wait on TCP (-h 127.0.0.1) so we don't race docker-entrypoint.sh's temporary Unix-socket initdb shutdown
  await waitFor(() => {
    docker("exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-c", "SELECT 1 FROM public.org_directory LIMIT 1");
    return true;
  }, "AmbitDB schema + seed");

  // Re-apply schema.sql and local/seed.sql to prove 100% idempotency
  docker("exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-v", "ON_ERROR_STOP=1", "-f", "/docker-entrypoint-initdb.d/020-schema.sql");
  docker("exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-v", "ON_ERROR_STOP=1", "-f", "/docker-entrypoint-initdb.d/030-seed.sql");

  // Assert pg_ambit 1.3+, zero tenant_id/org_id columns, zero legacy create_sort_index, and auto-mirrored ckey indexes
  const badCols = docker(
    "exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-tAc",
    "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND column_name IN ('tenant_id', 'org_id')"
  );
  assert.equal(badCols, "0", "Schema must not contain tenant_id or org_id columns");

  const legacySortCount = docker(
    "exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-tAc",
    "SELECT count(*) FROM ambit_sys.sort_indexes"
  );
  assert.equal(legacySortCount, "0", "Schema must not use legacy ambit.create_sort_index");

  const mirroredCkeyCount = Number(
    docker(
      "exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-tAc",
      "SELECT count(*) FROM ambit_sys.ckey_indexes WHERE table_regclass IN ('public.lists'::regclass, 'public.items'::regclass)"
    )
  );
  assert.ok(mirroredCkeyCount >= 4, `Expected auto-mirrored ambit_ckey_ops GiST indexes on lists & items, got ${mirroredCkeyCount}`);

  // Verify EXPLAIN under protect_table FORCE RLS (executing as postgrest_api delegate bound to user:alice)
  // selects Custom Scan (AmbitSubtreeIndexScan) on ORDER BY ... LIMIT ... for both lists and items!
  const listsExplain = docker(
    "exec", "-e", "PGPASSWORD=pgrst-local-dev", DB_CTR,
    "psql", "-h", "127.0.0.1", "-U", "postgrest_api", "-d", "ambit_todos", "-v", "ON_ERROR_STOP=1",
    "-c", "BEGIN; SELECT ambit.set_principal('user:alice'); EXPLAIN (COSTS OFF) SELECT id, resource_id, title, created_at FROM public.lists ORDER BY created_at DESC, id DESC LIMIT 20; COMMIT;"
  );
  assert.ok(
    listsExplain.includes("Custom Scan (AmbitSubtreeIndexScan)"),
    `Expected Custom Scan (AmbitSubtreeIndexScan) on public.lists ORDER BY ... LIMIT 20 under protect_table RLS, got:\n${listsExplain}`
  );

  const itemsExplain = docker(
    "exec", "-e", "PGPASSWORD=pgrst-local-dev", DB_CTR,
    "psql", "-h", "127.0.0.1", "-U", "postgrest_api", "-d", "ambit_todos", "-v", "ON_ERROR_STOP=1",
    "-c", "BEGIN; SELECT ambit.set_principal('user:alice'); EXPLAIN (COSTS OFF) SELECT id, list_id, resource_id, title, created_at FROM public.items WHERE list_id = 1 ORDER BY id ASC LIMIT 20; COMMIT;"
  );
  assert.ok(
    itemsExplain.includes("Custom Scan (AmbitSubtreeIndexScan)"),
    `Expected Custom Scan (AmbitSubtreeIndexScan) on public.items WHERE list_id = 1 ORDER BY id ASC LIMIT 20 under protect_table RLS, got:\n${itemsExplain}`
  );

  // Publish PostgREST on an OS-assigned ephemeral loopback port (127.0.0.1:0:3000)
  docker(
    "run", "-d", "--name", PGRST_CTR, "--network", NET,
    "-p", "127.0.0.1:0:3000",
    "-e", `PGRST_DB_URI=postgres://postgrest_api:pgrst-local-dev@${DB_CTR}:5432/ambit_todos`,
    "-e", "PGRST_DB_SCHEMAS=public,app",
    "-e", "PGRST_DB_ANON_ROLE=postgrest_api",
    "-e", "PGRST_DB_PRE_REQUEST=ambit.postgrest_pre_request",
    "-e", "PGRST_DB_CHANNEL_ENABLED=false",
    "-e", "PGRST_JWT_SECRET=@/etc/pgrst/jwks.json",
    "-e", "PGRST_JWT_AUD=ambitdb:db:local",
    "-v", `${jwksPath}:/etc/pgrst/jwks.json:ro`,
    PGRST_IMAGE
  );

  const portLine = docker("port", PGRST_CTR, "3000/tcp");
  restUrl = `http://127.0.0.1:${portLine.split(":").pop().trim()}`;

  await waitFor(async () => {
    const r = await fetch(`${restUrl}/lists`);
    return r.status === 401 || r.status === 403;
  }, "PostgREST ready");

  const alice = await pkceLogin(oidcUrl, "alice");
  const bob = await pkceLogin(oidcUrl, "bob");
  const carol = await pkceLogin(oidcUrl, "carol");
  const mallory = await pkceLogin(oidcUrl, "mallory");

  // 1. Anonymous fails closed (401/403) on views, tables, helpers, and generic /rpc/can_batch
  assert.ok([401, 403].includes((await rest(restUrl, null, "/orgs")).status));
  assert.ok([401, 403].includes((await rest(restUrl, null, "/lists")).status));
  assert.ok([401, 403].includes((await rest(restUrl, null, "/org_directory")).status));
  assert.ok([401, 403].includes((await rest(restUrl, null, "/rpc/org_of_list", {
    method: "POST",
    body: JSON.stringify({ p_list_resource_id: "list:acme_launch" }),
  })).status));
  const anonBatch = await rest(restUrl, null, "/rpc/can_batch", {
    method: "POST",
    body: JSON.stringify({ permissions: [], resource_ids: [] }),
  });
  assert.ok([401, 403].includes(anonBatch.status), `Anon /rpc/can_batch must fail closed, got ${anonBatch.status}`);

  // 2. Strict resource-tree isolation across orgs view, directory, lists, and items
  const aliceOrgs = await rest(restUrl, alice, "/orgs?order=name.asc");
  assert.equal(aliceOrgs.status, 200);
  assert.deepEqual(aliceOrgs.body.map((x) => x.resource_id), ["org:acme"]);

  const malloryOrgs = await rest(restUrl, mallory, "/orgs?order=name.asc");
  assert.equal(malloryOrgs.status, 200);
  assert.deepEqual(malloryOrgs.body.map((x) => x.resource_id), ["org:globex"]);

  // Directory returns only same-org teammates
  const aliceTeammates = await rest(restUrl, alice, "/org_directory?resource_id=eq.org:acme&order=email.asc");
  assert.deepEqual(aliceTeammates.body.map((x) => x.email), ["alice@acme.local", "bob@acme.local", "carol@acme.local"]);
  const malloryTeammates = await rest(restUrl, mallory, "/org_directory?order=email.asc");
  assert.deepEqual(malloryTeammates.body.map((x) => x.email), ["mallory@globex.local"]);

  // Lists return computed org_resource_id straight from ambit.resources Euler intervals
  const aliceLists = await rest(restUrl, alice, "/lists?select=*,org_resource_id&order=id.asc&limit=20");
  assert.equal(aliceLists.status, 200);
  const acmeList = aliceLists.body[0];
  assert.equal(acmeList.resource_id, "list:acme_launch");
  assert.equal(acmeList.org_resource_id, "org:acme");

  const malloryLists = await rest(restUrl, mallory, "/lists?select=*,org_resource_id&order=id.desc&limit=20");
  assert.deepEqual(malloryLists.body.map((x) => x.resource_id), ["list:globex_secret"]);
  assert.equal(malloryLists.body[0].org_resource_id, "org:globex");

  // Oracle probe on org_of_list for an invisible list must return null
  const oracleProbe = await rest(restUrl, mallory, "/rpc/org_of_list", {
    method: "POST",
    body: JSON.stringify({ p_list_resource_id: "list:acme_launch" }),
  });
  assert.equal(oracleProbe.status, 200);
  assert.equal(oracleProbe.body, null);

  // Direct POST /lists without list.create action fails closed (with or without fabricated resource_id);
  // invalid parent type (list under list) and cross-org list.create fail closed
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/lists", { method: "POST", body: JSON.stringify({ title: "Bypass" }) })).status));
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/lists", { method: "POST", body: JSON.stringify({ resource_id: "list:fake", title: "Bypass" }) })).status));
  assert.ok([400, 401, 403].includes((await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.create", payload: { resource_id: acmeList.resource_id, title: "Nested under list" } }),
  })).status));
  assert.ok([401, 403].includes((await rest(restUrl, mallory, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.create", payload: { resource_id: "org:acme", title: "Attack" } }),
  })).status));
  assert.ok([401, 403].includes((await rest(restUrl, mallory, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "item.complete", payload: { resource_id: "item:acme_1" } }),
  })).status));

  // Cross-org sharing guard (p_require_same_ancestor_type => 'org'):
  // Even Alice (Acme Admin & list_owner) CANNOT share an Acme list with Mallory (Globex)
  const crossOrgShare = await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({
      action_key: "list.share",
      payload: { resource_id: acmeList.resource_id, principal_id: "user:mallory", role_key: "list_viewer" },
    }),
  });
  assert.ok([401, 403].includes(crossOrgShare.status), `Cross-org share must be rejected by pg_ambit, got ${crossOrgShare.status}`);

  // 3. Same-org private lists created via list.create + org_admin inheritance + immutability
  assert.equal((await rest(restUrl, bob, "/lists")).body.length, 0);

  const bobCreateRes = await rest(restUrl, bob, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.create", payload: { resource_id: "org:acme", title: "Bob Sprint Tasks" } }),
  });
  assert.equal(bobCreateRes.status, 200, `list.create failed: ${JSON.stringify(bobCreateRes.body)}`);
  const bobList = bobCreateRes.body;
  assert.equal(bobList.created_by, "user:bob");
  assert.equal(bobList.org_resource_id, "org:acme");

  // Mutating created_by or resource_id on PATCH is rejected
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/lists?id=eq.${bobList.id}`, { method: "PATCH", body: JSON.stringify({ created_by: "user:alice" }) })).status));
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/lists?id=eq.${bobList.id}`, { method: "PATCH", body: JSON.stringify({ resource_id: "list:hijack" }) })).status));

  // Alice (Acme Admin) inherits visibility; Carol (Acme Member) & Mallory (Globex) see 0 rows
  assert.equal((await rest(restUrl, alice, `/lists?id=eq.${bobList.id}`)).body.length, 1);
  assert.equal((await rest(restUrl, carol, `/lists?id=eq.${bobList.id}`)).body.length, 0);
  assert.equal((await rest(restUrl, mallory, `/lists?id=eq.${bobList.id}`)).body.length, 0);

  // 4. Share by teammate email (viewer -> editor), built-in /rpc/can_batch, and action_only completion
  const shareByEmail = await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({
      action_key: "list.share",
      payload: { resource_id: acmeList.resource_id, email: "bob@acme.local", role_key: "list_viewer" },
    }),
  });
  assert.equal(shareByEmail.status, 200);

  // Escalating grant role beyond p_allowed_grant_roles is rejected
  const escalateRole = await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({
      action_key: "list.share",
      payload: { resource_id: acmeList.resource_id, email: "bob@acme.local", role_key: "list_owner" },
    }),
  });
  assert.ok([401, 403].includes(escalateRole.status));

  const bobCaps = await rest(restUrl, bob, "/rpc/can_batch", {
    method: "POST",
    body: JSON.stringify({ permissions: ["list.read", "item.create", "list.share"], resource_ids: [acmeList.resource_id] }),
  });
  assert.equal(bobCaps.status, 200);
  const capLookup = Object.fromEntries(bobCaps.body.map((r) => [r.permission, r.allowed]));
  assert.deepEqual(capLookup, { "list.read": true, "item.create": false, "list.share": false });

  // Viewer cannot add items; upgrade to list_editor by email
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/items", { method: "POST", body: JSON.stringify({ list_id: acmeList.id, title: "Nope" }) })).status));
  assert.equal((await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.share", payload: { resource_id: acmeList.resource_id, email: "bob@acme.local", role_key: "list_editor" } }),
  })).status, 200);

  // Forging created_by or setting action_only completed=true on POST /items is rejected
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/items", {
    method: "POST",
    body: JSON.stringify({ list_id: acmeList.id, title: "Spoof", created_by: "user:alice" }),
  })).status));
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/items", {
    method: "POST",
    body: JSON.stringify({ list_id: acmeList.id, title: "Bypass", completed: true }),
  })).status));

  const newItem = (await rest(restUrl, bob, "/items", {
    method: "POST",
    body: JSON.stringify({ list_id: acmeList.id, title: "Test resource-tree item" }),
  })).body[0];
  assert.equal(newItem.created_by, "user:bob");

  // Direct PATCH on action_only column `completed` is rejected; item.complete succeeds
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/items?id=eq.${newItem.id}`, { method: "PATCH", body: JSON.stringify({ completed: true }) })).status));
  const completed = await rest(restUrl, bob, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "item.complete", payload: { resource_id: newItem.resource_id } }),
  });
  assert.equal(completed.status, 200);
  assert.equal(completed.body.completed, true);
  assert.equal(completed.body.completed_by, "user:bob");

  // Revoke Bob's access and verify immediate loss of visibility
  assert.equal((await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.unshare", payload: { resource_id: acmeList.resource_id, principal_id: "user:bob" } }),
  })).status, 200);
  assert.equal((await rest(restUrl, bob, `/lists?id=eq.${acmeList.id}`)).body.length, 0);

  // 5. Leaf-to-root cascade delete cleans up ambit.resources atomically
  assert.ok([200, 204].includes((await rest(restUrl, bob, `/lists?id=eq.${bobList.id}`, { method: "DELETE" })).status));
  const rem = docker(
    "exec", "-e", "PGPASSWORD=pgrst-e2e-admin", DB_CTR,
    "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "ambit_todos", "-tAc",
    `SELECT count(*) FROM ambit.resources WHERE id = '${bobList.resource_id}'`
  );
  assert.equal(rem, "0");
});
