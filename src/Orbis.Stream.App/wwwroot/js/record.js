// Orbis Stream — local recording page orchestration: opens the save destination dialog on
// every recording request, starts/stops local MP4 recording, and polls elapsed time and file size.
(() => {
  const root = document.querySelector("[data-record-root]");
  if (!root) return;

  const composer = root.querySelector("[data-composer]");
  const composerStartButton = root.querySelector("[data-composer-start]");
  const banner = root.querySelector("[data-record-banner]");
  const elapsedNode = root.querySelector("[data-record-elapsed]");
  const sizeNode = root.querySelector("[data-record-size]");
  const formatNode = root.querySelector("[data-record-format]");
  const outputNode = root.querySelector("[data-record-output]");
  const stopButton = root.querySelector("[data-record-stop]");
  const stopLabel = root.querySelector("[data-record-stop-label]");
  const feedback = root.querySelector("[data-record-feedback]");
  const feedbackIcon = root.querySelector("[data-record-feedback-icon]");
  const feedbackText = root.querySelector("[data-record-feedback-text]");
  const feedbackDismiss = root.querySelector("[data-record-feedback-dismiss]");

  const dialog = document.getElementById("record-save-dialog");
  const form = dialog?.querySelector("[data-record-form]");
  const folderInput = form?.querySelector('input[name="outputFolder"]');
  const fileNameInput = form?.querySelector('input[name="fileName"]');
  const frameRateSelect = form?.querySelector('select[name="frameRate"]');
  const defaultFolderButton = form?.querySelector("[data-record-default-folder]");
  const confirmButton = form?.querySelector("[data-record-confirm]");
  const sayHere = dialog?.querySelector("[data-say-here]");

  const defaultFolder = root.dataset.defaultFolder || folderInput?.dataset.defaultFolder || "";
  let pendingScene = null;
  let pollTimer = 0;
  let wasRecording = root.dataset.recordActive === "1";

  const formatElapsed = ms => {
    const total = Math.max(0, Math.floor(ms / 1000));
    const pad = value => String(value).padStart(2, "0");
    const hours = Math.floor(total / 3600);
    return hours >= 1
      ? `${hours}:${pad(Math.floor((total % 3600) / 60))}:${pad(total % 60)}`
      : `${Math.floor(total / 60)}:${pad(total % 60)}`;
  };

  const formatBytes = bytes => {
    const value = Math.max(0, Number(bytes) || 0);
    if (value < 1024) return `${value} B`;
    if (value < 1048576) return `${(value / 1024).toFixed(1)} KB`;
    if (value < 1073741824) return `${(value / 1048576).toFixed(1)} MB`;
    return `${(value / 1073741824).toFixed(2)} GB`;
  };

  const setComposerBusy = busy => {
    composer?.dispatchEvent(new CustomEvent("orbis:record-busy", { detail: { busy } }));
    if (composerStartButton) composerStartButton.disabled = busy;
  };

  const syncSidebarDot = recording => {
    const navLink = document.querySelector('.nav-main a[href="/orbis/mainRecord"]');
    if (!navLink) return;
    let dot = navLink.querySelector(".nav-record-dot");
    if (recording && !dot) {
      dot = document.createElement("span");
      dot.className = "nav-record-dot";
      dot.setAttribute("aria-hidden", "true");
      navLink.append(dot);
    } else if (!recording && dot) {
      dot.remove();
    }
  };

  const clearModalError = () => {
    if (!sayHere) return;
    for (const bar of sayHere.querySelectorAll(".infobar")) bar.remove();
  };

  const showModalError = message => {
    if (!sayHere) return;
    clearModalError();
    const bar = document.createElement("div");
    bar.className = "infobar error";
    bar.setAttribute("role", "alert");
    const icon = document.createElement("i");
    icon.className = "icon";
    icon.textContent = "\uEA39";
    const body = document.createElement("p");
    const strong = document.createElement("strong");
    strong.textContent = root.dataset.wKo || "";
    body.append(strong, " ", message);
    bar.append(icon, body);
    sayHere.prepend(bar);
  };

  const showFeedback = (kind, message) => {
    if (!feedback || !feedbackText || !feedbackIcon) return;
    feedback.classList.remove("is-success", "is-error");
    feedback.classList.add(kind === "error" ? "is-error" : "is-success");
    feedbackIcon.textContent = kind === "error" ? "\uEA39" : "\uE73E";
    feedbackText.textContent = message;
    feedback.hidden = false;
  };

  const errorMessageOf = (payload, fallback) =>
    payload?.message || Object.values(payload || {}).find(value => typeof value === "string") || fallback;

  const stopPolling = () => {
    if (!pollTimer) return;
    clearInterval(pollTimer);
    pollTimer = 0;
  };

  const pollStatus = async () => {
    try {
      const response = await fetch("/recording/status", { cache: "no-store" });
      if (!response.ok) return;
      const state = await response.json();
      paintState(state);
    } catch {
      // Transient fetch error; keep polling on the next tick.
    }
  };

  const startPolling = () => {
    if (pollTimer) return;
    pollTimer = setInterval(pollStatus, 1000);
  };

  const paintState = state => {
    if (!state) return;

    if (state.isRecording) {
      wasRecording = true;
      if (banner) banner.hidden = false;
      if (elapsedNode) elapsedNode.textContent = formatElapsed(state.elapsedMilliseconds);
      if (sizeNode) sizeNode.textContent = formatBytes(state.fileSizeBytes);
      if (formatNode) formatNode.textContent = `${state.width}×${state.height} · ${state.frameRate} fps`;
      if (outputNode) {
        outputNode.textContent = state.outputPath || "";
        outputNode.title = state.outputPath || "";
      }
      setComposerBusy(true);
      syncSidebarDot(true);
      startPolling();
      return;
    }

    const finishedNow = wasRecording;
    wasRecording = false;
    stopPolling();
    if (banner) banner.hidden = true;
    setComposerBusy(false);
    syncSidebarDot(false);

    if (stopButton) stopButton.disabled = false;
    if (stopLabel) stopLabel.textContent = root.dataset.wStop || "";

    if (finishedNow) {
      if (state.lastError) {
        showFeedback("error", (root.dataset.wFailed || "{0}").replace("{0}", state.lastError));
      } else if (state.lastSavedPath) {
        showFeedback("success", (root.dataset.wSaved || "{0}").replace("{0}", state.lastSavedPath));
      }
    }
  };

  root.addEventListener("orbis:record-request", event => {
    if (wasRecording) return;
    pendingScene = event.detail?.scene || null;
    if (!pendingScene || !dialog || !folderInput) return;

    // Reset to the default folder on every recording so the user actively confirms or picks a path each time.
    folderInput.value = defaultFolder;
    if (fileNameInput) fileNameInput.value = (pendingScene.name || "").trim();
    clearModalError();
    if (!dialog.open) dialog.showModal();
  });

  defaultFolderButton?.addEventListener("click", () => {
    if (folderInput) folderInput.value = defaultFolder;
  });

  dialog?.querySelectorAll("[data-record-close]").forEach(btn => {
    btn.addEventListener("click", () => {
      if (dialog.open) dialog.close();
    });
  });

  feedbackDismiss?.addEventListener("click", () => {
    if (feedback) feedback.hidden = true;
  });

  form?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!pendingScene || !folderInput) return;
    clearModalError();
    if (!form.reportValidity()) return;

    if (dialog) dialog.dataset.busy = "1";
    if (confirmButton) confirmButton.disabled = true;

    try {
      const response = await fetch("/recording/start", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          name: pendingScene.name || "",
          width: pendingScene.width || 1920,
          height: pendingScene.height || 1080,
          frameRate: Number(frameRateSelect?.value || 30),
          outputFolder: folderInput.value.trim(),
          fileName: fileNameInput?.value.trim() || null,
          items: pendingScene.items || []
        })
      });
      const payload = await response.json().catch(() => ({}));
      if (!response.ok) {
        showModalError(errorMessageOf(payload, root.dataset.wKo || response.statusText));
        return;
      }

      if (feedback) feedback.hidden = true;
      if (dialog?.open) dialog.close();
      paintState(payload.recording);
    } catch {
      showModalError(root.dataset.wKo || "Error");
    } finally {
      if (dialog) delete dialog.dataset.busy;
      if (confirmButton) confirmButton.disabled = false;
    }
  });

  stopButton?.addEventListener("click", async () => {
    stopButton.disabled = true;
    if (stopLabel) stopLabel.textContent = root.dataset.wStopping || "";

    try {
      const response = await fetch("/recording/stop", { method: "POST" });
      const payload = await response.json().catch(() => ({}));
      if (payload?.recording) {
        paintState(payload.recording);
      } else {
        wasRecording = false;
        stopPolling();
        if (banner) banner.hidden = true;
        setComposerBusy(false);
        syncSidebarDot(false);
      }

      if (!response.ok) {
        showFeedback("error", (root.dataset.wFailed || "{0}").replace("{0}", errorMessageOf(payload, root.dataset.wKo || response.statusText)));
      }
    } catch {
      if (stopButton) stopButton.disabled = false;
      if (stopLabel) stopLabel.textContent = root.dataset.wStop || "";
      showFeedback("error", (root.dataset.wFailed || "{0}").replace("{0}", root.dataset.wKo || "Error"));
    }
  });

  if (wasRecording) {
    setComposerBusy(true);
    startPolling();
  }
})();
