// Pending copies are tab-local. The Host acknowledges each version after its atomic write.
const storyRecovery = { ready: false, dirty: false, busy: false, queued: false, id: null, base: null,
  pending: null, attempted: null, timer: null };
const storyRecoveryKey = "ar.story-editor.recovery.v1";

function openStoryJournal() {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open("ar-story-editor-recovery", 1);
    request.onupgradeneeded = () => request.result.createObjectStore("pending");
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
    request.onblocked = () => reject(new Error("Recovery database is busy."));
  });
}

function readStoryJournal(db, id) {
  return new Promise((resolve, reject) => {
    const request = db.transaction("pending").objectStore("pending").get(id);
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

function recoveryStatus(message) { document.getElementById("story-recovery-status").textContent = message; }

function captureStoryState() {
  const e = storyEditor.elements, draft = e["story-document"];
  return { schema: 1, document: draft.value, revision: storyEditor.revision, instruction: e["story-instruction"].value,
    name: e["story-file-name"].value, file: storyEditor.fileSource, undo: storyEditor.undo, review: storyEditor.review ?? null,
    proposal: storyEditor.proposal, replacement: storyEditor.proposal ? e["story-replacement"].value : null,
    modelLabel: storyEditor.proposal ? e["story-proposal-model"].textContent : null,
    ignored: [...storyEditor.ignoredWords], highlighted: storyEditor.highlightedWord, mode: storyEditor.mode,
    common: e["story-ignore-common"].checked, distance: document.getElementById("story-repetition-distance").value,
    repetitions: !e["story-repetition-panel"].hidden, selection: [draft.selectionStart, draft.selectionEnd],
    selectedModel: elements.modelSelector.value, thinking: elements.thinkingSelector.value,
    editingProposal: Boolean(storyEditor.proposal && !e["story-replacement"].hidden),
    controlsHidden: document.getElementById("story-controls").hidden,
    open: toolWorkspace.open.has("story-editor"), active: toolWorkspace.active === "story-editor",
    fullscreen: document.getElementById("story-fullscreen").open, comparison: e["story-comparison"].open };
}

async function restoreStoryState(s) {
  if (s?.schema !== 1 || typeof s.document !== "string") throw new Error("Unsupported editor recovery copy.");
  const e = storyEditor.elements, draft = e["story-document"];
  draft.value = s.document;
  storyEditor.revision = s.revision ?? 0;
  e["story-instruction"].value = s.instruction ?? "";
  e["story-file-name"].value = s.name ?? "story.md";
  storyEditor.fileSource = s.file ?? null;
  storyEditor.review = s.review ?? null;
  storyEditor.undo = s.undo ?? null;
  storyEditor.ignoredWords = new Set(s.ignored ?? []);
  storyEditor.highlightedWord = s.highlighted ?? null;
  e["story-ignore-common"].checked = s.common ?? true;
  document.getElementById("story-repetition-distance").value = s.distance ?? "50";
  e["story-repetition-panel"].hidden = !s.repetitions;
  if (s.open) {
    state.specialist = "rpg-storytelling";
    renderSpecialistControl();
    document.getElementById("open-story-editor").click();
    if (s.selectedModel && elements.modelSelector.value !== s.selectedModel
      && [...elements.modelSelector.options].some(option => option.value === s.selectedModel)) {
      elements.modelSelector.value = s.selectedModel;
      await handleModelSelectionChange();
    }
    if ([...elements.thinkingSelector.options].some(option => option.value === s.thinking))
      elements.thinkingSelector.value = s.thinking;
    if (!s.active) selectToolWorkspaceTab("chat");
    if (s.fullscreen) setStoryFullscreen(true);
  }
  if (s.controlsHidden && !document.getElementById("story-controls").hidden)
    document.getElementById("story-controls-toggle").click();
  if (s.mode === "view") setStoryDisplayMode("view");
  if (s.selection) draft.setSelectionRange(...s.selection);
  if (s.proposal) {
    storyEditor.proposal = s.proposal;
    e["story-proposal-model"].textContent = s.modelLabel ?? "";
    renderStoryAlternatives(s.proposal.alternatives ?? [], s.replacement ?? "");
    if (s.editingProposal) setStoryProposalEditing(true);
    if (s.comparison && s.open) e["story-comparison"].showModal();
  }
  renderStoryIgnoredWords(); updateStorySelection(); updateStoryProposalControls(); updateStoryFileState();
  if (s.repetitions) void renderStoryRepetitions();
  if (storyEditor.review) void paintStoryReview();
}

function writeStoryJournal(immediate = false) {
  const r = storyRecovery;
  const record = { id: r.id, base: r.base, attempted: r.attempted, pending: r.pending,
    confirmed: r.pending ? undefined : r.confirmed };
  const fallback = () => {
    try { sessionStorage.setItem(storyRecoveryKey, JSON.stringify(record)); return true; }
    catch { recoveryStatus("Browser recovery storage unavailable. Waiting for the Host copy."); return false; }
  };
  if (!r.db && !r.databaseAttempted) {
    r.databaseAttempted = true;
    void openStoryJournal().then(db => { r.db = db; writeStoryJournal(); }).catch(() => {});
  }
  if (!r.db || immediate) return fallback();
  try {
    sessionStorage.setItem(storyRecoveryKey, JSON.stringify({ id: r.id, base: r.base }));
    const tx = r.db.transaction("pending", "readwrite");
    tx.objectStore("pending").put(record, r.id);
    tx.onabort = () => {
      if (record.id === r.id && record.pending === r.pending) fallback();
    };
    return true;
  } catch { return fallback(); }
}

function capturePendingStory() {
  const r = storyRecovery;
  r.queued = false;
  if (!r.ready || !r.dirty) return;
  r.id ??= crypto.randomUUID();
  r.pending = { version: crypto.randomUUID(), state: captureStoryState() };
  r.dirty = false;
  if (writeStoryJournal()) recoveryStatus("Saving recovery copy…");
  if (!r.busy && !r.timer) r.timer = setTimeout(sendStoryRecovery, 220);
}

function scheduleStoryRecovery() {
  const r = storyRecovery;
  if (!r.ready) return;
  r.dirty = true;
  if (!r.queued) { r.queued = true; queueMicrotask(capturePendingStory); }
}

async function sendStoryRecovery() {
  const r = storyRecovery;
  clearTimeout(r.timer); r.timer = null;
  if (!r.pending || r.busy) return;
  r.busy = true;
  const copy = r.pending, path = "/api/story-editor/recovery/" + r.id;
  let delay = 0, retry = true;
  try {
    const previousAttempt = r.attempted;
    r.attempted = copy.version;
    writeStoryJournal();
    const response = await fetch(path, { method: "PUT", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ baseVersion: r.base, ...copy }) });
    if (response.status === 409) {
      const remote = await fetchJson(path);
      if (remote.version === previousAttempt || remote.version === copy.version) r.base = remote.version;
      else { r.id = crypto.randomUUID(); r.base = null; } // A duplicated tab keeps its own draft.
    } else {
      if (!response.ok) {
        if (response.status >= 400 && response.status < 500) {
          retry = false;
          recoveryStatus(`Recovery copy rejected (HTTP ${response.status}). Export the draft or edit and save again.`);
          return;
        }
        throw new Error("Recovery write failed.");
      }
      r.base = copy.version;
      r.confirmed = copy.state;
      if (r.pending.version === copy.version) r.pending = null;
      if (!r.pending) recoveryStatus("Recovery copy saved");
    }
    r.attempted = null;
    writeStoryJournal();
  } catch {
    delay = 2000;
    recoveryStatus("Recovery pending · retrying");
  } finally {
    r.busy = false;
    if (r.pending && (retry || r.pending.version !== copy.version)) r.timer = setTimeout(sendStoryRecovery, delay);
  }
}

async function initializeStoryRecovery() {
  const r = storyRecovery;
  try {
    let saved = JSON.parse(sessionStorage.getItem(storyRecoveryKey) ?? "null");
    if (saved?.id && /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/i.test(saved.id)) {
      r.databaseAttempted = true;
      try { r.db = await openStoryJournal(); } catch { /* Use the tab journal or the Host copy. */ }
      if (!saved.pending && r.db) {
        try { saved = await readStoryJournal(r.db, saved.id) ?? saved; } catch { /* Use the Host copy. */ }
      }
      Object.assign(r, { id: saved.id, base: saved.base, attempted: saved.attempted, pending: saved.pending });
      if (r.pending) await restoreStoryState(r.pending.state);
      else {
        try {
          const response = await fetch("/api/story-editor/recovery/" + r.id, { cache: "no-store" });
          if (!response.ok) throw new Error("Host recovery copy unavailable.");
          const remote = response.status === 204 ? null : await response.json();
          r.confirmed = remote?.state ?? saved.confirmed;
          r.base = remote?.version ?? null;
        } catch (error) {
          if (!saved.confirmed) throw error;
          r.confirmed = saved.confirmed;
        }
        if (r.confirmed) { await restoreStoryState(r.confirmed); recoveryStatus("Recovery copy restored"); }
      }
    }
  } catch (error) { recoveryStatus(error.message); }
  r.ready = true;
  const touch = event => {
    if (event.target.closest?.("#story-editor, #story-comparison, #open-story-editor, #story-tool-tab")
      || toolWorkspace.open.has("story-editor") && (event.target.id === "chat-tab"
        || event.target === elements.modelSelector || event.target === elements.thinkingSelector)) scheduleStoryRecovery();
  };
  for (const type of ["input", "change", "click", "select"]) document.addEventListener(type, touch, true);
  window.addEventListener("pagehide", () => {
    capturePendingStory();
    // An immediate F5 may close the page before its last IndexedDB transaction commits.
    if (r.pending) writeStoryJournal(true);
  });
  if (r.pending) void sendStoryRecovery();
}
