// Standard OIDC (OAuth 2.1 + PKCE) via oidc-client-ts.
// Works out of the box with AmbitDB Cloud OIDC, Clerk, Auth0, Entra ID, Keycloak, or local/dev-oidc.
import { User, UserManager, WebStorageStateStore } from "oidc-client-ts";

export const OIDC_ISSUER = (import.meta.env.VITE_OIDC_ISSUER || "http://localhost:8081").replace(/\/+$/, "");
export const OIDC_CLIENT_ID = import.meta.env.VITE_OIDC_CLIENT_ID || "todo-local";
const OIDC_AUDIENCE = import.meta.env.VITE_OIDC_AUDIENCE || "";

export const userManager = new UserManager({
  authority: OIDC_ISSUER,
  client_id: OIDC_CLIENT_ID,
  redirect_uri: `${window.location.origin}/callback`,
  response_type: "code",
  scope: "openid profile email",
  userStore: new WebStorageStateStore({ store: window.sessionStorage }),
  loadUserInfo: false,
  automaticSilentRenew: false,
  extraQueryParams: OIDC_AUDIENCE ? { audience: OIDC_AUDIENCE } : undefined,
});

export type AuthUser = User;

export async function completeCallbackIfPresent(): Promise<AuthUser | null> {
  if (!window.location.search.includes("code=")) return null;
  const user = await userManager.signinRedirectCallback();
  window.history.replaceState({}, "", "/");
  return user;
}
