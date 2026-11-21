export function startPwaStatus(callback, enabled) {
  const workerApi = enabled ? navigator.serviceWorker : null;
  const workerUrl = new URL("service-worker.js", document.baseURI);
  let registration;
  let observedWorker;
  let checking = false;
  let failed = false;
  let closed = false;

  function report() {
    if (closed) return;

    const online = navigator.onLine;
    const ready = workerApi?.controller?.state === "activated";
    const waiting = Boolean(registration?.waiting);
    let state = "preparing";
    if (!enabled) state = "development";
    else if (!workerApi) state = "unavailable";
    else if (waiting) state = "waiting";
    else if (failed) state = ready ? "update-failed" : "setup-failed";
    else if (ready && registration?.installing) state = "loading-update";
    else if (ready && checking) state = "checking";
    else if (ready) state = "ready";

    const canCheck = Boolean(workerApi && online && !waiting && !checking && !registration?.installing && (ready || failed));
    callback.invokeMethodAsync("SetBrowserStatus", online, state, canCheck).catch(() => {});
  }

  function onWorkerState() {
    if (observedWorker?.state === "redundant") failed = true;
    report();
  }

  function observeInstallingWorker() {
    observedWorker?.removeEventListener("statechange", onWorkerState);
    observedWorker = registration?.installing;
    if (observedWorker) {
      failed = false;
      observedWorker.addEventListener("statechange", onWorkerState);
    }
    report();
  }

  async function check() {
    if (!workerApi || closed || checking || !navigator.onLine || registration?.waiting || registration?.installing) return;

    failed = false;
    checking = true;
    report();
    try {
      if (registration) {
        await registration.update();
      } else {
        await connect();
      }
    } catch {
      failed = navigator.onLine;
    } finally {
      checking = false;
      report();
    }
  }

  async function connect() {
    const existing = await workerApi.getRegistration(document.baseURI);
    const current = existing ?? await workerApi.register(workerUrl, { updateViaCache: "none" });
    if (closed) return;

    registration = current;
    registration.addEventListener("updatefound", observeInstallingWorker);
    observeInstallingWorker();
  }

  function onControllerChange() {
    failed = false;
    report();
  }

  function onOnline() {
    report();
    void check();
  }

  window.addEventListener("online", onOnline);
  window.addEventListener("offline", report);
  workerApi?.addEventListener("controllerchange", onControllerChange);
  report();
  if (workerApi) {
    connect().catch(() => {
      failed = true;
      report();
    });
  }

  return {
    check,
    close() {
      closed = true;
      window.removeEventListener("online", onOnline);
      window.removeEventListener("offline", report);
      workerApi?.removeEventListener("controllerchange", onControllerChange);
      registration?.removeEventListener("updatefound", observeInstallingWorker);
      observedWorker?.removeEventListener("statechange", onWorkerState);
    },
  };
}
