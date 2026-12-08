import { useCallback, useEffect, useMemo, useState } from "react";
import { AuthUser, completeCallbackIfPresent, OIDC_ISSUER, userManager } from "./auth";
import { CapabilityMap, db, DirectoryMember, ListMember, Org, RestError, REST_URL, TodoItem, TodoList } from "./db";

const LIST_PERMS = ["list.share", "list.delete", "list.update", "item.create", "item.complete", "item.delete"];

export function App() {
  const [user, setUser] = useState<AuthUser | null>(null);
  const [orgs, setOrgs] = useState<Org[]>([]);
  const [activeOrg, setActiveOrg] = useState<Org | null>(null);
  const [teammates, setTeammates] = useState<DirectoryMember[]>([]);
  const [allLists, setAllLists] = useState<TodoList[]>([]);
  const [caps, setCaps] = useState<CapabilityMap>({});
  const [activeList, setActiveList] = useState<TodoList | null>(null);
  const [items, setItems] = useState<TodoItem[]>([]);
  const [members, setMembers] = useState<ListMember[]>([]);
  const [newListTitle, setNewListTitle] = useState("");
  const [newItemTitle, setNewItemTitle] = useState("");
  const [shareEmail, setShareEmail] = useState("");
  const [shareRole, setShareRole] = useState<"list_viewer" | "list_editor">("list_viewer");
  const [error, setError] = useState<string | null>(null);

  const run = async (fn: () => Promise<void>) => {
    setError(null);
    try {
      await fn();
    } catch (err) {
      if (err instanceof RestError && err.status === 401 && err.code.startsWith("PGRST3")) {
        await userManager.removeUser();
        setUser(null);
      }
      setError(err instanceof Error ? err.message : String(err));
    }
  };

  useEffect(() => {
    (async () => {
      const cbUser = await completeCallbackIfPresent();
      if (cbUser) return setUser(cbUser);
      const existing = await userManager.getUser();
      if (existing && !existing.expired) setUser(existing);
    })().catch((err) => setError(err instanceof Error ? err.message : String(err)));
  }, []);

  const token = user?.access_token ?? "";
  const teammateById = useMemo(
    () => Object.fromEntries(teammates.map((m) => [m.user_id, m])),
    [teammates]
  );
  const formatUser = (userId: string) => {
    const m = teammateById[userId];
    return m ? `${m.display_name} (${m.email})` : userId;
  };

  const lists = useMemo(
    () => (activeOrg ? allLists.filter((l) => l.org_resource_id === activeOrg.resource_id) : allLists),
    [allLists, activeOrg]
  );

  const loadWorkspace = useCallback(async (t: string) => {
    const [orgRows, listRows] = await Promise.all([db.orgs(t), db.lists(t)]);
    setOrgs(orgRows);
    setAllLists(listRows);
    setCaps(await db.capabilities(t, LIST_PERMS, listRows.map((l) => l.resource_id)));
    setActiveOrg((prev) => orgRows.find((x) => x.resource_id === prev?.resource_id) ?? orgRows[0] ?? null);
  }, []);

  const loadOrgDirectory = useCallback(async (t: string, orgResourceId: string) => {
    setTeammates(await db.teammates(t, orgResourceId));
  }, []);

  const loadListDetail = useCallback(async (t: string, list: TodoList) => {
    const [itemRows, grantRows] = await Promise.all([
      db.items(t, list.id),
      db.runAction<ListMember[]>(t, "list.members", { resource_id: list.resource_id }).catch(() => []),
    ]);
    setItems(itemRows);
    setMembers(Array.isArray(grantRows) ? grantRows : []);
  }, []);

  useEffect(() => {
    if (token) void run(() => loadWorkspace(token));
  }, [token, loadWorkspace]);

  useEffect(() => {
    if (token && activeOrg) void run(() => loadOrgDirectory(token, activeOrg.resource_id));
    else setTeammates([]);
  }, [token, activeOrg, loadOrgDirectory]);

  useEffect(() => {
    setActiveList((prev) => lists.find((l) => l.id === prev?.id) ?? lists[0] ?? null);
  }, [lists]);

  useEffect(() => {
    if (token && activeList) void run(() => loadListDetail(token, activeList));
    else {
      setItems([]);
      setMembers([]);
    }
  }, [token, activeList, loadListDetail]);

  if (!user || user.expired) {
    return (
      <main className="login-shell">
        <div className="card login-card">
          <h1>AmbitDB To-Do</h1>
          <p className="muted">
            Static React + <code>oidc-client-ts</code> + stock PostgREST. Zero backend code and zero{" "}
            <code>tenant_id</code> columns — the <code>org → list → item</code> resource tree enforces isolation,
            teammate sharing, and <code>action_only</code> completion inside PostgreSQL.
          </p>
          {error && <div className="alert">{error}</div>}
          <button className="primary" onClick={() => void run(() => userManager.signinRedirect())}>
            Sign in with OIDC
          </button>
          <dl className="meta">
            <dt>REST URL</dt><dd><code>{REST_URL}</code></dd>
            <dt>OIDC Issuer</dt><dd><code>{OIDC_ISSUER}</code></dd>
          </dl>
        </div>
      </main>
    );
  }

  const can = (perm: string, resourceId?: string) => !!resourceId && !!caps[resourceId]?.has(perm);
  const displayName = user.profile.name || user.profile.email || user.profile.sub;
  const shareCandidates = teammates.filter((m) => m.user_id !== user.profile.sub);

  return (
    <div className="shell">
      <header className="topbar">
        <div>
          <strong>AmbitDB To-Do</strong>
          <span className="badge">{displayName}</span>
        </div>
        <div className="row">
          {orgs.map((o) => (
            <button
              key={o.resource_id}
              className={activeOrg?.resource_id === o.resource_id ? "tab active" : "tab"}
              onClick={() => setActiveOrg(o)}
            >
              {o.name}
            </button>
          ))}
          <button onClick={() => void userManager.removeUser().then(() => setUser(null))}>Sign out</button>
        </div>
      </header>

      {error && <div className="alert">{error}</div>}

      <div className="grid">
        <aside className="card">
          <h2>Lists {activeOrg ? `— ${activeOrg.name}` : ""}</h2>
          {activeOrg && (
            <form
              className="row"
              onSubmit={(e) => {
                e.preventDefault();
                if (!newListTitle.trim()) return;
                void run(async () => {
                  const created = await db.createList(token, activeOrg.resource_id, newListTitle.trim());
                  setNewListTitle("");
                  await loadWorkspace(token);
                  if (created) setActiveList(created);
                });
              }}
            >
              <input value={newListTitle} onChange={(e) => setNewListTitle(e.target.value)} placeholder="New list title..." />
              <button className="primary" type="submit">Add</button>
            </form>
          )}
          <ul className="list">
            {lists.map((l) => (
              <li key={l.id} className={activeList?.id === l.id ? "selected" : ""}>
                <button className="link" onClick={() => setActiveList(l)}>
                  <span>{l.title}</span>
                  <small className="muted">Created by {formatUser(l.created_by)}</small>
                </button>
                {can("list.delete", l.resource_id) && (
                  <button
                    className="ghost"
                    onClick={() =>
                      void run(async () => {
                        await db.deleteList(token, l.id);
                        await loadWorkspace(token);
                      })
                    }
                  >
                    ✕
                  </button>
                )}
              </li>
            ))}
            {lists.length === 0 && <li className="muted">No visible lists in this organization yet.</li>}
          </ul>
        </aside>

        <section className="card">
          {!activeList ? (
            <p className="muted">Select or create a list to view its items.</p>
          ) : (
            <>
              <div className="row between">
                <div>
                  <h2>{activeList.title}</h2>
                  <small className="muted">{activeOrg?.name}</small>
                </div>
                <span className="badge">
                  {can("list.share", activeList.resource_id)
                    ? "Owner / Admin"
                    : can("item.create", activeList.resource_id)
                    ? "Editor"
                    : "Viewer"}
                </span>
              </div>

              {can("item.create", activeList.resource_id) && (
                <form
                  className="row"
                  onSubmit={(e) => {
                    e.preventDefault();
                    if (!newItemTitle.trim()) return;
                    void run(async () => {
                      await db.createItem(token, activeList.id, newItemTitle.trim());
                      setNewItemTitle("");
                      await loadListDetail(token, activeList);
                    });
                  }}
                >
                  <input value={newItemTitle} onChange={(e) => setNewItemTitle(e.target.value)} placeholder="Add a to-do item..." />
                  <button className="primary" type="submit">Add item</button>
                </form>
              )}

              <ul className="list">
                {items.map((item) => (
                  <li key={item.id}>
                    <label className="row item-row">
                      <input
                        type="checkbox"
                        checked={item.completed}
                        disabled={!can("item.complete", activeList.resource_id)}
                        onChange={() =>
                          void run(async () => {
                            await db.runAction(token, item.completed ? "item.reopen" : "item.complete", {
                              resource_id: item.resource_id,
                            });
                            await loadListDetail(token, activeList);
                          })
                        }
                      />
                      <span className={item.completed ? "done" : ""}>{item.title}</span>
                      {item.completed_by && <small className="muted">done by {formatUser(item.completed_by)}</small>}
                    </label>
                    {can("item.delete", activeList.resource_id) && (
                      <button
                        className="ghost"
                        onClick={() =>
                          void run(async () => {
                            await db.deleteItem(token, item.id);
                            await loadListDetail(token, activeList);
                          })
                        }
                      >
                        ✕
                      </button>
                    )}
                  </li>
                ))}
                {items.length === 0 && <li className="muted">No items yet.</li>}
              </ul>

              {can("list.share", activeList.resource_id) && (
                <div className="share-box">
                  <h3>Share with teammate</h3>
                  <form
                    className="row"
                    onSubmit={(e) => {
                      e.preventDefault();
                      const email = shareEmail || shareCandidates[0]?.email || "";
                      if (!email) return;
                      void run(async () => {
                        await db.runAction(token, "list.share", {
                          resource_id: activeList.resource_id,
                          email,
                          role_key: shareRole,
                        });
                        setShareEmail("");
                        await loadListDetail(token, activeList);
                      });
                    }}
                  >
                    {shareCandidates.length > 0 ? (
                      <select value={shareEmail || shareCandidates[0].email} onChange={(e) => setShareEmail(e.target.value)}>
                        {shareCandidates.map((m) => (
                          <option key={m.user_id} value={m.email}>
                            {m.display_name} ({m.email})
                          </option>
                        ))}
                      </select>
                    ) : (
                      <input value={shareEmail} onChange={(e) => setShareEmail(e.target.value)} placeholder="teammate@company.com" />
                    )}
                    <select value={shareRole} onChange={(e) => setShareRole(e.target.value as "list_viewer" | "list_editor")}>
                      <option value="list_viewer">Viewer</option>
                      <option value="list_editor">Editor</option>
                    </select>
                    <button className="primary" type="submit">Share</button>
                  </form>
                  <ul className="list">
                    {members.map((m) => (
                      <li key={`${m.subject_id}:${m.role_id}`}>
                        <span>{formatUser(m.subject_id)} — <strong>{m.role_id.replace("list_", "")}</strong></span>
                        {m.role_id !== "list_owner" && (
                          <button
                            className="ghost"
                            onClick={() =>
                              void run(async () => {
                                await db.runAction(token, "list.unshare", {
                                  resource_id: activeList.resource_id,
                                  principal_id: m.subject_id,
                                  role_key: m.role_id,
                                });
                                await loadListDetail(token, activeList);
                              })
                            }
                          >
                            Revoke
                          </button>
                        )}
                      </li>
                    ))}
                  </ul>
                </div>
              )}
            </>
          )}
        </section>
      </div>
    </div>
  );
}
