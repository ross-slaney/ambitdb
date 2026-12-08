/**
 * Local Dev OIDC Stub — in production use AmbitDB Cloud OIDC, SqlOS, Clerk, Auth0, or Entra ID.
 *
 * Implements OAuth 2.1 + PKCE (S256) with ephemeral RS256 keys:
 *   GET  /healthz
 *   GET  /.well-known/openid-configuration
 *   GET  /.well-known/jwks.json
 *   GET  /authorize   (Alice / Bob / Carol user picker)
 *   POST /authorize   (issues one-time authorization code -> 302 redirect_uri)
 *   POST /token       (verifies PKCE S256 code_verifier, mints RS256 JWT)
 */

import http from "node:http";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

const DEMO_USERS = {
  alice: { sub: "user:alice", name: "Alice", email: "alice@example.local" },
  bob: { sub: "user:bob", name: "Bob", email: "bob@example.local" },
  carol: { sub: "user:carol", name: "Carol", email: "carol@example.local" },
};

const BANNER =
  "Local Dev OIDC Stub — in production use AmbitDB Cloud OIDC, SqlOS, Clerk, Auth0, or Entra ID";

function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function base64UrlJson(obj) {
  return Buffer.from(JSON.stringify(obj)).toString("base64url");
}

function verifyPkceS256(verifier, expectedChallenge) {
  if (!verifier || !expectedChallenge) return false;
  const computed = crypto
    .createHash("sha256")
    .update(verifier, "utf8")
    .digest("base64url");
  const a = Buffer.from(computed, "utf8");
  const b = Buffer.from(expectedChallenge, "utf8");
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

async function readBody(req) {
  const chunks = [];
  let total = 0;
  for await (const chunk of req) {
    total += chunk.length;
    if (total > 64 * 1024) throw new Error("Request body too large");
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString("utf8");
}

function setCors(res) {
  res.setHeader("Access-Control-Allow-Origin", "*");
  res.setHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
  res.setHeader("Access-Control-Allow-Headers", "Content-Type, Authorization");
}

function sendJson(res, status, data) {
  setCors(res);
  res.writeHead(status, {
    "Content-Type": "application/json; charset=utf-8",
    "Cache-Control": "no-store",
  });
  res.end(JSON.stringify(data));
}

export function createDevOidcServer(options = {}) {
  const defaultAudience = options.defaultAudience || "ambitdb:db:local";
  let issuer = (options.issuer || "").replace(/\/+$/, "");

  const { publicKey, privateKey } = crypto.generateKeyPairSync("rsa", {
    modulusLength: 2048,
  });
  const kid = `dev-oidc-${crypto.randomBytes(6).toString("hex")}`;
  const pubJwk = {
    ...publicKey.export({ format: "jwk" }),
    alg: "RS256",
    use: "sig",
    kid,
  };
  const jwks = { keys: [pubJwk] };
  const jwksJson = JSON.stringify(jwks);

  if (options.jwksOutputPath) {
    fs.mkdirSync(path.dirname(options.jwksOutputPath), { recursive: true });
    const tmpPath = `${options.jwksOutputPath}.tmp`;
    fs.writeFileSync(tmpPath, jwksJson, "utf8");
    fs.renameSync(tmpPath, options.jwksOutputPath);
  }

  const authCodes = new Map();

  function signJwt(payload) {
    const header = { alg: "RS256", typ: "JWT", kid };
    const signingInput = `${base64UrlJson(header)}.${base64UrlJson(payload)}`;
    const sig = crypto
      .sign("RSA-SHA256", Buffer.from(signingInput), privateKey)
      .toString("base64url");
    return `${signingInput}.${sig}`;
  }

  function resolveIssuer(req) {
    if (issuer) return issuer;
    const host = req.headers.host || "localhost:8081";
    return `http://${host}`;
  }

  function isAllowedRedirectUri(uri) {
    try {
      const parsed = new URL(uri);
      return parsed.protocol === "http:" || parsed.protocol === "https:";
    } catch {
      return false;
    }
  }

  const server = http.createServer(async (req, res) => {
    try {
      if (req.method === "OPTIONS") {
        setCors(res);
        res.writeHead(204);
        res.end();
        return;
      }

      const url = new URL(req.url || "/", `http://${req.headers.host || "localhost"}`);
      const iss = resolveIssuer(req);

      if (req.method === "GET" && url.pathname === "/healthz") {
        sendJson(res, 200, { ok: true, stub: true });
        return;
      }

      if (req.method === "GET" && url.pathname === "/.well-known/openid-configuration") {
        sendJson(res, 200, {
          issuer: iss,
          authorization_endpoint: `${iss}/authorize`,
          token_endpoint: `${iss}/token`,
          jwks_uri: `${iss}/.well-known/jwks.json`,
          response_types_supported: ["code"],
          grant_types_supported: ["authorization_code"],
          code_challenge_methods_supported: ["S256"],
          id_token_signing_alg_values_supported: ["RS256"],
          subject_types_supported: ["public"],
          token_endpoint_auth_methods_supported: ["none"],
        });
        return;
      }

      if (req.method === "GET" && url.pathname === "/.well-known/jwks.json") {
        sendJson(res, 200, jwks);
        return;
      }

      if (req.method === "GET" && url.pathname === "/authorize") {
        const clientId = url.searchParams.get("client_id") || "";
        const redirectUri = url.searchParams.get("redirect_uri") || "";
        const responseType = url.searchParams.get("response_type") || "";
        const codeChallenge = url.searchParams.get("code_challenge") || "";
        const method = url.searchParams.get("code_challenge_method") || "";
        const state = url.searchParams.get("state") || "";
        const audience =
          url.searchParams.get("resource") ||
          url.searchParams.get("audience") ||
          defaultAudience;

        if (
          responseType !== "code" ||
          !clientId ||
          !isAllowedRedirectUri(redirectUri) ||
          !codeChallenge ||
          method !== "S256"
        ) {
          sendJson(res, 400, {
            error: "invalid_request",
            error_description:
              "Required: response_type=code, client_id, valid redirect_uri, code_challenge, code_challenge_method=S256",
          });
          return;
        }

        const hiddenFields = [
          ["client_id", clientId],
          ["redirect_uri", redirectUri],
          ["code_challenge", codeChallenge],
          ["state", state],
          ["audience", audience],
        ]
          .map(
            ([k, v]) =>
              `<input type="hidden" name="${escapeHtml(k)}" value="${escapeHtml(v)}" />`
          )
          .join("\n");

        const html = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Local Dev OIDC Sign-In</title>
  <style>
    body { font-family: -apple-system, BlinkMacSystemFont, "Inter", sans-serif; background: #f6f7fb; color: #151923; display: flex; align-items: center; justify-content: center; min-height: 100vh; margin: 0; padding: 20px; }
    .card { background: #fff; border: 1px solid #e2e6ef; border-radius: 14px; padding: 28px; max-width: 440px; width: 100%; box-shadow: 0 8px 30px rgba(15,23,42,.06); }
    .warn { background: #fffbeb; border: 1px solid #fde68a; color: #92400e; padding: 10px 12px; border-radius: 8px; font-size: 0.84rem; margin-bottom: 18px; }
    h1 { margin: 0 0 8px; font-size: 1.25rem; }
    p { margin: 0 0 18px; color: #616b7e; font-size: 0.9rem; }
    .users { display: grid; gap: 10px; }
    button { display: flex; justify-content: space-between; align-items: center; width: 100%; padding: 12px 14px; border: 1px solid #d5dbe8; border-radius: 9px; background: #fff; cursor: pointer; font: inherit; text-align: left; }
    button:hover { background: #eff6ff; border-color: #2563eb; }
    code { background: #f1f4f9; padding: 2px 6px; border-radius: 5px; font-size: 0.85em; }
  </style>
</head>
<body>
  <div class="card">
    <div class="warn"><strong>${escapeHtml(BANNER)}</strong></div>
    <h1>Choose a local demo user</h1>
    <p>Issues a real RS256 OIDC JWT with PKCE (S256) and <code>aud="${escapeHtml(audience)}"</code>.</p>
    <form method="POST" action="/authorize" class="users">
      ${hiddenFields}
      <button type="submit" name="user" value="alice"><strong>Alice</strong><code>user:alice</code></button>
      <button type="submit" name="user" value="bob"><strong>Bob</strong><code>user:bob</code></button>
      <button type="submit" name="user" value="carol"><strong>Carol</strong><code>user:carol</code></button>
    </form>
  </div>
</body>
</html>`;
        res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
        res.end(html);
        return;
      }

      if (req.method === "POST" && url.pathname === "/authorize") {
        const params = new URLSearchParams(await readBody(req));
        const userKey = params.get("user") || "";
        const user = DEMO_USERS[userKey];
        const clientId = params.get("client_id") || "";
        const redirectUri = params.get("redirect_uri") || "";
        const codeChallenge = params.get("code_challenge") || "";
        const state = params.get("state") || "";
        const audience = params.get("audience") || defaultAudience;

        if (!user || !clientId || !isAllowedRedirectUri(redirectUri) || !codeChallenge) {
          sendJson(res, 400, { error: "invalid_request" });
          return;
        }

        const code = crypto.randomBytes(32).toString("base64url");
        authCodes.set(code, {
          user,
          clientId,
          redirectUri,
          codeChallenge,
          audience,
          expiresAt: Date.now() + 5 * 60 * 1000,
        });

        const dest = new URL(redirectUri);
        dest.searchParams.set("code", code);
        if (state) dest.searchParams.set("state", state);

        res.writeHead(302, { Location: dest.toString() });
        res.end();
        return;
      }

      if (req.method === "POST" && url.pathname === "/token") {
        const params = new URLSearchParams(await readBody(req));
        const grantType = params.get("grant_type");
        const code = params.get("code") || "";
        const redirectUri = params.get("redirect_uri") || "";
        const clientId = params.get("client_id") || "";
        const codeVerifier = params.get("code_verifier") || "";

        if (grantType !== "authorization_code") {
          sendJson(res, 400, { error: "unsupported_grant_type" });
          return;
        }

        const entry = authCodes.get(code);
        authCodes.delete(code);

        if (
          !entry ||
          entry.expiresAt < Date.now() ||
          entry.clientId !== clientId ||
          entry.redirectUri !== redirectUri ||
          !verifyPkceS256(codeVerifier, entry.codeChallenge)
        ) {
          sendJson(res, 400, {
            error: "invalid_grant",
            error_description: "Invalid, expired, or PKCE-mismatched authorization code",
          });
          return;
        }

        const now = Math.floor(Date.now() / 1000);
        const claims = {
          iss,
          sub: entry.user.sub,
          aud: entry.audience,
          name: entry.user.name,
          email: entry.user.email,
          iat: now,
          exp: now + 3600,
        };
        const token = signJwt(claims);

        sendJson(res, 200, {
          access_token: token,
          id_token: token,
          token_type: "Bearer",
          expires_in: 3600,
        });
        return;
      }

      sendJson(res, 404, { error: "not_found" });
    } catch (err) {
      sendJson(res, 500, {
        error: "server_error",
        error_description: err instanceof Error ? err.message : "Unexpected error",
      });
    }
  });

  return {
    server,
    jwks,
    jwksJson,
    signJwt,
    setIssuer(nextIssuer) {
      issuer = nextIssuer.replace(/\/+$/, "");
    },
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const port = Number(process.env.PORT || "8081");
  const issuer = process.env.OIDC_ISSUER || `http://localhost:${port}`;
  const defaultAudience = process.env.OIDC_DEFAULT_AUDIENCE || "ambitdb:db:local";
  const jwksOutputPath = process.env.JWKS_OUTPUT_PATH || "";

  const { server } = createDevOidcServer({ issuer, defaultAudience, jwksOutputPath });
  server.listen(port, "0.0.0.0", () => {
    console.log(`[dev-oidc] ${BANNER}`);
    console.log(`[dev-oidc] Listening on http://0.0.0.0:${port} (issuer=${issuer}, aud=${defaultAudience})`);
    if (jwksOutputPath) {
      console.log(`[dev-oidc] Public JWKS written to ${jwksOutputPath}`);
    }
  });
}
