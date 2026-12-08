// Automated multi-tenant E2E test against real ghcr.io/ross-slaney/ambitdb:0.4.0
// + stock postgrest/postgrest:v12.2.8 + OIDC PKCE (matching oidc-client-ts flow).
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
const AMBITDB_IMAGE = process.env.AMBITDB_IMAGE || process.env.AMBIT_IMAGE || "ghcr.io/ross-slaney/ambitdb:0.4.0";
const PGRST_IMAGE = process.env.POSTGREST_IMAGE || "postgrest/postgrest:v12.2.8";
const SUFFIX = crypto.randomBytes(4).toString("hex");
const NET = `ambit-mt-todo-net-${SUFFIX}`;
const DB_CTR = `ambit-mt-todo-db-${SUFFIX}`;
const PGRST_CTR = `ambit-mt-todo-pgrst-${SUFFIX}`;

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
  const redirectUri = "http://localhost:5173/callback";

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
  // Verify standard OIDC id_token (required by oidc-client-ts) carries matching nonce + client_id aud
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

test("Multi-tenant PostgREST + AmbitDB 0.4.0 OIDC end-to-end", async (t) => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "ambit-mt-todo-"));
  const jwksPath = path.join(tmpDir, "jwks.json");
  const oidc = createDevOidcServer({ defaultAudience: "ambitdb:db:local", jwksOutputPath: jwksPath });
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

  docker("network", "create", NET);
  docker(
    "run", "-d", "--name", DB_CTR, "--network", NET,
    "-e", "POSTGRES_DB=ambit_todos",
    "-e", "POSTGRES_PASSWORD=pgrst-e2e-admin",
    "-v", `${path.join(ROOT, "schema.sql")}:/docker-entrypoint-initdb.d/020-schema.sql:ro`,
    "-v", `${path.join(ROOT, "local", "seed.sql")}:/docker-entrypoint-initdb.d/030-seed.sql:ro`,
    AMBITDB_IMAGE
  );

  await waitFor(() => {
    docker("exec", DB_CTR, "psql", "-U", "postgres", "-d", "ambit_todos", "-c", "SELECT 1 FROM public.tenant_members LIMIT 1");
    return true;
  }, "AmbitDB schema + seed");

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
    const r = await fetch(`${restUrl}/tenants`);
    return r.status === 401 || r.status === 403;
  }, "PostgREST ready");

  const alice = await pkceLogin(oidcUrl, "alice");
  const bob = await pkceLogin(oidcUrl, "bob");
  const carol = await pkceLogin(oidcUrl, "carol");
  const mallory = await pkceLogin(oidcUrl, "mallory");

  // 1. Anonymous fails closed (401/403) on tables and generic /rpc/can_batch (even empty arrays)
  assert.ok([401, 403].includes((await rest(restUrl, null, "/tenants")).status));
  assert.ok([401, 403].includes((await rest(restUrl, null, "/tenant_members")).status));
  const anonBatch = await rest(restUrl, null, "/rpc/can_batch", {
    method: "POST",
    body: JSON.stringify({ permissions: [], resource_ids: [] }),
  });
  assert.ok([401, 403].includes(anonBatch.status), `Anon /rpc/can_batch must fail closed, got ${anonBatch.status}`);

  // 2. Strict multi-tenant isolation across tenants, teammate directory, lists, and items
  const aliceTenants = await rest(restUrl, alice, "/tenants?order=id.asc");
  assert.deepEqual(aliceTenants.body.map((x) => x.resource_id), ["tenant:acme"]);
  const acmeId = aliceTenants.body[0].id;

  const malloryTenants = await rest(restUrl, mallory, "/tenants?order=id.asc");
  assert.deepEqual(malloryTenants.body.map((x) => x.resource_id), ["tenant:globex"]);
  const globexId = malloryTenants.body[0].id;

  // Teammate directory only returns same-tenant users
  const aliceTeammates = await rest(restUrl, alice, `/tenant_members?tenant_id=eq.${acmeId}&order=email.asc`);
  assert.deepEqual(aliceTeammates.body.map((x) => x.email), ["alice@acme.local", "bob@acme.local", "carol@acme.local"]);
  const malloryTeammates = await rest(restUrl, mallory, "/tenant_members?order=email.asc");
  assert.deepEqual(malloryTeammates.body.map((x) => x.email), ["mallory@globex.local"]);

  const acmeList = (await rest(restUrl, alice, "/todo_lists?order=id.asc")).body[0];
  assert.equal(acmeList.resource_id, "todo_list:acme_launch");
  assert.deepEqual((await rest(restUrl, mallory, "/todo_lists")).body.map((x) => x.resource_id), ["todo_list:globex_secret"]);

  // Mallory cannot insert into Acme, complete Acme items, or share Acme lists
  assert.ok([401, 403].includes((await rest(restUrl, mallory, "/todo_lists", { method: "POST", body: JSON.stringify({ tenant_id: acmeId, title: "Attack" }) })).status));
  assert.ok([401, 403].includes((await rest(restUrl, mallory, "/rpc/run_action", { method: "POST", body: JSON.stringify({ action_key: "item.complete", payload: { resource_id: "todo_item:acme_1" } }) })).status));

  // Cross-tenant sharing guard (p_require_same_ancestor_type => 'tenant'):
  // Even Alice (Acme Admin & list_owner) CANNOT share an Acme list with Mallory (Globex)!
  const crossTenantShare = await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({
      action_key: "list.share",
      payload: { resource_id: acmeList.resource_id, principal_id: "user:mallory", role_key: "list_viewer" },
    }),
  });
  assert.ok([401, 403].includes(crossTenantShare.status), `Cross-tenant share must be rejected by pg_ambit, got ${crossTenantShare.status}`);

  // 3. Same-tenant private lists + tenant_admin inheritance + built-in created_by protection
  assert.equal((await rest(restUrl, bob, "/todo_lists")).body.length, 0);

  // Forging created_by on INSERT is rejected by pg_ambit's built-in p_created_by_column
  const spoofList = await rest(restUrl, bob, "/todo_lists", {
    method: "POST",
    body: JSON.stringify({ tenant_id: acmeId, title: "Spoof", created_by: "user:alice" }),
  });
  assert.ok([401, 403].includes(spoofList.status));

  const bobList = (await rest(restUrl, bob, "/todo_lists", {
    method: "POST",
    body: JSON.stringify({ tenant_id: acmeId, title: "Bob Sprint Tasks" }),
  })).body[0];
  assert.equal(bobList.created_by, "user:bob");

  // Updating created_by or tenant_id is rejected (implicitly & explicitly immutable)
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/todo_lists?id=eq.${bobList.id}`, { method: "PATCH", body: JSON.stringify({ created_by: "user:alice" }) })).status));
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/todo_lists?id=eq.${bobList.id}`, { method: "PATCH", body: JSON.stringify({ tenant_id: globexId }) })).status));

  // Alice (Acme Admin) inherits visibility; Carol (Acme Member) & Mallory (Globex) do NOT
  assert.equal((await rest(restUrl, alice, `/todo_lists?id=eq.${bobList.id}`)).body.length, 1);
  assert.equal((await rest(restUrl, carol, `/todo_lists?id=eq.${bobList.id}`)).body.length, 0);
  assert.equal((await rest(restUrl, mallory, `/todo_lists?id=eq.${bobList.id}`)).body.length, 0);

  // 4. Share by teammate email (viewer -> editor), built-in /rpc/can_batch, and action_only completion
  const shareByEmail = await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({
      action_key: "list.share",
      payload: { resource_id: acmeList.resource_id, email: "bob@acme.local", role_key: "list_viewer" },
    }),
  });
  assert.equal(shareByEmail.status, 200);

  // Generic /rpc/can_batch proves Bob has list.read=true, item.create=false, list.share=false
  const bobCaps = await rest(restUrl, bob, "/rpc/can_batch", {
    method: "POST",
    body: JSON.stringify({ permissions: ["list.read", "item.create", "list.share"], resource_ids: [acmeList.resource_id] }),
  });
  assert.equal(bobCaps.status, 200);
  const capLookup = Object.fromEntries(bobCaps.body.map((r) => [r.permission, r.allowed]));
  assert.deepEqual(capLookup, { "list.read": true, "item.create": false, "list.share": false });

  // Viewer cannot add items; upgrade to list_editor by email
  assert.ok([401, 403].includes((await rest(restUrl, bob, "/todo_items", { method: "POST", body: JSON.stringify({ list_id: acmeList.id, title: "Nope" }) })).status));
  assert.equal((await rest(restUrl, alice, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "list.share", payload: { resource_id: acmeList.resource_id, email: "bob@acme.local", role_key: "list_editor" } }),
  })).status, 200);

  const newItem = (await rest(restUrl, bob, "/todo_items", {
    method: "POST",
    body: JSON.stringify({ list_id: acmeList.id, title: "Test 0.4.0 ergonomics" }),
  })).body[0];
  assert.equal(newItem.created_by, "user:bob");

  // Direct PATCH on action_only column `completed` is rejected; item.complete succeeds
  assert.ok([401, 403].includes((await rest(restUrl, bob, `/todo_items?id=eq.${newItem.id}`, { method: "PATCH", body: JSON.stringify({ completed: true }) })).status));
  const completed = await rest(restUrl, bob, "/rpc/run_action", {
    method: "POST",
    body: JSON.stringify({ action_key: "item.complete", payload: { resource_id: newItem.resource_id } }),
  });
  assert.equal(completed.status, 200);
  assert.equal(completed.body.completed, true);
  assert.equal(completed.body.completed_by, "user:bob");

  // 5. Leaf-to-root cascade delete cleans up ambit.resources atomically
  assert.ok([200, 204].includes((await rest(restUrl, bob, `/todo_lists?id=eq.${bobList.id}`, { method: "DELETE" })).status));
  const rem = docker("exec", DB_CTR, "psql", "-U", "postgres", "-d", "ambit_todos", "-tAc",
    `SELECT count(*) FROM ambit.resources WHERE id = '${bobList.resource_id}'`);
  assert.equal(rem, "0");
});
