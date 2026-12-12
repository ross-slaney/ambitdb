import { FormEvent, useCallback, useEffect, useState } from "react";
import {
  ApiRequestError,
  DEMO_PERSONAS,
  Persona,
  Project,
  SqlTraceEntry,
  Task,
  completeTask,
  createTask,
  listProjectTasks,
  listProjects,
  listVisibleTasks,
  renameTask
} from "./api";

interface TaskFeedback {
  kind: "success" | "denied" | "error";
  status: number;
  sqlstate?: string;
  message: string;
}

export function App() {
  const [persona, setPersona] = useState<Persona>(DEMO_PERSONAS[0]);
  const [projects, setProjects] = useState<Project[]>([]);
  const [selectedProjectId, setSelectedProjectId] = useState<string | null>(null);
  const [tasks, setTasks] = useState<Task[]>([]);
  const [loading, setLoading] = useState(false);
  const [boardError, setBoardError] = useState<string | null>(null);

  const [newTaskTitle, setNewTaskTitle] = useState("");
  const [createFeedback, setCreateFeedback] = useState<TaskFeedback | null>(null);

  const [editingTaskId, setEditingTaskId] = useState<string | null>(null);
  const [editingTitle, setEditingTitle] = useState("");
  const [taskFeedback, setTaskFeedback] = useState<Record<string, TaskFeedback>>({});

  const [sqlDrawerOpen, setSqlDrawerOpen] = useState(true);
  const [sqlTraces, setSqlTraces] = useState<SqlTraceEntry[]>([]);

  const recordTrace = useCallback((entry: SqlTraceEntry) => {
    setSqlTraces((prev) => [entry, ...prev].slice(0, 25));
  }, []);

  const loadWorkspace = useCallback(
    async (activePersona: Persona, preferredProjectId: string | null) => {
      setLoading(true);
      setBoardError(null);
      setCreateFeedback(null);
      setTaskFeedback({});
      setEditingTaskId(null);

      try {
        const fetchedProjects = await listProjects(activePersona.id, recordTrace);
        setProjects(fetchedProjects);

        if (fetchedProjects.length > 0) {
          const targetProject =
            fetchedProjects.find((item) => item.id === preferredProjectId) ?? fetchedProjects[0];
          setSelectedProjectId(targetProject.id);
          const fetchedTasks = await listProjectTasks(activePersona.id, targetProject.id, recordTrace);
          setTasks(fetchedTasks);
        } else {
          setSelectedProjectId(null);
          const sharedTasks = await listVisibleTasks(activePersona.id, recordTrace);
          setTasks(sharedTasks);
        }
      } catch (err) {
        const message = err instanceof Error ? err.message : "Failed to load workspace";
        setBoardError(message);
        setProjects([]);
        setTasks([]);
      } finally {
        setLoading(false);
      }
    },
    [recordTrace]
  );

  useEffect(() => {
    void loadWorkspace(persona, null);
  }, [persona, loadWorkspace]);

  const handleSelectProject = async (projectId: string) => {
    setSelectedProjectId(projectId);
    setCreateFeedback(null);
    setTaskFeedback({});
    setEditingTaskId(null);
    setLoading(true);
    setBoardError(null);
    try {
      const fetchedTasks = await listProjectTasks(persona.id, projectId, recordTrace);
      setTasks(fetchedTasks);
    } catch (err) {
      setBoardError(err instanceof Error ? err.message : "Failed to load project tasks");
    } finally {
      setLoading(false);
    }
  };

  const handleCreateTask = async (event: FormEvent) => {
    event.preventDefault();
    if (!selectedProjectId || !newTaskTitle.trim()) return;

    setCreateFeedback(null);
    try {
      const created = await createTask(persona.id, selectedProjectId, newTaskTitle.trim(), recordTrace);
      setTasks((prev) => [...prev, created]);
      setNewTaskTitle("");
      setCreateFeedback({
        kind: "success",
        status: 201,
        message: "Verified ambit.allows(..., 'task.create') and inserted into app.tasks."
      });
    } catch (err) {
      if (err instanceof ApiRequestError) {
        setCreateFeedback({
          kind: err.status === 403 ? "denied" : "error",
          status: err.status,
          sqlstate: err.sqlstate,
          message: err.message
        });
      }
    }
  };

  const handleCompleteTask = async (task: Task) => {
    setTaskFeedback((prev) => {
      const next = { ...prev };
      delete next[task.id];
      return next;
    });

    try {
      const updated = await completeTask(persona.id, task.id, recordTrace);
      setTasks((prev) => prev.map((item) => (item.id === updated.id ? updated : item)));
      setTaskFeedback((prev) => ({
        ...prev,
        [task.id]: {
          kind: "success",
          status: 200,
          message: "Completed after stateless ambit.allows(..., 'task.complete') check in C."
        }
      }));
    } catch (err) {
      if (err instanceof ApiRequestError) {
        setTaskFeedback((prev) => ({
          ...prev,
          [task.id]: {
            kind: err.status === 403 ? "denied" : "error",
            status: err.status,
            sqlstate: err.sqlstate,
            message: err.message
          }
        }));
      }
    }
  };

  const handleStartRename = (task: Task) => {
    setEditingTaskId(task.id);
    setEditingTitle(task.title);
    setTaskFeedback((prev) => {
      const next = { ...prev };
      delete next[task.id];
      return next;
    });
  };

  const handleRenameSubmit = async (event: FormEvent, taskId: string) => {
    event.preventDefault();
    if (!editingTitle.trim()) return;

    try {
      const updated = await renameTask(persona.id, taskId, editingTitle.trim(), recordTrace);
      setTasks((prev) => prev.map((item) => (item.id === updated.id ? updated : item)));
      setEditingTaskId(null);
      setTaskFeedback((prev) => ({
        ...prev,
        [taskId]: {
          kind: "success",
          status: 200,
          message: "Renamed after stateless ambit.allows(..., 'project.write') check in C."
        }
      }));
    } catch (err) {
      if (err instanceof ApiRequestError) {
        setTaskFeedback((prev) => ({
          ...prev,
          [taskId]: {
            kind: err.status === 403 ? "denied" : "error",
            status: err.status,
            sqlstate: err.sqlstate,
            message: err.message
          }
        }));
      }
    }
  };

  const activeProject = projects.find((item) => item.id === selectedProjectId) ?? null;

  return (
    <div className="app-shell">
      <header className="top-bar">
        <div>
          <div className="eyebrow">AmbitDB v0.7.0 · Track 1 Stateless Python FastAPI + React</div>
          <h1>Stateless ~1 ms SQL authorization inside PostgreSQL</h1>
        </div>
        <button
          type="button"
          className="secondary-btn"
          onClick={() => setSqlDrawerOpen((open) => !open)}
        >
          {sqlDrawerOpen ? "Hide SQL Drawer" : "View SQL Drawer"} ({sqlTraces.length})
        </button>
      </header>

      <section className="persona-bar" aria-label="Demo persona switcher">
        <div className="persona-bar-header">
          <strong>Act as persona</strong>
          <span className="muted">
            Demo stand-in header <code>X-Demo-User</code> — FastAPI passes{" "}
            <code>principal_id</code> statelessly to <code>ambit.visible(...)</code> and{" "}
            <code>ambit.allows(...)</code> on one standard <code>psycopg_pool</code>.
          </span>
        </div>
        <div className="persona-grid">
          {DEMO_PERSONAS.map((item) => {
            const active = item.id === persona.id;
            return (
              <button
                key={item.id}
                type="button"
                className={`persona-card ${active ? "persona-card-active" : ""}`}
                onClick={() => setPersona(item)}
              >
                <div className="persona-card-top">
                  <span className="persona-name">{item.name}</span>
                  <span className="pill">{item.roleLabel}</span>
                </div>
                <div className="persona-org">{item.orgLabel}</div>
                <p className="persona-summary">{item.summary}</p>
              </button>
            );
          })}
        </div>
      </section>

      <div className={`workspace-grid ${sqlDrawerOpen ? "workspace-with-drawer" : ""}`}>
        <aside className="projects-panel">
          <div className="panel-header">
            <h2>Projects</h2>
            <span className="count-badge">{projects.length}</span>
          </div>
          {projects.length === 0 ? (
            <div className="empty-box">
              <p>
                <code>GET /api/projects</code> returned <strong>0 rows</strong> for{" "}
                <code>{persona.id}</code>.
              </p>
              <p className="muted">
                <code>WHERE ambit.visible(resource_id, %(principal_id)s, &apos;project.read&apos;)</code>{" "}
                executes via <code>AmbitSubtreeIndexScan</code> in ~1 ms with zero RLS policies.
              </p>
            </div>
          ) : (
            <ul className="project-list">
              {projects.map((project) => (
                <li key={project.id}>
                  <button
                    type="button"
                    className={`project-item ${
                      project.id === selectedProjectId ? "project-item-active" : ""
                    }`}
                    onClick={() => void handleSelectProject(project.id)}
                  >
                    <strong>{project.name}</strong>
                    <span>{project.description}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
        </aside>

        <main className="tasks-panel">
          <div className="panel-header">
            <div>
              <h2>{activeProject ? activeProject.name : "Shared Tasks"}</h2>
              <p className="muted">
                {activeProject
                  ? activeProject.description
                  : "Tasks directly shared with this principal via GET /api/tasks."}
              </p>
            </div>
            <span className="count-badge">{tasks.length} tasks</span>
          </div>

          {boardError && (
            <div className="banner banner-error">
              <strong>Error:</strong> {boardError}
            </div>
          )}

          {activeProject && (
            <form className="new-task-form" onSubmit={(e) => void handleCreateTask(e)}>
              <input
                type="text"
                placeholder={`Add a task to ${activeProject.name}...`}
                value={newTaskTitle}
                onChange={(e) => setNewTaskTitle(e.target.value)}
              />
              <button type="submit" className="primary-btn">
                Create Task
              </button>
            </form>
          )}

          {createFeedback && (
            <div className={`banner banner-${createFeedback.kind}`}>
              <strong>
                HTTP {createFeedback.status}
                {createFeedback.sqlstate ? ` · SQLSTATE ${createFeedback.sqlstate}` : ""}
              </strong>{" "}
              {createFeedback.message}
            </div>
          )}

          {loading ? (
            <div className="empty-box">Loading rows from PostgreSQL...</div>
          ) : tasks.length === 0 ? (
            <div className="empty-box">No tasks visible to {persona.name}.</div>
          ) : (
            <ul className="task-list">
              {tasks.map((task) => {
                const isEditing = editingTaskId === task.id;
                const feedback = taskFeedback[task.id];

                return (
                  <li key={task.id} className="task-card">
                    <div className="task-main">
                      {isEditing ? (
                        <form
                          className="rename-form"
                          onSubmit={(e) => void handleRenameSubmit(e, task.id)}
                        >
                          <input
                            type="text"
                            value={editingTitle}
                            onChange={(e) => setEditingTitle(e.target.value)}
                            aria-label="Task title"
                          />
                          <button type="submit" className="primary-btn">
                            Save Title
                          </button>
                          <button
                            type="button"
                            className="secondary-btn"
                            onClick={() => setEditingTaskId(null)}
                          >
                            Cancel
                          </button>
                        </form>
                      ) : (
                        <div>
                          <div className="task-title-row">
                            <span className={`status-dot status-${task.status}`} />
                            <strong className={task.status === "completed" ? "task-done" : ""}>
                              {task.title}
                            </strong>
                          </div>
                          <div className="task-meta">
                            Status: <code>{task.status}</code>
                            {task.completed_at ? ` · Completed at ${task.completed_at}` : ""}
                          </div>
                        </div>
                      )}

                      {!isEditing && (
                        <div className="task-actions">
                          <button
                            type="button"
                            className="secondary-btn"
                            disabled={task.status === "completed"}
                            onClick={() => void handleCompleteTask(task)}
                          >
                            {task.status === "completed" ? "Completed" : "Complete"}
                          </button>
                          <button
                            type="button"
                            className="secondary-btn"
                            onClick={() => handleStartRename(task)}
                          >
                            Rename
                          </button>
                        </div>
                      )}
                    </div>

                    {feedback && (
                      <div className={`banner banner-${feedback.kind}`}>
                        <strong>
                          HTTP {feedback.status}
                          {feedback.sqlstate ? ` · SQLSTATE ${feedback.sqlstate}` : ""}
                        </strong>{" "}
                        {feedback.message}
                      </div>
                    )}
                  </li>
                );
              })}
            </ul>
          )}
        </main>

        {sqlDrawerOpen && (
          <aside className="sql-drawer" aria-label="Executed SQL log">
            <div className="panel-header">
              <h2>Executed SQL</h2>
              <button
                type="button"
                className="link-btn"
                onClick={() => setSqlTraces([])}
              >
                Clear
              </button>
            </div>
            <p className="muted">
              Stateless Track 1 statements executed on the shared <code>psycopg_pool</code>{" "}
              connection (zero RLS policies, zero <code>set_principal</code> state).
            </p>
            <div className="sql-list">
              {sqlTraces.map((entry) => (
                <article key={entry.id} className="sql-entry">
                  <div className="sql-entry-header">
                    <span className="sql-route">
                      {entry.method} {entry.path}
                    </span>
                    <span
                      className={`status-badge ${
                        entry.status >= 400 ? "status-badge-error" : "status-badge-ok"
                      }`}
                    >
                      {entry.status}
                      {entry.sqlstate ? ` (${entry.sqlstate})` : ""}
                    </span>
                  </div>
                  <pre className="sql-code">
{`-- Mode: ${entry.txMode} | Principal: ${entry.principal}
${entry.sql};`}
                  </pre>
                  {entry.errorMessage && (
                    <div className="sql-error-note">{entry.errorMessage}</div>
                  )}
                </article>
              ))}
            </div>
          </aside>
        )}
      </div>
    </div>
  );
}
