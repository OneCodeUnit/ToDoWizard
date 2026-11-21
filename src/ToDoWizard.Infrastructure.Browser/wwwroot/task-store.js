const databaseName = "ToDoWizard";
const schemaVersion = 2;
const changeKey = "ToDoWizard:local-change";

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
  return transaction(db, ["lists", "tasks", "settings"], "readonly", (tx, finish) => {
    const lists = tx.objectStore("lists").getAll();
    const tasks = tx.objectStore("tasks").getAll();
    const theme = tx.objectStore("settings").get("theme");
    theme.onsuccess = () => finish({ lists: lists.result, tasks: tasks.result, theme: theme.result ?? "system" });
  });
}

function writeChange(db, store, id, value, expectedRevision, operationId) {
  return transaction(db, ["lists", "tasks", "outbox", "syncState"], "readwrite", (tx, finish, abort) => {
    const records = tx.objectStore(store);
    const state = tx.objectStore("syncState");
    const current = records.get(id);
    const list = store === "tasks" && value ? tx.objectStore("lists").getKey(value.listId) : null;
    const listSize = store === "lists" && !value ? tx.objectStore("tasks").index("byList").count(id) : null;
    const counter = state.get("localRevision");

    // Requests on this transaction run in order. Queue the writes while its last read is active.
    counter.onsuccess = () => {
      const before = current.result;
      if ((before?.revision ?? null) !== expectedRevision || (!before && !value)) {
        abort("Conflict");
        return;
      }
      if (list && list.result === undefined) {
        abort("ListMissing");
        return;
      }
      if (listSize?.result > 0) {
        abort("ListNotEmpty");
        return;
      }

      try {
        const revision = (counter.result ?? 0) + 1;
        if (value) {
          records.put({ id, value, revision });
        } else {
          records.delete(id);
        }
        tx.objectStore("outbox").add({
          id: operationId,
          revision,
          store,
          entityId: id,
          before: before?.value ?? null,
          after: value,
        });
        state.put(revision, "localRevision");
        finish(revision);
      } catch (error) {
        abort(error);
      }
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

  function close(error = "Unavailable") {
    closed = error;
    db.close();
    channel?.close();
    window.removeEventListener("storage", onStorage);
    document.removeEventListener("visibilitychange", onVisibility);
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
    write: (store, id, value, expectedRevision, operationId) =>
      run(() => writeChange(db, store, id, value, expectedRevision, operationId), true),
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
