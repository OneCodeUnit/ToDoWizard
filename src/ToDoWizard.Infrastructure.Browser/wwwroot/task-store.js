const databaseName = "ToDoWizard";
// Version 4 closes older tabs before they can write rows containing recurrence fields.
const schemaVersion = 4;
const changeKey = "ToDoWizard:local-change";
const workspaceStores = ["lists", "tasks", "settings"];
const syncStores = [...workspaceStores, "outbox", "appliedOperations", "syncState"];
const localProfile = { token: 0 };
const scopeOf = (profile) => profile.vaultId ?? "";
const scopedKey = (scope, id) => scope ? `${scope}/${id}` : id;
const scopedRows = (tx, store, scope) => tx.objectStore(store).index("byScope").getAll(scope);

function openDatabase() {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open(databaseName, schemaVersion);
    let blocked = false;

    request.onupgradeneeded = ({ oldVersion }) => {
      const db = request.result;
      if (oldVersion < 1) {
        for (const store of ["lists", "tasks", "outbox", "appliedOperations"]) {
          db.createObjectStore(store, { keyPath: "id" });
        }
        db.createObjectStore("settings");
        db.createObjectStore("syncState");
      }
      if (oldVersion < 2) {
        request.transaction.objectStore("tasks").createIndex("byList", "value.listId");
        request.transaction.objectStore("outbox").createIndex("byRevision", "revision", { unique: true });
      }
      if (oldVersion < 3) {
        for (const name of ["lists", "tasks", "outbox", "appliedOperations"]) {
          const store = request.transaction.objectStore(name);
          store.createIndex("byScope", "scope");
          const scan = store.openCursor();
          scan.onsuccess = () => {
            const cursor = scan.result;
            if (!cursor) return;
            cursor.update({ ...cursor.value, scope: "" });
            cursor.continue();
          };
        }
        request.transaction.objectStore("tasks").createIndex("byScopeList", ["scope", "value.listId"]);
      }
    };
    request.onblocked = () => {
      blocked = true;
      reject(new DOMException("Another tab is using the old schema.", "VersionError"));
    };
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      if (blocked) {
        request.result.close();
      } else {
        resolve(request.result);
      }
    };
  });
}

function transaction(db, stores, mode, enqueue) {
  return new Promise((resolve, reject) => {
    const tx = db.transaction(stores, mode);
    let value;
    let reason;
    tx.oncomplete = () => resolve(value);
    tx.onabort = () => reject(reason ?? tx.error);

    const finish = (result) => { value = result; };
    const abort = (error) => {
      reason = error;
      tx.abort();
    };
    enqueue(tx, finish, abort);
  });
}

function loadWorkspace(db) {
  return transaction(db, workspaceStores, "readonly", (tx, finish) => {
    const settings = tx.objectStore("settings");
    const theme = settings.get("theme");
    const active = settings.get("profile");
    active.onsuccess = () => {
      const profile = active.result ?? localProfile;
      const scope = scopeOf(profile);
      const lists = scopedRows(tx, "lists", scope);
      const tasks = scopedRows(tx, "tasks", scope);
      tasks.onsuccess = () => finish({
        lists: lists.result, tasks: tasks.result, theme: theme.result ?? "system",
        profileToken: profile.token, isSyncedProfile: !!scope,
      });
    };
  });
}

function withProfile(tx, token, abort, read) {
  const active = tx.objectStore("settings").get("profile");
  active.onsuccess = () => {
    const profile = active.result ?? localProfile;
    if (profile.token !== token) abort("Conflict");
    else read(profile);
  };
}

function writeChange(db, store, id, value, expectedRevision, operationId, token, restore, next) {
  return transaction(db, [...workspaceStores, "outbox", "syncState"], "readwrite", (tx, finish, abort) => {
    withProfile(tx, token, abort, (profile) => {
      const scope = scopeOf(profile);
      const key = scopedKey(scope, id);
      const records = tx.objectStore(store);
      const state = tx.objectStore("syncState");
      const current = records.get(key);
      const list = store === "tasks" && value ? tx.objectStore("lists").getKey(scopedKey(scope, value.listId)) : null;
      const listSize = store === "lists" && !value ? tx.objectStore("tasks").index("byScopeList").count([scope, id]) : null;
      const nextKey = next ? scopedKey(scope, next.id) : null;
      const existingNext = nextKey ? records.getKey(nextKey) : null;
      const counter = state.get("localRevision");

      counter.onsuccess = () => {
        const before = current.result;
        if ((before?.revision ?? null) !== expectedRevision || (!before && !value)) {
          abort("Conflict");
          return;
        }
        if (list && list.result === undefined && before?.value.listId !== value.listId && !(restore && scope)) {
          abort("ListMissing");
          return;
        }
        if (listSize?.result > 0) {
          abort("ListNotEmpty");
          return;
        }

        try {
          const revision = (counter.result ?? 0) + 1;
          const outbox = tx.objectStore("outbox");
          if (value) records.put({ id: key, scope, value, revision, alternateNotes: before?.alternateNotes });
          else records.delete(key);
          outbox.add({
            id: operationId, scope, revision, store, entityId: id, before: before?.value ?? null, after: value,
          });
          let lastRevision = revision;
          if (next && existingNext.result === undefined) {
            lastRevision++;
            records.add({ id: nextKey, scope, value: next, revision: lastRevision });
            outbox.add({
              id: crypto.randomUUID(), scope, revision: lastRevision, store, entityId: next.id, before: null, after: next,
            });
          }
          state.put(lastRevision, "localRevision");
          finish(revision);
        } catch (error) {
          abort(error);
        }
      };
    });
  });
}

function selectProfile(db, token, selection, importGuest, seed) {
  return transaction(db, syncStores, "readwrite", (tx, finish, abort) => {
    withProfile(tx, token, abort, (current) => {
      const sameProfile = selection?.vaultId && selection.vaultId === current.vaultId && selection.deviceId === current.deviceId;
      const profile = { ...selection, token: sameProfile ? current.token : current.token + 1 };
      const state = tx.objectStore("syncState");
      const settings = tx.objectStore("settings");
      if (!profile.vaultId) {
        settings.put(profile, "profile");
        finish(profile);
        return;
      }

      const scope = profile.vaultId;
      const existing = state.get(`profile:${scope}`);
      const lists = importGuest ? scopedRows(tx, "lists", "") : null;
      const tasks = importGuest ? scopedRows(tx, "tasks", "") : null;
      const counter = state.get("localRevision");
      counter.onsuccess = () => {
        try {
          let revision = counter.result ?? 0;
          if (seed && !existing.result) {
            const operation = seed.operation;
            tx.objectStore("appliedOperations").add({ id: scopedKey(scope, operation.id), scope, operation });
            state.put(seed.journal, `journal:${scope}`);
          }
          if (importGuest && !existing.result) {
            for (const [store, rows] of [["lists", lists.result], ["tasks", tasks.result]]) {
              for (const { value } of rows) {
                tx.objectStore(store).add({ id: scopedKey(scope, value.id), scope, value, revision: ++revision });
                tx.objectStore("outbox").add({
                  id: crypto.randomUUID(), scope, revision, store, entityId: value.id, before: null, after: value,
                });
              }
            }
          }
          state.put(true, `profile:${scope}`);
          state.put(revision, "localRevision");
          state.delete(`bootstrap:${scope}`);
          settings.put(profile, "profile");
          finish(profile);
        } catch (error) {
          abort(error);
        }
      };
    });
  });
}

function syncSnapshot(db, token) {
  return transaction(db, syncStores, "readonly", (tx, finish, abort) => {
    withProfile(tx, token, abort, (profile) => {
      const scope = scopeOf(profile);
      const state = tx.objectStore("syncState");
      const pending = scopedRows(tx, "outbox", scope);
      const operations = scopedRows(tx, "appliedOperations", scope);
      const journal = state.get(`journal:${scope}`);
      const stamp = state.get("localRevision");
      stamp.onsuccess = () => finish({
        stamp: stamp.result ?? 0,
        journal: journal.result ?? { cursor: "0" },
        pending: pending.result.sort((a, b) => a.revision - b.revision),
        operations: operations.result.map((row) => row.operation),
      });
    });
  });
}

function commitSync(db, token, stamp, update) {
  return transaction(db, syncStores, "readwrite", (tx, finish, abort) => {
    withProfile(tx, token, abort, (profile) => {
      const scope = scopeOf(profile);
      const state = tx.objectStore("syncState");
      const counter = state.get("localRevision");
      counter.onsuccess = () => {
        if ((counter.result ?? 0) !== stamp) {
          abort("Conflict");
          return;
        }
        try {
          let revision = stamp + 1;
          for (const operation of update.operations) {
            tx.objectStore("appliedOperations").put({ id: scopedKey(scope, operation.id), scope, operation });
          }
          const outbox = tx.objectStore("outbox");
          for (const item of update.prepared) {
            if (item.envelope) outbox.put({ id: item.id, scope, revision: item.revision, envelope: item.envelope });
            else outbox.delete(item.id);
          }
          for (const id of update.confirmed) outbox.delete(id);
          for (const [store, rows] of [["lists", update.lists], ["tasks", update.tasks]]) {
            for (const row of rows) {
              const records = tx.objectStore(store);
              const id = scopedKey(scope, row.id);
              if (row.value) records.put({ ...row, id, scope, revision: ++revision });
              else records.delete(id);
            }
          }
          state.put(update.journal, `journal:${scope}`);
          state.put(revision, "localRevision");
          finish(true);
        } catch (error) {
          abort(error);
        }
      };
    });
  });
}

function getOrCreate(db, key, value) {
  return transaction(db, ["syncState"], value === null ? "readonly" : "readwrite", (tx, finish) => {
    const state = tx.objectStore("syncState");
    const item = state.get(key);
    item.onsuccess = () => {
      if (item.result === undefined && value !== null) state.add(value, key);
      finish(item.result ?? value);
    };
  });
}

function errorCode(error) {
  if (typeof error === "string") return error;
  if (error?.name === "QuotaExceededError") return "QuotaExceeded";
  if (error?.name === "VersionError") return "UpgradeRequired";
  return "Unavailable";
}

export async function openTaskStore(callback) {
  let db;
  try {
    db = await openDatabase();
  } catch (error) {
    throw new Error(errorCode(error));
  }

  let channel;
  try {
    channel = new BroadcastChannel(changeKey);
  } catch {
    // The storage event below also works on browsers without BroadcastChannel.
  }

  let closed;
  const notify = (requiresReload = false) =>
    callback.invokeMethodAsync("NotifyChanged", requiresReload).catch(() => {});
  const onStorage = (event) => { if (event.key === changeKey) notify(); };
  const onVisibility = () => { if (document.visibilityState === "visible") notify(); };
  if (channel) channel.onmessage = () => notify();
  window.addEventListener("storage", onStorage);
  document.addEventListener("visibilitychange", onVisibility);
  window.addEventListener("online", onVisibility);
  window.addEventListener("offline", onVisibility);

  function close(error = "Unavailable") {
    closed = error;
    db.close();
    channel?.close();
    window.removeEventListener("storage", onStorage);
    document.removeEventListener("visibilitychange", onVisibility);
    window.removeEventListener("online", onVisibility);
    window.removeEventListener("offline", onVisibility);
  }

  db.onversionchange = () => {
    close("UpgradeRequired");
    notify(true);
  };
  db.onclose = () => {
    close();
    notify();
  };

  function broadcast() {
    try {
      if (channel) {
        channel.postMessage(null);
      } else {
        localStorage.setItem(changeKey, crypto.randomUUID());
      }
    } catch {
      // A notification failure cannot roll back a committed change.
    }
  }

  async function run(action, changed = false) {
    if (closed) return { error: closed };
    try {
      const value = await action();
      if (changed) broadcast();
      return { value };
    } catch (error) {
      return { error: errorCode(error) };
    }
  }

  return {
    load: () => run(() => loadWorkspace(db)),
    write: (store, id, value, expectedRevision, operationId, token = 0, restore = false, next = null) =>
      run(() => writeChange(db, store, id, value, expectedRevision, operationId, token, restore, next), true),
    profile: () => run(() => transaction(db, ["settings", "outbox"], "readonly", (tx, finish) => {
      const request = tx.objectStore("settings").get("profile");
      request.onsuccess = () => {
        const profile = request.result ?? localProfile;
        if (!profile.vaultId) {
          finish(profile);
          return;
        }
        const count = tx.objectStore("outbox").index("byScope").count(profile.vaultId);
        count.onsuccess = () => finish({ ...profile, pending: count.result });
      };
    })),
    selectProfile: (token, selection, importGuest, seed) => run(() => selectProfile(db, token, selection, importGuest, seed), true),
    device: () => run(() => getOrCreate(db, "device", crypto.randomUUID())),
    online: () => run(() => navigator.onLine),
    hasVaultProfile: (vaultId) => run(() => getOrCreate(db, `profile:${vaultId}`, null)),
    bootstrap: (vaultId, value) => run(() => getOrCreate(db, `bootstrap:${vaultId}`, value)),
    syncSnapshot: (token) => run(() => syncSnapshot(db, token)),
    commitSync: (token, stamp, update) => run(() => commitSync(db, token, stamp, update), true),
    saveTheme: (theme) => run(() => transaction(db, ["settings"], "readwrite", (tx, finish) => {
      tx.objectStore("settings").put(theme, "theme");
      finish(true);
    }), true),
    requestPersistence: async () => {
      try {
        const storage = navigator.storage;
        const value = await storage?.persisted?.() || await storage?.persist?.();
        return { value: value ?? null };
      } catch {
        return { value: null };
      }
    },
    close,
  };
}
