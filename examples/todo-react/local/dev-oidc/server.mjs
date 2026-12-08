// Local Dev OIDC Stub (OAuth 2.1 + PKCE S256 + standard OIDC id_token + /userinfo).
// Works out of the box with oidc-client-ts. In production, point VITE_OIDC_ISSUER at AmbitDB Cloud OIDC.
import http from "node:http";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

const USERS = {
  alice:   { sub: "user:alice",   name: "Alice Chen (Acme Admin)",      email: "alice@acme.local" },
  bob:     { sub: "user:bob",     name: "Bob Ortiz (Acme Member)",      email: "bob@acme.local" },
  carol:   { sub: "user:carol",   name: "Carol Patel (Acme Member)",    email: "carol@acme.local" },
  mallory: { sub: "user:mallory", name: "Mallory Vance (Globex Admin)", email: "mallory@globex.local" },
};

const b64u = (obj) => Buffer.from(JSON.stringify(obj)).toString("base64url");
const esc = (s) =>
  String(s ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");

function cors(res) {
  res.setHeader("Access-Control-Allow-Origin", "*");
  res.setHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
  res.setHeader("Access-Control-Allow-Headers", "Content-Type, Authorization, Accept");
}

function json(res, status, data) {
  cors(res);
  res.writeHead(status, { "Content-Type": "application/json", "Cache-Control": "no-store" });
  res.end(JSON.stringify(data));
}

export function createDevOidcServer(options = {}) {
  const defaultAud = options.defaultAudience || "ambitdb:db:local";
  let fixedIssuer = (options.issuer || "").replace(/\/+$/, "");

  const { publicKey, privateKey } = crypto.generateKeyPairSync("rsa", { modulusLength: 2048 });
  const kid = `dev-${crypto.randomBytes(4).toString("hex")}`;
  const jwks = { keys: [{ ...publicKey.export({ format: "jwk" }), alg: "RS256", use: "sig", kid }] };

  if (options.jwksOutputPath) {
    fs.mkdirSync(path.dirname(options.jwksOutputPath), { recursive: true });
    fs.writeFileSync(`${options.jwksOutputPath}.tmp`, JSON.stringify(jwks), "utf8");
    fs.renameSync(`${options.jwksOutputPath}.tmp`, options.jwksOutputPath);
  }

  const codes = new Map();
  const sign = (payload) => {
    const input = `${b64u({ alg: "RS256", typ: "JWT", kid })}.${b64u(payload)}`;
    return `${input}.${crypto.sign("RSA-SHA256", Buffer.from(input), privateKey).toString("base64url")}`;
  };

  const server = http.createServer(async (req, res) => {
    if (req.method === "OPTIONS") { cors(res); res.writeHead(204); res.end(); return; }
    const url = new URL(req.url || "/", `http://${req.headers.host || "localhost"}`);
    const iss = fixedIssuer || `http://${req.headers.host || "localhost:8081"}`;

    if (req.method === "GET" && url.pathname === "/healthz") return json(res, 200, { ok: true });
    if (req.method === "GET" && url.pathname === "/.well-known/jwks.json") return json(res, 200, jwks);
    if (req.method === "GET" && url.pathname === "/.well-known/openid-configuration") {
      return json(res, 200, {
        issuer: iss,
        authorization_endpoint: `${iss}/authorize`,
        token_endpoint: `${iss}/token`,
        userinfo_endpoint: `${iss}/userinfo`,
        jwks_uri: `${iss}/.well-known/jwks.json`,
        response_types_supported: ["code"],
        grant_types_supported: ["authorization_code"],
        code_challenge_methods_supported: ["S256"],
        id_token_signing_alg_values_supported: ["RS256"],
        subject_types_supported: ["public"],
      });
    }

    if (req.method === "GET" && url.pathname === "/userinfo") {
      const auth = req.headers.authorization || "";
      const tok = auth.startsWith("Bearer ") ? auth.slice(7) : "";
      try {
        const claims = JSON.parse(Buffer.from(tok.split(".")[1], "base64url").toString("utf8"));
        return json(res, 200, { sub: claims.sub, name: claims.name, email: claims.email });
      } catch {
        return json(res, 401, { error: "invalid_token" });
      }
    }

    if (req.method === "GET" && url.pathname === "/authorize") {
      const p = Object.fromEntries(url.searchParams.entries());
      const buttons = Object.entries(USERS)
        .map(
          ([k, u]) =>
            `<button name="user" value="${k}" style="padding:10px 14px;border-radius:8px;border:1px solid #cbd5e1;background:#fff;cursor:pointer;text-align:left"><strong>${esc(u.name)}</strong><br><small style="color:#64748b">${esc(u.email)} · ${esc(u.sub)}</small></button>`
        )
        .join("");
      res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
      res.end(
        `<!doctype html><body style="font-family:system-ui;display:grid;place-items:center;min-height:100vh;background:#f8fafc"><form method="POST" action="/authorize" style="background:#fff;padding:24px;border-radius:12px;border:1px solid #e2e8f0;max-width:440px;width:100%;display:grid;gap:10px"><h2 style="margin:0">Local Dev OIDC Stub</h2><p style="margin:0;color:#64748b;font-size:14px">Pick an organization user to mint a real RS256 OAuth 2.1 + PKCE token:</p>${["client_id", "redirect_uri", "state", "nonce", "code_challenge", "audience"]
          .map((k) => `<input type="hidden" name="${k}" value="${esc(p[k] || "")}"/>`)
          .join("")}${buttons}</form></body>`
      );
      return;
    }

    if (req.method === "POST" && url.pathname === "/authorize") {
      const chunks = [];
      for await (const c of req) chunks.push(c);
      const form = new URLSearchParams(Buffer.concat(chunks).toString("utf8"));
      const user = USERS[form.get("user") || ""];
      const redirectUri = form.get("redirect_uri") || "";
      if (!user || !redirectUri) return json(res, 400, { error: "invalid_request" });
      const code = crypto.randomBytes(18).toString("base64url");
      codes.set(code, {
        user,
        clientId: form.get("client_id") || "todo-local",
        redirectUri,
        challenge: form.get("code_challenge") || "",
        nonce: form.get("nonce") || undefined,
        aud: form.get("audience") || defaultAud,
        exp: Date.now() + 120_000,
      });
      const cb = new URL(redirectUri);
      cb.searchParams.set("code", code);
      if (form.get("state")) cb.searchParams.set("state", form.get("state"));
      res.writeHead(302, { Location: cb.toString() });
      res.end();
      return;
    }

    if (req.method === "POST" && url.pathname === "/token") {
      const chunks = [];
      for await (const c of req) chunks.push(c);
      const form = new URLSearchParams(Buffer.concat(chunks).toString("utf8"));
      const entry = codes.get(form.get("code") || "");
      codes.delete(form.get("code") || "");
      const computed = crypto.createHash("sha256").update(form.get("code_verifier") || "").digest("base64url");
      if (!entry || entry.exp < Date.now() || computed !== entry.challenge || entry.redirectUri !== form.get("redirect_uri")) {
        return json(res, 400, { error: "invalid_grant" });
      }
      const now = Math.floor(Date.now() / 1000);
      const accessToken = sign({ iss, sub: entry.user.sub, aud: entry.aud, name: entry.user.name, email: entry.user.email, iat: now, exp: now + 3600 });
      const idToken = sign({
        iss,
        sub: entry.user.sub,
        aud: entry.clientId,
        name: entry.user.name,
        email: entry.user.email,
        ...(entry.nonce ? { nonce: entry.nonce } : {}),
        iat: now,
        exp: now + 3600,
      });
      return json(res, 200, { access_token: accessToken, id_token: idToken, token_type: "Bearer", expires_in: 3600 });
    }

    json(res, 404, { error: "not_found" });
  });

  return {
    server,
    jwks,
    setIssuer(v) { fixedIssuer = v.replace(/\/+$/, ""); },
    listen(port = 0, host = "0.0.0.0") {
      return new Promise((resolve) => server.listen(port, host, () => resolve(server.address())));
    },
    close() { return new Promise((resolve) => server.close(resolve)); },
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const srv = createDevOidcServer({
    issuer: process.env.OIDC_ISSUER || "",
    defaultAudience: process.env.OIDC_DEFAULT_AUDIENCE || "ambitdb:db:local",
    jwksOutputPath: process.env.JWKS_OUTPUT_PATH || "",
  });
  await srv.listen(Number(process.env.PORT || 8081));
  console.log(`dev-oidc listening on :${process.env.PORT || 8081}`);
}
