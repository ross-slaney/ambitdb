import { describe, it, before, after } from "node:test";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

import { createDevOidcServer } from "../dev-oidc/server.mjs";
import {
  buildAuthorizationRequest,
  discoverOidc,
  exchangeAuthorizationCode,
} from "../src/lib/oidc.ts";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const appRoot = path.resolve(__dirname, "..");

const AMBIT_IMAGE = process.env.AMBIT_IMAGE || "ambitdb:dev";
const POSTGREST_IMAGE = process.env.POSTGREST_IMAGE || "postgrest/postgrest:v12.2.8";
const AUDIENCE = "ambitdb:db:local";
const CLIENT_ID = "todo-react-e2e";
const REDIRECT_URI = "http://localhost:5173/callback";

const runSuffix = `${process.pid}_${crypto.randomBytes(3).toString("hex")}`;
const NET_NAME = `ambit_todo_e2e_net_${runSuffix}`;
const DB_CONTAINER = `ambit_todo_e2e_db_${runSuffix}`;
const PGRST_CONTAINER = `ambit_todo_e2e_rest_${runSuffix}`;

function docker(args, opts = {}) {
  return execFileSync("docker", args, {
    encoding: "utf8",
    stdio: ["pipe", "pipe", "pipe"],
    ...opts,
  }).trim();
}

function psql(sql, db = "ambit_todos") {
  return docker(
    ["exec", "-i", DB_CONTAINER, "psql", "-U", "postgres", "-d", db, "-v", "ON_ERROR_STOP=1", "-tAc", sql],
  );
}

function psqlFile(filePath, db = "ambit_todos") {
  const content = fs.readFileSync(filePath, "utf8");
  execFileSync(
    "docker",
    ["exec", "-i", DB_CONTAINER, "psql", "-U", "postgres", "-d", db, "-v", "ON_ERROR_STOP=1"],
    { input: content, encoding: "utf8", stdio: ["pipe", "pipe", "pipe"] }
  );
}

async function sleep(ms) {
  await new Promise((r) => setTimeout(r, ms));
}

async function pkceSignIn(oidcIssuer, userKey) {
  const config = {
    issuer: oidcIssuer,
    clientId: CLIENT_ID,
    redirectUri: REDIRECT_URI,
    audience: AUDIENCE,
  };
  const discovery = await discoverOidc(oidcIssuer);
  const { url, state, verifier } = await buildAuthorizationRequest(config, discovery);

  // 1. GET /authorize (verify HTML picker page renders cleanly)
  const getAuth = await fetch(url);
  assert.equal(getAuth.status, 200);
  const html = await getAuth.text();
  assert.match(html, /Local Dev OIDC Stub/);

  // 2. POST /authorize selecting user -> 302 redirect with ?code=...&state=...
  const authUrl = new URL(url);
  const form = new URLSearchParams({
    user: userKey,
    client_id: authUrl.searchParams.get("client_id") || "",
    redirect_uri: authUrl.searchParams.get("redirect_uri") || "",
    code_challenge: authUrl.searchParams.get("code_challenge") || "",
    state: authUrl.searchParams.get("state") || "",
    audience: authUrl.searchParams.get("resource") || AUDIENCE,
  });

  const postAuth = await fetch(discovery.authorization_endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: form.toString(),
    redirect: "manual",
  });
  assert.equal(postAuth.status, 302);
  const location = postAuth.headers.get("location");
  assert.ok(location, "Expected Location header on /authorize redirect");

  const callbackUrl = new URL(location);
  assert.equal(callbackUrl.searchParams.get("state"), state);
  const code = callbackUrl.searchParams.get("code");
  assert.ok(code, "Expected authorization code in callback URL");

  // 3. Exchange code + PKCE verifier via exact src/lib/oidc.ts function
  const session = await exchangeAuthorizationCode(config, discovery, code, verifier);
  assert.ok(session.accessToken);
  return { session, discovery, code, verifier, config };
}

describe("todo-react stock PostgREST + standard OIDC PKCE E2E & attacker suite", () => {
  let oidc;
  let oidcIssuer;
  let restUrl;
  let aliceToken;
  let bobToken;
  let carolToken;

  before(async () => {
    // 1. Start in-process dev-oidc stub with ephemeral 2048-bit RS256 keypair
    oidc = createDevOidcServer({ defaultAudience: AUDIENCE });
    await new Promise((resolve) => oidc.server.listen(0, "127.0.0.1", resolve));
    const addr = oidc.server.address();
    oidcIssuer = `http://127.0.0.1:${addr.port}`;
    oidc.setIssuer(oidcIssuer);

    // 2. Start isolated Docker network & AmbitDB container
    docker(["network", "create", NET_NAME]);
    docker([
      "run",
      "-d",
      "--name",
      DB_CONTAINER,
      "--network",
      NET_NAME,
      "-e",
      "POSTGRES_DB=ambit_todos",
      "-e",
      "POSTGRES_PASSWORD=postgres",
      "-e",
      "POSTGRES_HOST_AUTH_METHOD=trust",
      AMBIT_IMAGE,
    ]);

    // Wait for ambit_template & ambit_todos
    let dbReady = false;
    for (let i = 0; i < 60; i += 1) {
      try {
        const res = psql(
          "SELECT 1 FROM pg_database WHERE datname='ambit_template' AND datistemplate",
          "postgres"
        );
        if (res === "1") {
          dbReady = true;
          break;
        }
      } catch {
        // still starting
      }
      await sleep(500);
    }
    assert.ok(dbReady, "AmbitDB container did not become ready in time");

    // 3. Apply schema.sql & seed_local.sql twice each to verify idempotency
    const schemaPath = path.join(appRoot, "schema.sql");
    const seedPath = path.join(appRoot, "seed_local.sql");
    psqlFile(schemaPath);
    psqlFile(schemaPath);
    psqlFile(seedPath);
    psqlFile(seedPath);

    // 4. Start stock unmodified PostgREST (postgrest/postgrest:v12.2.8)
    docker([
      "run",
      "-d",
      "--name",
      PGRST_CONTAINER,
      "--network",
      NET_NAME,
      "-p",
      "0:3000",
      "-e",
      `PGRST_DB_URI=postgres://postgrest_api:pgrst-local-dev@${DB_CONTAINER}:5432/ambit_todos`,
      "-e",
      "PGRST_DB_SCHEMAS=public,app",
      "-e",
      "PGRST_DB_ANON_ROLE=postgrest_api",
      "-e",
      "PGRST_DB_PRE_REQUEST=ambit.postgrest_pre_request",
      "-e",
      "PGRST_DB_CHANNEL_ENABLED=false",
      "-e",
      `PGRST_JWT_SECRET=${oidc.jwksJson}`,
      "-e",
      `PGRST_JWT_AUD=${AUDIENCE}`,
      POSTGREST_IMAGE,
    ]);

    const portLine = docker(["port", PGRST_CONTAINER, "3000/tcp"]).split("\n")[0];
    const port = portLine.split(":").pop();
    restUrl = `http://127.0.0.1:${port}`;

    let restReady = false;
    for (let i = 0; i < 60; i += 1) {
      try {
        const res = await fetch(`${restUrl}/todo_lists`);
        if (res.status !== 503) {
          restReady = true;
          break;
        }
      } catch {
        // still starting
      }
      await sleep(500);
    }
    assert.ok(restReady, "PostgREST container did not become ready in time");
  });

  after(async () => {
    if (oidc?.server) {
      await new Promise((resolve) => oidc.server.close(resolve));
    }
    try {
      docker(["rm", "-f", PGRST_CONTAINER, DB_CONTAINER]);
    } catch {
      // ignore cleanup errors
    }
    try {
      docker(["network", "rm", NET_NAME]);
    } catch {
      // ignore cleanup errors
    }
  });

  async function api(method, reqPath, token, body, extraHeaders = {}) {
    const headers = { Accept: "application/json", ...extraHeaders };
    if (token) headers.Authorization = `Bearer ${token}`;
    if (body !== undefined) headers["Content-Type"] = "application/json";

    const res = await fetch(`${restUrl}${reqPath}`, {
      method,
      headers,
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });
    const text = await res.text();
    let json = null;
    if (text) {
      try {
        json = JSON.parse(text);
      } catch {
        json = text;
      }
    }
    return { status: res.status, json, headers: res.headers };
  }

  function assertDenied42501(res, context) {
    assert.ok(
      res.status === 401 || res.status === 403,
      `${context}: expected HTTP 401/403, got ${res.status} body=${JSON.stringify(res.json)}`
    );
    assert.equal(
      res.json?.code,
      "42501",
      `${context}: expected PG SQLSTATE 42501, got ${JSON.stringify(res.json)}`
    );
  }

  it("completes standard OAuth 2.1 + PKCE S256 sign-in via src/lib/oidc.ts and rejects bad verifier / code replay", async () => {
    const alice = await pkceSignIn(oidcIssuer, "alice");
    assert.equal(alice.session.sub, "user:alice");
    assert.equal(alice.session.name, "Alice");
    assert.equal(alice.session.aud, AUDIENCE);
    aliceToken = alice.session.accessToken;

    const bob = await pkceSignIn(oidcIssuer, "bob");
    assert.equal(bob.session.sub, "user:bob");
    bobToken = bob.session.accessToken;

    const carol = await pkceSignIn(oidcIssuer, "carol");
    assert.equal(carol.session.sub, "user:carol");
    carolToken = carol.session.accessToken;

    // Replay of already-consumed authorization code must fail
    await assert.rejects(
      () =>
        exchangeAuthorizationCode(
          alice.config,
          alice.discovery,
          alice.code,
          alice.verifier
        ),
      /OIDC token exchange failed/
    );

    // Wrong PKCE code_verifier must fail
    const { url, verifier: _unused } = await buildAuthorizationRequest(
      alice.config,
      alice.discovery
    );
    const authUrl = new URL(url);
    const postAuth = await fetch(alice.discovery.authorization_endpoint, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: new URLSearchParams({
        user: "alice",
        client_id: CLIENT_ID,
        redirect_uri: REDIRECT_URI,
        code_challenge: authUrl.searchParams.get("code_challenge") || "",
        state: authUrl.searchParams.get("state") || "",
        audience: AUDIENCE,
      }).toString(),
      redirect: "manual",
    });
    const badCode = new URL(postAuth.headers.get("location")).searchParams.get("code");
    await assert.rejects(
      () =>
        exchangeAuthorizationCode(
          alice.config,
          alice.discovery,
          badCode,
          "wrong-pkce-verifier"
        ),
      /OIDC token exchange failed/
    );
  });

  it("supports browser CORS preflight on stock PostgREST", async () => {
    const res = await fetch(`${restUrl}/todo_lists`, {
      method: "OPTIONS",
      headers: {
        Origin: "http://localhost:5173",
        "Access-Control-Request-Method": "POST",
        "Access-Control-Request-Headers": "authorization,content-type,prefer",
      },
    });
    assert.ok(res.status === 200 || res.status === 204, `Expected 200/204 on OPTIONS, got ${res.status}`);
    assert.ok(res.headers.get("access-control-allow-origin"), "Expected CORS Allow-Origin header");
  });

  it("fails closed on anonymous requests (zero rows) and rejects wrong-audience JWTs (401)", async () => {
    const anonLists = await api("GET", "/todo_lists", null);
    assert.ok(
      anonLists.status === 401 || anonLists.status === 403,
      `Expected 401/403 on anonymous GET /todo_lists, got ${anonLists.status}`
    );
    assert.equal(anonLists.json?.code, "42501");

    const anonCaps = await api("POST", "/rpc/list_capabilities", null, {
      resource_ids: [],
    });
    assert.ok(
      anonCaps.status === 401 || anonCaps.status === 403,
      `Expected 401/403 on anonymous POST /rpc/list_capabilities, got ${anonCaps.status}`
    );
    assert.equal(anonCaps.json?.code, "42501");

    const now = Math.floor(Date.now() / 1000);
    const wrongAudJwt = oidc.signJwt({
      iss: oidcIssuer,
      sub: "user:alice",
      aud: "ambitdb:db:other",
      iat: now,
      exp: now + 3600,
    });
    const wrongAudRes = await api("GET", "/todo_lists", wrongAudJwt);
    assert.equal(wrongAudRes.status, 401);
  });

  it("executes Alice's full CRUD, complete/reopen, share/upgrade/revoke, and cascade delete journey", async () => {
    // Alice sees her seeded list and NOT Carol's private list
    const initialLists = await api("GET", "/todo_lists?order=id.asc", aliceToken);
    assert.equal(initialLists.status, 200);
    assert.equal(initialLists.json.length, 1);
    assert.equal(initialLists.json[0].resource_id, "todo_list:alice_starter");

    // Capabilities RPC returns Alice's owner caps and hides Carol's private list (no oracle)
    const caps = await api("POST", "/rpc/list_capabilities", aliceToken, {
      resource_ids: ["todo_list:alice_starter", "todo_list:carol_private"],
    });
    assert.equal(caps.status, 200);
    assert.equal(caps.json.length, 1);
    assert.deepEqual(caps.json[0], {
      resource_id: "todo_list:alice_starter",
      can_share: true,
      can_delete: true,
      can_update_list: true,
      can_add_items: true,
      can_edit_items: true,
    });

    // Alice creates a new list
    const createList = await api(
      "POST",
      "/todo_lists",
      aliceToken,
      { title: "Release Plan" },
      { Prefer: "return=representation" }
    );
    assert.equal(createList.status, 201);
    const list = createList.json[0];
    assert.ok(list.id);
    assert.match(list.resource_id, /^todo_list:/);
    assert.equal(list.created_by, "user:alice");

    // Alice adds an item
    const createItem = await api(
      "POST",
      "/todo_items",
      aliceToken,
      {
        list_id: list.id,
        list_resource_id: list.resource_id,
        title: "Ship stock PostgREST",
      },
      { Prefer: "return=representation" }
    );
    assert.equal(createItem.status, 201);
    const item = createItem.json[0];
    assert.match(item.resource_id, /^todo_item:/);
    assert.equal(item.completed, false);
    assert.equal(item.created_by, "user:alice");

    // Alice renames item via PATCH
    const renameItem = await api(
      "PATCH",
      `/todo_items?id=eq.${item.id}`,
      aliceToken,
      { title: "Ship stock PostgREST + OIDC PKCE" },
      { Prefer: "return=representation" }
    );
    assert.equal(renameItem.status, 200);
    assert.equal(renameItem.json[0].title, "Ship stock PostgREST + OIDC PKCE");

    // Alice completes item via /rpc/run_action
    const complete = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "item.complete",
      payload: { resource_id: item.resource_id },
    });
    assert.equal(complete.status, 200);
    assert.equal(complete.json.completed, true);
    assert.equal(complete.json.completed_by, "user:alice");

    // Alice reopens item via /rpc/run_action
    const reopen = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "item.reopen",
      payload: { resource_id: item.resource_id },
    });
    assert.equal(reopen.status, 200);
    assert.equal(reopen.json.completed, false);

    // Alice shares list with Bob as list_viewer
    const shareViewer = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.share",
      payload: {
        resource_id: list.resource_id,
        principal_id: "user:bob",
        role_key: "list_viewer",
      },
    });
    assert.equal(shareViewer.status, 200);

    // Bob sees ONLY the shared list, with viewer capabilities
    const bobLists = await api("GET", "/todo_lists?order=id.asc", bobToken);
    assert.equal(bobLists.status, 200);
    assert.equal(bobLists.json.length, 1);
    assert.equal(bobLists.json[0].id, list.id);

    const bobCapsViewer = await api("POST", "/rpc/list_capabilities", bobToken, {
      resource_ids: [list.resource_id],
    });
    assert.equal(bobCapsViewer.status, 200);
    assert.equal(bobCapsViewer.json[0].can_share, false);
    assert.equal(bobCapsViewer.json[0].can_delete, false);
    assert.equal(bobCapsViewer.json[0].can_add_items, false);

    // Bob as list_viewer cannot add, rename, or complete items
    const bobViewerAdd = await api("POST", "/todo_items", bobToken, {
      list_id: list.id,
      list_resource_id: list.resource_id,
      title: "Unauthorized viewer item",
    });
    assertDenied42501(bobViewerAdd, "Bob viewer POST /todo_items");

    const bobViewerComplete = await api("POST", "/rpc/run_action", bobToken, {
      action_key: "item.complete",
      payload: { resource_id: item.resource_id },
    });
    assertDenied42501(bobViewerComplete, "Bob viewer item.complete");

    // Alice upgrades Bob to list_editor
    const shareEditor = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.share",
      payload: {
        resource_id: list.resource_id,
        principal_id: "user:bob",
        role_key: "list_editor",
      },
    });
    assert.equal(shareEditor.status, 200);

    // Bob as list_editor can now add and complete items
    const bobEditorAdd = await api(
      "POST",
      "/todo_items",
      bobToken,
      {
        list_id: list.id,
        list_resource_id: list.resource_id,
        title: "Bob editor item",
      },
      { Prefer: "return=representation" }
    );
    assert.equal(bobEditorAdd.status, 201);
    const bobItem = bobEditorAdd.json[0];
    assert.equal(bobItem.created_by, "user:bob");

    const bobEditorComplete = await api("POST", "/rpc/run_action", bobToken, {
      action_key: "item.complete",
      payload: { resource_id: bobItem.resource_id },
    });
    assert.equal(bobEditorComplete.status, 200);
    assert.equal(bobEditorComplete.json.completed_by, "user:bob");

    // list.members returns grants
    const members = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.members",
      payload: { resource_id: list.resource_id },
    });
    assert.equal(members.status, 200);
    assert.ok(
      members.json.some(
        (g) => g.subject_id === "user:bob" && g.role_id === "list_editor"
      )
    );

    // Alice revokes Bob via list.unshare -> Bob immediately sees 0 lists
    const unshareBob = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.unshare",
      payload: {
        resource_id: list.resource_id,
        principal_id: "user:bob",
      },
    });
    assert.equal(unshareBob.status, 200);
    const bobAfterUnshare = await api("GET", "/todo_lists", bobToken);
    assert.equal(bobAfterUnshare.status, 200);
    assert.equal(bobAfterUnshare.json.length, 0);

    // Alice deletes the list -> cascades todo_items AND cleans up ambit.resources atomically
    const del = await api("DELETE", `/todo_lists?id=eq.${list.id}`, aliceToken);
    assert.ok(del.status === 204 || del.status === 200);

    const leftover = psql(
      `SELECT count(*) FROM ambit.resources WHERE id IN ('${list.resource_id}', '${item.resource_id}', '${bobItem.resource_id}')`
    );
    assert.equal(leftover, "0", "Expected 0 leftover ambit.resources after list DELETE cascade");
  });

  it("blocks all adversarial attacker attempts (cross-tenant, created_by forgery, action_only bypass, role escalation, missing resource_id)", async () => {
    // Get Alice's private starter list ID & item ID via Alice
    const aliceLists = await api("GET", "/todo_lists?order=id.asc", aliceToken);
    const alicePrivateList = aliceLists.json.find(
      (l) => l.resource_id === "todo_list:alice_starter"
    );
    assert.ok(alicePrivateList);

    // 1. Bob reading Alice's private lists -> 0 rows
    const bobReadAll = await api("GET", "/todo_lists", bobToken);
    assert.equal(bobReadAll.status, 200);
    assert.equal(bobReadAll.json.length, 0);

    const bobReadTarget = await api(
      "GET",
      `/todo_lists?id=eq.${alicePrivateList.id}`,
      bobToken
    );
    assert.equal(bobReadTarget.status, 200);
    assert.equal(bobReadTarget.json.length, 0);

    // 2. Bob PATCH / DELETE Alice's private list -> 0 rows affected, unchanged
    const bobPatchPrivate = await api(
      "PATCH",
      `/todo_lists?id=eq.${alicePrivateList.id}`,
      bobToken,
      { title: "Hacked by Bob" },
      { Prefer: "return=representation" }
    );
    assert.equal(bobPatchPrivate.status, 200);
    assert.equal(bobPatchPrivate.json.length, 0);

    const bobDeletePrivate = await api(
      "DELETE",
      `/todo_lists?id=eq.${alicePrivateList.id}`,
      bobToken,
      undefined,
      { Prefer: "return=representation" }
    );
    assert.equal(bobDeletePrivate.status, 200);
    assert.equal(bobDeletePrivate.json.length, 0);

    const verifyAliceList = await api(
      "GET",
      `/todo_lists?id=eq.${alicePrivateList.id}`,
      aliceToken
    );
    assert.equal(verifyAliceList.json.length, 1);
    assert.equal(verifyAliceList.json[0].title, "Launch Checklist");

    // 3. Bob forging created_by = 'user:alice' on POST /todo_lists -> 42501
    const forgeListCreator = await api("POST", "/todo_lists", bobToken, {
      title: "Spoofed List",
      created_by: "user:alice",
    });
    assertDenied42501(forgeListCreator, "Bob forged created_by on POST /todo_lists");

    // Create a legitimate list owned by Bob for item-level attack tests
    const bobOwnListRes = await api(
      "POST",
      "/todo_lists",
      bobToken,
      { title: "Bob Sandbox" },
      { Prefer: "return=representation" }
    );
    assert.equal(bobOwnListRes.status, 201);
    const bobOwnList = bobOwnListRes.json[0];

    // 4. Bob forging created_by = 'user:alice' on POST /todo_items -> 42501
    const forgeItemCreator = await api("POST", "/todo_items", bobToken, {
      list_id: bobOwnList.id,
      list_resource_id: bobOwnList.resource_id,
      title: "Spoofed Item",
      created_by: "user:alice",
    });
    assertDenied42501(forgeItemCreator, "Bob forged created_by on POST /todo_items");

    // 5. Bob direct POST /todo_items with completed = true (action_only bypass on INSERT) -> 42501
    const postCompleted = await api("POST", "/todo_items", bobToken, {
      list_id: bobOwnList.id,
      list_resource_id: bobOwnList.resource_id,
      title: "Pre-completed hack",
      completed: true,
    });
    assertDenied42501(postCompleted, "Bob direct POST /todo_items completed=true");

    // Insert legitimate item so Bob can try direct PATCH on action_only column
    const bobItemRes = await api(
      "POST",
      "/todo_items",
      bobToken,
      {
        list_id: bobOwnList.id,
        list_resource_id: bobOwnList.resource_id,
        title: "Normal Item",
      },
      { Prefer: "return=representation" }
    );
    assert.equal(bobItemRes.status, 201);
    const bobItem = bobItemRes.json[0];

    // 6. Bob direct PATCH /todo_items with completed = true -> 42501
    const patchCompleted = await api(
      "PATCH",
      `/todo_items?id=eq.${bobItem.id}`,
      bobToken,
      { completed: true }
    );
    assertDenied42501(patchCompleted, "Bob direct PATCH /todo_items completed=true");

    // 7. Bob calling list.share as list_editor -> 42501
    const sharedForAttack = await api(
      "POST",
      "/todo_lists",
      aliceToken,
      { title: "Editor Escalation Target" },
      { Prefer: "return=representation" }
    );
    assert.equal(sharedForAttack.status, 201);
    const targetList = sharedForAttack.json[0];

    const grantEditor = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.share",
      payload: {
        resource_id: targetList.resource_id,
        principal_id: "user:bob",
        role_key: "list_editor",
      },
    });
    assert.equal(grantEditor.status, 200);

    const bobTryShare = await api("POST", "/rpc/run_action", bobToken, {
      action_key: "list.share",
      payload: {
        resource_id: targetList.resource_id,
        principal_id: "user:carol",
        role_key: "list_viewer",
      },
    });
    assertDenied42501(bobTryShare, "Bob editor calling list.share");

    // 8. Escalating via list.share with role_key = 'list_owner' -> 42501
    const escalateOwner = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.share",
      payload: {
        resource_id: targetList.resource_id,
        principal_id: "user:bob",
        role_key: "list_owner",
      },
    });
    assertDenied42501(escalateOwner, "Escalating list.share to list_owner");

    // 9. Calling run_action without resource_id -> 42501
    const missingResourceComplete = await api("POST", "/rpc/run_action", bobToken, {
      action_key: "item.complete",
      payload: {},
    });
    assertDenied42501(missingResourceComplete, "item.complete without resource_id");

    const missingResourceShare = await api("POST", "/rpc/run_action", aliceToken, {
      action_key: "list.share",
      payload: { principal_id: "user:bob", role_key: "list_viewer" },
    });
    assertDenied42501(missingResourceShare, "list.share without resource_id");

    // Carol confirms she still sees only her own private list (never leaked!)
    const carolLists = await api("GET", "/todo_lists", carolToken);
    assert.equal(carolLists.status, 200);
    assert.equal(carolLists.json.length, 1);
    assert.equal(carolLists.json[0].resource_id, "todo_list:carol_private");
  });
});
