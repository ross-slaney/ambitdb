/**
 * Minimal standard OAuth 2.1 + PKCE (S256) browser client.
 * Uses only Web Crypto API, fetch(), and sessionStorage — zero external dependencies.
 * Works with AmbitDB Cloud OIDC / SqlOS, Clerk, Auth0, Entra ID, Keycloak, and local dev-oidc.
 */

export interface OidcConfig {
  issuer: string;
  clientId: string;
  redirectUri: string;
  audience?: string;
  scope?: string;
}

export interface OidcDiscovery {
  issuer: string;
  authorization_endpoint: string;
  token_endpoint: string;
  jwks_uri?: string;
}

export interface OidcSession {
  accessToken: string;
  idToken?: string;
  sub: string;
  name?: string;
  email?: string;
  aud?: string;
  expiresAt: number;
}

const SESSION_KEY = "ambit_todo_oidc_session";
const PENDING_KEY = "ambit_todo_oidc_pending";

export function base64UrlEncode(bytes: Uint8Array): string {
  let binary = "";
  for (let i = 0; i < bytes.length; i += 1) {
    binary += String.fromCharCode(bytes[i]);
  }
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/g, "");
}

export function generateRandomString(byteLength = 32): string {
  const bytes = new Uint8Array(byteLength);
  crypto.getRandomValues(bytes);
  return base64UrlEncode(bytes);
}

export async function computeS256Challenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest(
    "SHA-256",
    new TextEncoder().encode(verifier)
  );
  return base64UrlEncode(new Uint8Array(digest));
}

export function decodeJwtPayload(jwt: string): Record<string, unknown> {
  const parts = jwt.split(".");
  if (parts.length < 2) return {};
  const b64 = parts[1].replace(/-/g, "+").replace(/_/g, "/");
  const padded = b64.padEnd(b64.length + ((4 - (b64.length % 4)) % 4), "=");
  const binary = atob(padded);
  const bytes = Uint8Array.from(binary, (c) => c.charCodeAt(0));
  return JSON.parse(new TextDecoder().decode(bytes)) as Record<string, unknown>;
}

export async function discoverOidc(
  issuer: string,
  fetchImpl: typeof fetch = fetch
): Promise<OidcDiscovery> {
  const base = issuer.replace(/\/+$/, "");
  const res = await fetchImpl(`${base}/.well-known/openid-configuration`, {
    headers: { Accept: "application/json" },
  });
  if (!res.ok) {
    throw new Error(`OIDC discovery failed (HTTP ${res.status})`);
  }
  const doc = (await res.json()) as OidcDiscovery;
  if (!doc.authorization_endpoint || !doc.token_endpoint) {
    throw new Error("OIDC discovery response missing authorization_endpoint or token_endpoint");
  }
  return doc;
}

export async function buildAuthorizationRequest(
  config: OidcConfig,
  discovery: OidcDiscovery
): Promise<{ url: string; state: string; verifier: string }> {
  const verifier = generateRandomString(32);
  const state = generateRandomString(24);
  const challenge = await computeS256Challenge(verifier);

  const authUrl = new URL(discovery.authorization_endpoint);
  authUrl.searchParams.set("response_type", "code");
  authUrl.searchParams.set("client_id", config.clientId);
  authUrl.searchParams.set("redirect_uri", config.redirectUri);
  authUrl.searchParams.set("scope", config.scope ?? "openid profile email");
  authUrl.searchParams.set("code_challenge", challenge);
  authUrl.searchParams.set("code_challenge_method", "S256");
  authUrl.searchParams.set("state", state);
  if (config.audience) {
    authUrl.searchParams.set("resource", config.audience);
  }

  return { url: authUrl.toString(), state, verifier };
}

export async function exchangeAuthorizationCode(
  config: OidcConfig,
  discovery: OidcDiscovery,
  code: string,
  verifier: string,
  fetchImpl: typeof fetch = fetch
): Promise<OidcSession> {
  const body = new URLSearchParams({
    grant_type: "authorization_code",
    code,
    redirect_uri: config.redirectUri,
    client_id: config.clientId,
    code_verifier: verifier,
  });

  const res = await fetchImpl(discovery.token_endpoint, {
    method: "POST",
    headers: {
      "Content-Type": "application/x-www-form-urlencoded",
      Accept: "application/json",
    },
    body: body.toString(),
  });

  const data = (await res.json().catch(() => ({}))) as Record<string, unknown>;
  if (!res.ok || typeof data.access_token !== "string") {
    const desc =
      (typeof data.error_description === "string" && data.error_description) ||
      (typeof data.error === "string" && data.error) ||
      `HTTP ${res.status}`;
    throw new Error(`OIDC token exchange failed: ${desc}`);
  }

  const accessToken = data.access_token;
  const idToken = typeof data.id_token === "string" ? data.id_token : undefined;
  const accessClaims = decodeJwtPayload(accessToken);
  const idClaims = idToken ? decodeJwtPayload(idToken) : {};

  const sub =
    (typeof accessClaims.sub === "string" && accessClaims.sub) ||
    (typeof idClaims.sub === "string" && idClaims.sub) ||
    "";
  const name =
    (typeof accessClaims.name === "string" && accessClaims.name) ||
    (typeof idClaims.name === "string" && idClaims.name) ||
    undefined;
  const email =
    (typeof accessClaims.email === "string" && accessClaims.email) ||
    (typeof idClaims.email === "string" && idClaims.email) ||
    undefined;
  const audRaw = accessClaims.aud;
  const aud = Array.isArray(audRaw)
    ? String(audRaw[0] ?? "")
    : typeof audRaw === "string"
      ? audRaw
      : undefined;

  const expSec =
    typeof accessClaims.exp === "number"
      ? accessClaims.exp
      : Math.floor(Date.now() / 1000) +
        (typeof data.expires_in === "number" ? data.expires_in : 3600);

  return {
    accessToken,
    idToken,
    sub,
    name,
    email,
    aud,
    expiresAt: expSec * 1000,
  };
}

export async function startOidcSignIn(config: OidcConfig): Promise<void> {
  const discovery = await discoverOidc(config.issuer);
  const { url, state, verifier } = await buildAuthorizationRequest(config, discovery);
  sessionStorage.setItem(PENDING_KEY, JSON.stringify({ state, verifier }));
  window.location.assign(url);
}

export async function completeOidcCallback(
  config: OidcConfig
): Promise<OidcSession> {
  const params = new URLSearchParams(window.location.search);
  const errParam = params.get("error");
  if (errParam) {
    const desc = params.get("error_description") ?? errParam;
    throw new Error(`OIDC authorization error: ${desc}`);
  }

  const code = params.get("code");
  const state = params.get("state");
  const rawPending = sessionStorage.getItem(PENDING_KEY);
  sessionStorage.removeItem(PENDING_KEY);

  if (!code || !state || !rawPending) {
    throw new Error("Missing OIDC authorization code or PKCE state.");
  }

  const pending = JSON.parse(rawPending) as { state?: string; verifier?: string };
  if (!pending.verifier || pending.state !== state) {
    throw new Error("OIDC state mismatch — please try signing in again.");
  }

  const discovery = await discoverOidc(config.issuer);
  const session = await exchangeAuthorizationCode(
    config,
    discovery,
    code,
    pending.verifier
  );
  sessionStorage.setItem(SESSION_KEY, JSON.stringify(session));
  window.history.replaceState({}, document.title, "/");
  return session;
}

export function loadStoredSession(): OidcSession | null {
  try {
    const raw = sessionStorage.getItem(SESSION_KEY);
    if (!raw) return null;
    const session = JSON.parse(raw) as OidcSession;
    if (!session.accessToken || !session.expiresAt || Date.now() >= session.expiresAt) {
      sessionStorage.removeItem(SESSION_KEY);
      return null;
    }
    return session;
  } catch {
    sessionStorage.removeItem(SESSION_KEY);
    return null;
  }
}

export function clearStoredSession(): void {
  sessionStorage.removeItem(SESSION_KEY);
  sessionStorage.removeItem(PENDING_KEY);
}
