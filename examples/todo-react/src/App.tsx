import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import {
  clearStoredSession,
  completeOidcCallback,
  loadStoredSession,
  startOidcSignIn,
  type OidcConfig,
  type OidcSession,
} from "./lib/oidc";

interface TodoListRecord {
  id: number;
  workspace_id: number;
  resource_id: string;
  title: string;
  created_by: string;
  created_at: string;
}

interface ListCapability {
  resource_id: string;
  can_share: boolean;
  can_delete: boolean;
  can_update_list: boolean;
  can_add_items: boolean;
  can_edit_items: boolean;
}

interface TodoListRow extends TodoListRecord {
  can_share: boolean;
  can_delete: boolean;
  can_update_list: boolean;
  can_add_items: boolean;
  can_edit_items: boolean;
}

interface TodoItemRow {
  id: number;
  resource_id: string;
  list_id: number;
  list_resource_id: string;
  title: string;
  completed: boolean;
  completed_by: string | null;
  completed_at: string | null;
  created_by: string;
}

interface ListGrant {
  id: string;
  subject_id: string;
  role_id: string;
  resource_id: string;
}

class RestError extends Error {
  status: number;
  code: string;

  constructor(status: number, code: string, message: string) {
    super(message);
    this.name = "RestError";
    this.status = status;
    this.code = code;
  }
}

const REST_URL = (
  import.meta.env.VITE_REST_URL || "http://localhost:3000"
).replace(/\/+$/, "");

function getOidcConfig(): OidcConfig {
  return {
    issuer: (
      import.meta.env.VITE_OIDC_ISSUER || "http://localhost:8081"
    ).replace(/\/+$/, ""),
    clientId: import.meta.env.VITE_OIDC_CLIENT_ID || "todo-react-local",
    audience: import.meta.env.VITE_OIDC_AUDIENCE || undefined,
    redirectUri:
      import.meta.env.VITE_OIDC_REDIRECT_URI ||
      `${window.location.origin}/callback`,
  };
}

// Guard against React StrictMode double-invoking single-use OIDC code exchange
let pendingCallbackExchange: Promise<OidcSession> | null = null;

async function postgrestFetch<T>(
  path: string,
  token: string,
  init: RequestInit = {}
): Promise<T> {
  const headers = new Headers(init.headers);
  headers.set("Authorization", `Bearer ${token}`);
  headers.set("Accept", "application/json");
  if (init.body !== undefined && !headers.has("Content-Type")) {
    headers.set("Content-Type", "application/json");
  }

  const res = await fetch(`${REST_URL}${path}`, {
    ...init,
    headers,
  });

  const text = await res.text();
  let parsed: unknown = null;
  if (text) {
    try {
      parsed = JSON.parse(text);
    } catch {
      parsed = text;
    }
  }

  if (!res.ok) {
    const obj =
      parsed && typeof parsed === "object"
        ? (parsed as Record<string, unknown>)
        : {};
    const code =
      typeof obj.code === "string" && obj.code ? obj.code : `HTTP_${res.status}`;
    const message =
      (typeof obj.message === "string" && obj.message) ||
      (typeof parsed === "string" && parsed) ||
      res.statusText ||
      "Request failed";
    throw new RestError(res.status, code, message);
  }

  return parsed as T;
}

function formatError(err: unknown): string {
  if (err instanceof RestError) {
    return `[HTTP ${err.status} · ${err.code}] ${err.message}`;
  }
  if (err instanceof Error) return err.message;
  return "Unexpected error.";
}

function roleBadge(list: TodoListRow): { label: string; tone: string } {
  if (list.can_share) return { label: "Owner", tone: "badge-owner" };
  if (list.can_add_items) return { label: "Editor", tone: "badge-editor" };
  return { label: "Viewer", tone: "badge-viewer" };
}

export function App() {
  const oidcConfig = useMemo(() => getOidcConfig(), []);

  const [session, setSession] = useState<OidcSession | null>(null);
  const [checkingSession, setCheckingSession] = useState(true);
  const [signingIn, setSigningIn] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // App data
  const [lists, setLists] = useState<TodoListRow[]>([]);
  const [selectedListId, setSelectedListId] = useState<number | null>(null);
  const [items, setItems] = useState<TodoItemRow[]>([]);
  const [members, setMembers] = useState<ListGrant[]>([]);

  // Forms
  const [newListTitle, setNewListTitle] = useState("");
  const [newItemTitle, setNewItemTitle] = useState("");
  const [editingItemId, setEditingItemId] = useState<number | null>(null);
  const [editingItemTitle, setEditingItemTitle] = useState("");
  const [editingListTitle, setEditingListTitle] = useState<string | null>(null);
  const [sharePrincipal, setSharePrincipal] = useState("");
  const [shareRole, setShareRole] = useState<"list_editor" | "list_viewer">(
    "list_editor"
  );

  const selectedList = useMemo(
    () => lists.find((l) => l.id === selectedListId) ?? null,
    [lists, selectedListId]
  );

  const handleApiError = useCallback((err: unknown) => {
    setError(formatError(err));
    // Only sign out on PostgREST JWT auth errors (PGRST301/PGRST302), not pg_ambit 42501 policy denials
    if (
      err instanceof RestError &&
      err.status === 401 &&
      err.code.startsWith("PGRST3")
    ) {
      clearStoredSession();
      setSession(null);
    }
  }, []);

  const loadLists = useCallback(async (token: string) => {
    const rawLists = await postgrestFetch<TodoListRecord[]>(
      "/todo_lists?order=id.asc",
      token
    );

    const capsByRes = new Map<string, ListCapability>();
    if (rawLists.length > 0) {
      const caps = await postgrestFetch<ListCapability[]>(
        "/rpc/list_capabilities",
        token,
        {
          method: "POST",
          body: JSON.stringify({
            resource_ids: rawLists.map((l) => l.resource_id),
          }),
        }
      );
      for (const c of caps) {
        capsByRes.set(c.resource_id, c);
      }
    }

    const enriched: TodoListRow[] = rawLists.map((l) => {
      const cap = capsByRes.get(l.resource_id);
      return {
        ...l,
        can_share: cap?.can_share ?? false,
        can_delete: cap?.can_delete ?? false,
        can_update_list: cap?.can_update_list ?? false,
        can_add_items: cap?.can_add_items ?? false,
        can_edit_items: cap?.can_edit_items ?? false,
      };
    });

    setLists(enriched);
    setSelectedListId((prev) => {
      if (prev !== null && enriched.some((r) => r.id === prev)) return prev;
      return enriched[0]?.id ?? null;
    });
  }, []);

  const loadListDetails = useCallback(
    async (token: string, list: TodoListRow) => {
      const itemsRes = await postgrestFetch<TodoItemRow[]>(
        `/todo_items?list_id=eq.${list.id}&order=id.asc`,
        token
      );
      setItems(itemsRes);

      if (list.can_share) {
        const grants = await postgrestFetch<ListGrant[]>(
          "/rpc/run_action",
          token,
          {
            method: "POST",
            body: JSON.stringify({
              action_key: "list.members",
              payload: { resource_id: list.resource_id },
            }),
          }
        );
        setMembers(Array.isArray(grants) ? grants : []);
      } else {
        setMembers([]);
      }
    },
    []
  );

  // Restore session or complete OAuth 2.1 PKCE /callback
  useEffect(() => {
    let active = true;
    const params = new URLSearchParams(window.location.search);
    const isCallback =
      window.location.pathname === "/callback" ||
      params.has("code") ||
      params.has("error");

    if (isCallback) {
      if (!pendingCallbackExchange) {
        pendingCallbackExchange = completeOidcCallback(oidcConfig);
      }
      pendingCallbackExchange
        .then((s) => {
          if (active) setSession(s);
        })
        .catch((err) => {
          if (active) {
            setError(formatError(err));
            window.history.replaceState({}, document.title, "/");
          }
        })
        .finally(() => {
          pendingCallbackExchange = null;
          if (active) setCheckingSession(false);
        });
    } else {
      setSession(loadStoredSession());
      setCheckingSession(false);
    }

    return () => {
      active = false;
    };
  }, [oidcConfig]);

  useEffect(() => {
    if (!session) {
      setLists([]);
      setSelectedListId(null);
      setItems([]);
      setMembers([]);
      return;
    }
    loadLists(session.accessToken).catch(handleApiError);
  }, [session, loadLists, handleApiError]);

  useEffect(() => {
    if (!session || !selectedList) {
      setItems([]);
      setMembers([]);
      return;
    }
    setEditingItemId(null);
    setEditingListTitle(null);
    loadListDetails(session.accessToken, selectedList).catch(handleApiError);
  }, [session, selectedList, loadListDetails, handleApiError]);

  async function handleSignIn() {
    setError(null);
    setSigningIn(true);
    try {
      await startOidcSignIn(oidcConfig);
    } catch (err) {
      setError(formatError(err));
      setSigningIn(false);
    }
  }

  function handleSignOut() {
    setError(null);
    clearStoredSession();
    setSession(null);
  }

  async function handleCreateList(e: FormEvent) {
    e.preventDefault();
    if (!session) return;
    const title = newListTitle.trim();
    if (!title) return;
    setError(null);
    try {
      const created = await postgrestFetch<TodoListRecord[]>(
        "/todo_lists",
        session.accessToken,
        {
          method: "POST",
          headers: { Prefer: "return=representation" },
          body: JSON.stringify({ title }),
        }
      );
      setNewListTitle("");
      await loadLists(session.accessToken);
      if (created[0]?.id) setSelectedListId(created[0].id);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleRenameList(e: FormEvent) {
    e.preventDefault();
    if (!session || !selectedList || editingListTitle === null) return;
    const title = editingListTitle.trim();
    if (!title) return;
    setError(null);
    try {
      await postgrestFetch<unknown>(
        `/todo_lists?id=eq.${selectedList.id}`,
        session.accessToken,
        {
          method: "PATCH",
          body: JSON.stringify({ title }),
        }
      );
      setEditingListTitle(null);
      await loadLists(session.accessToken);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleDeleteList(list: TodoListRow) {
    if (!session) return;
    setError(null);
    try {
      await postgrestFetch<unknown>(
        `/todo_lists?id=eq.${list.id}`,
        session.accessToken,
        { method: "DELETE" }
      );
      await loadLists(session.accessToken);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleAddItem(e: FormEvent) {
    e.preventDefault();
    if (!session || !selectedList) return;
    const title = newItemTitle.trim();
    if (!title) return;
    setError(null);
    try {
      await postgrestFetch<TodoItemRow[]>("/todo_items", session.accessToken, {
        method: "POST",
        headers: { Prefer: "return=representation" },
        body: JSON.stringify({
          list_id: selectedList.id,
          list_resource_id: selectedList.resource_id,
          title,
        }),
      });
      setNewItemTitle("");
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleToggleItem(item: TodoItemRow) {
    if (!session || !selectedList) return;
    setError(null);
    try {
      await postgrestFetch<unknown>("/rpc/run_action", session.accessToken, {
        method: "POST",
        body: JSON.stringify({
          action_key: item.completed ? "item.reopen" : "item.complete",
          payload: { resource_id: item.resource_id },
        }),
      });
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleSaveItemTitle(item: TodoItemRow) {
    if (!session || !selectedList) return;
    const title = editingItemTitle.trim();
    if (!title) return;
    setError(null);
    try {
      await postgrestFetch<unknown>(
        `/todo_items?id=eq.${item.id}`,
        session.accessToken,
        {
          method: "PATCH",
          body: JSON.stringify({ title }),
        }
      );
      setEditingItemId(null);
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleDeleteItem(item: TodoItemRow) {
    if (!session || !selectedList) return;
    setError(null);
    try {
      await postgrestFetch<unknown>(
        `/todo_items?id=eq.${item.id}`,
        session.accessToken,
        { method: "DELETE" }
      );
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleShare(e: FormEvent) {
    e.preventDefault();
    if (!session || !selectedList) return;
    const principalId = sharePrincipal.trim();
    if (!principalId) return;
    setError(null);
    try {
      await postgrestFetch<unknown>("/rpc/run_action", session.accessToken, {
        method: "POST",
        body: JSON.stringify({
          action_key: "list.share",
          payload: {
            resource_id: selectedList.resource_id,
            principal_id: principalId,
            role_key: shareRole,
          },
        }),
      });
      setSharePrincipal("");
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  async function handleUnshare(grant: ListGrant) {
    if (!session || !selectedList) return;
    setError(null);
    try {
      await postgrestFetch<unknown>("/rpc/run_action", session.accessToken, {
        method: "POST",
        body: JSON.stringify({
          action_key: "list.unshare",
          payload: {
            resource_id: selectedList.resource_id,
            principal_id: grant.subject_id,
            role_key: grant.role_id,
          },
        }),
      });
      await loadListDetails(session.accessToken, selectedList);
    } catch (err) {
      handleApiError(err);
    }
  }

  if (checkingSession) {
    return (
      <div className="auth-shell">
        <div className="auth-card">
          <p className="muted">Completing OIDC sign-in...</p>
        </div>
      </div>
    );
  }

  if (!session) {
    return (
      <div className="auth-shell">
        <div className="auth-card">
          <div className="brand-row">
            <span className="brand-dot" />
            <h1>AmbitDB To-Do Lists</h1>
          </div>
          <p className="muted">
            Zero app backend code · Zero custom SDK. Plain browser{" "}
            <code>fetch()</code> talks directly to stock PostgREST with standard
            OIDC PKCE, while <code>pg_ambit</code> enforces row, column, verb,
            and action policies inside PostgreSQL.
          </p>

          {error && (
            <div className="error-banner" role="alert">
              <span>{error}</span>
              <button
                type="button"
                className="icon-btn"
                onClick={() => setError(null)}
                aria-label="Dismiss error"
              >
                ×
              </button>
            </div>
          )}

          <div className="stack">
            <button
              type="button"
              className="btn btn-primary"
              disabled={signingIn}
              onClick={() => void handleSignIn()}
            >
              {signingIn ? "Redirecting to OIDC..." : "Sign in with OIDC"}
            </button>
          </div>

          <div className="demo-box">
            <span className="demo-label">Connection</span>
            <p className="muted small" style={{ margin: "4px 0" }}>
              REST: <code>{REST_URL}</code>
            </p>
            <p className="muted small" style={{ margin: "4px 0" }}>
              OIDC: <code>{oidcConfig.issuer}</code>
            </p>
          </div>
        </div>
      </div>
    );
  }

  return (
    <div className="app-shell">
      <header className="topbar">
        <div className="brand-row">
          <span className="brand-dot" />
          <span className="brand-title">AmbitDB To-Do Lists</span>
        </div>
        <div className="session-meta">
          <span className="pill">{session.name || session.sub}</span>
          <span className="muted small">
            {session.email ? `${session.email} · ` : ""}
            <code>{session.sub}</code>
          </span>
          <button
            type="button"
            className="btn btn-subtle"
            onClick={handleSignOut}
          >
            Sign out
          </button>
        </div>
      </header>

      {error && (
        <div className="error-banner global-error" role="alert">
          <span>{error}</span>
          <button
            type="button"
            className="icon-btn"
            onClick={() => setError(null)}
            aria-label="Dismiss error"
          >
            ×
          </button>
        </div>
      )}

      <div className="workspace">
        <aside className="sidebar">
          <div className="sidebar-header">
            <h2>Your Lists</h2>
            <span className="count">{lists.length}</span>
          </div>

          <ul className="list-nav">
            {lists.map((list) => {
              const badge = roleBadge(list);
              return (
                <li key={list.id}>
                  <button
                    type="button"
                    className={`list-nav-item ${
                      list.id === selectedListId ? "active" : ""
                    }`}
                    onClick={() => setSelectedListId(list.id)}
                  >
                    <span className="list-nav-title">{list.title}</span>
                    <span className={`badge ${badge.tone}`}>{badge.label}</span>
                  </button>
                </li>
              );
            })}
            {lists.length === 0 && (
              <li className="empty-hint">
                No lists visible yet. Create one below or ask an owner to share
                a list with <code>{session.sub}</code>.
              </li>
            )}
          </ul>

          <form onSubmit={handleCreateList} className="new-list-form">
            <input
              type="text"
              value={newListTitle}
              onChange={(e) => setNewListTitle(e.target.value)}
              placeholder="New list title..."
              aria-label="New list title"
            />
            <button type="submit" className="btn btn-primary">
              Create
            </button>
          </form>
        </aside>

        <main className="content">
          {selectedList ? (
            <>
              <div className="list-header">
                <div>
                  {editingListTitle !== null ? (
                    <form onSubmit={handleRenameList} className="inline-form">
                      <input
                        type="text"
                        value={editingListTitle}
                        onChange={(e) => setEditingListTitle(e.target.value)}
                        autoFocus
                      />
                      <button type="submit" className="btn btn-primary">
                        Save
                      </button>
                      <button
                        type="button"
                        className="btn btn-subtle"
                        onClick={() => setEditingListTitle(null)}
                      >
                        Cancel
                      </button>
                    </form>
                  ) : (
                    <div className="title-row">
                      <h2>{selectedList.title}</h2>
                      <span
                        className={`badge ${roleBadge(selectedList).tone}`}
                      >
                        {roleBadge(selectedList).label}
                      </span>
                    </div>
                  )}
                  <p className="muted small">
                    Created by <code>{selectedList.created_by}</code> ·{" "}
                    <code>{selectedList.resource_id}</code>
                  </p>
                </div>

                <div className="header-actions">
                  {selectedList.can_update_list &&
                    editingListTitle === null && (
                      <button
                        type="button"
                        className="btn btn-subtle"
                        onClick={() => setEditingListTitle(selectedList.title)}
                      >
                        Rename
                      </button>
                    )}
                  {selectedList.can_delete && (
                    <button
                      type="button"
                      className="btn btn-danger"
                      onClick={() => handleDeleteList(selectedList)}
                    >
                      Delete list
                    </button>
                  )}
                </div>
              </div>

              {selectedList.can_add_items && (
                <form onSubmit={handleAddItem} className="add-item-form">
                  <input
                    type="text"
                    value={newItemTitle}
                    onChange={(e) => setNewItemTitle(e.target.value)}
                    placeholder="Add a to-do item..."
                    aria-label="Add a to-do item"
                  />
                  <button type="submit" className="btn btn-primary">
                    Add item
                  </button>
                </form>
              )}

              <ul className="items-list">
                {items.map((item) => (
                  <li
                    key={item.id}
                    className={`item-row ${item.completed ? "completed" : ""}`}
                  >
                    <input
                      type="checkbox"
                      checked={item.completed}
                      disabled={!selectedList.can_edit_items}
                      onChange={() => void handleToggleItem(item)}
                      aria-label={`Mark "${item.title}" ${
                        item.completed ? "incomplete" : "complete"
                      }`}
                    />

                    <div className="item-body">
                      {editingItemId === item.id ? (
                        <form
                          onSubmit={(e) => {
                            e.preventDefault();
                            void handleSaveItemTitle(item);
                          }}
                          className="inline-form"
                        >
                          <input
                            type="text"
                            value={editingItemTitle}
                            onChange={(e) =>
                              setEditingItemTitle(e.target.value)
                            }
                            autoFocus
                          />
                          <button type="submit" className="btn btn-primary">
                            Save
                          </button>
                          <button
                            type="button"
                            className="btn btn-subtle"
                            onClick={() => setEditingItemId(null)}
                          >
                            Cancel
                          </button>
                        </form>
                      ) : (
                        <>
                          <span className="item-title">{item.title}</span>
                          {item.completed && item.completed_by && (
                            <span className="item-audit">
                              Completed by <code>{item.completed_by}</code>
                              {item.completed_at
                                ? ` · ${new Date(
                                    item.completed_at
                                  ).toLocaleString()}`
                                : ""}
                            </span>
                          )}
                        </>
                      )}
                    </div>

                    {selectedList.can_edit_items &&
                      editingItemId !== item.id && (
                        <div className="item-actions">
                          <button
                            type="button"
                            className="btn btn-subtle btn-sm"
                            onClick={() => {
                              setEditingItemId(item.id);
                              setEditingItemTitle(item.title);
                            }}
                          >
                            Rename
                          </button>
                          <button
                            type="button"
                            className="btn btn-danger-ghost btn-sm"
                            onClick={() => void handleDeleteItem(item)}
                          >
                            Delete
                          </button>
                        </div>
                      )}
                  </li>
                ))}
                {items.length === 0 && (
                  <li className="empty-hint">No items in this list yet.</li>
                )}
              </ul>

              {selectedList.can_share && (
                <section className="share-panel">
                  <h3>Share List</h3>
                  <p className="muted small">
                    Executed via <code>POST /rpc/run_action</code> (
                    <code>list.share</code> / <code>list.unshare</code>) — role
                    grants are restricted to <code>list_editor</code> and{" "}
                    <code>list_viewer</code> inside PostgreSQL.
                  </p>

                  <form onSubmit={handleShare} className="share-form">
                    <input
                      type="text"
                      value={sharePrincipal}
                      onChange={(e) => setSharePrincipal(e.target.value)}
                      placeholder="Principal ID (e.g. user:bob or usr_...)"
                      aria-label="Principal ID"
                    />
                    <select
                      value={shareRole}
                      onChange={(e) =>
                        setShareRole(
                          e.target.value as "list_editor" | "list_viewer"
                        )
                      }
                      aria-label="Role"
                    >
                      <option value="list_editor">list_editor</option>
                      <option value="list_viewer">list_viewer</option>
                    </select>
                    <button type="submit" className="btn btn-primary">
                      Share
                    </button>
                  </form>

                  <ul className="members-list">
                    {members.map((g) => (
                      <li key={g.id} className="member-row">
                        <span>
                          <code>{g.subject_id}</code>
                        </span>
                        <div className="member-right">
                          <span className="pill">{g.role_id}</span>
                          {g.role_id !== "list_owner" && (
                            <button
                              type="button"
                              className="btn btn-danger-ghost btn-sm"
                              onClick={() => void handleUnshare(g)}
                            >
                              Revoke
                            </button>
                          )}
                        </div>
                      </li>
                    ))}
                  </ul>
                </section>
              )}
            </>
          ) : (
            <div className="empty-stage">
              <h2>Select or create a to-do list</h2>
              <p className="muted">
                Every request uses plain browser <code>fetch()</code> with your
                OIDC JWT against stock PostgREST. <code>pg_ambit</code> binds{" "}
                <code>{session.sub}</code> via{" "}
                <code>ambit.postgrest_pre_request()</code> and enforces every
                row, column, and action rule inside PostgreSQL.
              </p>
            </div>
          )}
        </main>
      </div>

      <footer className="footer">
        Zero app backend code · Zero custom SDK · Stock PostgREST + Standard
        OIDC PKCE + <code>pg_ambit</code>
      </footer>
    </div>
  );
}
