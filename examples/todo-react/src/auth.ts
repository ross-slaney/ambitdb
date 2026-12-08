import { User, UserManager, WebStorageStateStore } from "oidc-client-ts";

export const OIDC_ISSUER = (import.meta.env.VITE_OIDC_ISSUER || "http://localhost:8081").replace(/\/+$/, "");
const CLIENT_ID = import.meta.env.VITE_OIDC_CLIENT_ID || "todo-local";
const AUDIENCE = (import.meta.env.VITE_OIDC_AUDIENCE || "").trim();

export type AuthUser = User;

export const userManager = new UserManager({
  authority: OIDC_ISSUER,
  client_id: CLIENT_ID,
  redirect_uri: `${window.location.origin}/callback`,
  response_type: "code",
  scope: "openid profile email",
  userStore: new WebStorageStateStore({ store: window.sessionStorage }),
  loadUserInfo: true,
  ...(AUDIENCE ? { extraQueryParams: { audience: AUDIENCE } } : {}),
});

let callbackPromise: Promise<AuthUser | null> | null = null;

export function completeCallbackIfPresent(): Promise<AuthUser | null> {
  if (callbackPromise) return callbackPromise;
  if (window.location.pathname !== "/callback" || !window.location.search.includes("code=")) {
    return Promise.resolve(null);
  }
  callbackPromise = userManager.signinRedirectCallback().then((user) => {
    window.history.replaceState({}, "", "/");
    return user;
  });
  return callbackPromise;
}
