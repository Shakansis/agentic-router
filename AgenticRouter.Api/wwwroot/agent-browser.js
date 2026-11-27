const agentBrowser = { view: null, owner: null, busy: false, generation: 0, controller: null, inputQueue: Promise.resolve(), text: "", textTimer: null, scroll: 0, scrollTimer: null, lastInput: null, closing: Promise.resolve(), displaySocket: null, displayKey: null, screenshotUrl: null };

function initializeToolMenu() {
  const primary = document.getElementById("new-conversation");
  const group = document.createElement("div");
  group.className = "new-conversation-control";
  primary.before(group);
  group.append(primary);
  const caret = document.createElement("button");
  caret.id = "new-conversation-tools";
  caret.className = "secondary-button";
  caret.type = "button";
  caret.textContent = "▾";
  caret.setAttribute("aria-label", "Open auxiliary tool");
  caret.setAttribute("aria-haspopup", "menu");
  caret.setAttribute("aria-expanded", "false");
  caret.setAttribute("aria-controls", "new-conversation-tool-menu");
  const menu = document.createElement("div");
  menu.id = "new-conversation-tool-menu";
  menu.className = "new-conversation-tool-menu";
  menu.setAttribute("role", "menu");
  menu.hidden = true;
  menu.innerHTML = `<button id="open-agent-browser" type="button" role="menuitem">Agent Browser</button><button id="open-story-tool" type="button" role="menuitem">Storytelling Editor</button>`;
  group.append(caret, menu);
  const close = () => { menu.hidden = true; caret.setAttribute("aria-expanded", "false"); };
  const open = () => {
    menu.querySelector("#open-story-tool").disabled = document.getElementById("specialist-selector").disabled;
    menu.querySelector("#open-agent-browser").disabled = state.conversationTransitioning || state.readOnlyConversation;
    menu.hidden = false;
    caret.setAttribute("aria-expanded", "true");
    menu.querySelector("button:not(:disabled)")?.focus();
  };
  caret.addEventListener("click", () => menu.hidden ? open() : close());
  caret.addEventListener("keydown", event => {
    if (event.key === "ArrowDown") { event.preventDefault(); open(); }
  });
  menu.addEventListener("keydown", event => {
    if (event.key === "Escape") { event.preventDefault(); close(); caret.focus(); }
    if (event.key === "Tab") close();
    if (["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) {
      event.preventDefault();
      const buttons = [...menu.querySelectorAll("button:not(:disabled)")];
      const index = buttons.indexOf(document.activeElement);
      buttons[event.key === "Home" ? 0 : event.key === "End" ? buttons.length - 1
        : (index + (event.key === "ArrowDown" ? 1 : -1) + buttons.length) % buttons.length]?.focus();
    }
  });
  document.addEventListener("pointerdown", event => { if (!group.contains(event.target)) close(); });
  menu.querySelector("#open-agent-browser").addEventListener("click", () => { close(); openAgentBrowser(); });
  menu.querySelector("#open-story-tool").addEventListener("click", () => {
    close();
    const specialist = document.getElementById("specialist-selector");
    specialist.value = "rpg-storytelling";
    specialist.dispatchEvent(new Event("change", { bubbles: true }));
    document.getElementById("open-story-editor").click();
  });
}

function initializeAgentBrowser() {
  const panel = document.createElement("section");
  panel.id = "agent-browser";
  panel.className = "agent-browser";
  panel.setAttribute("role", "tabpanel");
  panel.setAttribute("aria-labelledby", "browser-tool-tab");
  panel.hidden = true;
  panel.innerHTML = `
    <div class="browser-toolbar"><strong>Agent Browser</strong><button id="browser-refresh" type="button" aria-label="Refresh view" title="Refresh view">↻</button><button id="browser-retry" type="button" class="secondary-button">Open browser</button><button id="hide-agent-browser" type="button" aria-label="Hide browser panel" title="Keep browsing in the background">Hide</button><button id="close-agent-browser" type="button" class="icon-button" aria-label="Close Agent Browser">×</button></div>
    <form id="browser-navigation" class="browser-navigation"><button type="button" data-browser-action="back" aria-label="Back">←</button><button type="button" data-browser-action="forward" aria-label="Forward">→</button><button type="button" data-browser-action="reload" aria-label="Reload page">↻</button><input id="browser-address" type="url" aria-label="Browser address" placeholder="https://example.com" required><button type="submit">Go</button></form>
    <div class="browser-controls"><select id="browser-pages" aria-label="Browser page" hidden></select></div>
    <p id="browser-status" class="runtime-note" role="status">Start Agent Browser to navigate.</p>
    <section id="browser-dialog" class="browser-dialog" hidden><p></p><input id="browser-dialog-text" aria-label="Dialog response" hidden><button id="browser-dialog-accept" type="button">Accept dialog</button><button id="browser-dialog-dismiss" type="button">Dismiss dialog</button></section>
    <div class="browser-reading-area"><div class="browser-viewport"><img id="browser-screen" tabindex="0" alt="Browser page. Click and type to interact. Escape returns to the address bar." hidden>
    <span id="browser-agent-pointer" aria-label="Agent mouse pointer" hidden><svg width="22" height="26" viewBox="0 0 22 26" aria-hidden="true"><path d="M2 1L19 16L11 17L7 24Z" fill="white" stroke="#252a35" stroke-width="2"/></svg><small>Agent</small></span></div>
    <textarea id="browser-keyboard" class="browser-keyboard" aria-label="Type in browser page. Escape returns to the address bar." autocomplete="off" autocapitalize="off" spellcheck="false"></textarea></div>`;
  document.getElementById("tool-content").append(panel);
  document.getElementById("browser-tool-tab").addEventListener("click", () => selectToolWorkspaceTab("agent-browser"));
  document.getElementById("hide-agent-browser").addEventListener("click", () => { closeToolWorkspaceTab("agent-browser"); document.getElementById("new-conversation-tools").focus(); });
  document.getElementById("close-agent-browser").addEventListener("click", () => { closeAgentBrowser(); document.getElementById("new-conversation-tools").focus(); });
  document.getElementById("browser-retry").addEventListener("click", openAgentBrowser);
  document.getElementById("browser-navigation").addEventListener("submit", event => {
    event.preventDefault(); browserUserAction({ action: "navigate", url: document.getElementById("browser-address").value });
  });
  panel.querySelectorAll("[data-browser-action]").forEach(button => button.addEventListener("click", () => browserUserAction({ action: button.dataset.browserAction })));
  document.getElementById("browser-refresh").addEventListener("click", () => {
    if (agentBrowser.displaySocket?.readyState >= WebSocket.CLOSING) stopAgentBrowserDisplay();
    browserUserAction({ action: "snapshot" });
  });
  document.getElementById("browser-pages").addEventListener("change", event => browserUserAction({ action: "page", page: Number(event.target.value) }));
  for (const accept of [true, false]) document.getElementById(`browser-dialog-${accept ? "accept" : "dismiss"}`).addEventListener("click", () => browserUserAction({ action: "dialog", accept, text: document.getElementById("browser-dialog-text").value || undefined }));
  const screen = document.getElementById("browser-screen");
  const keyboard = document.getElementById("browser-keyboard");
  new ResizeObserver(scheduleAgentBrowserResize).observe(panel.querySelector(".browser-viewport"));
  screen.addEventListener("click", event => {
    flushBrowserText();
    const rect = screen.getBoundingClientRect();
    keyboard.focus({ preventScroll: true });
    browserUserAction({ action: "click", x: (event.clientX - rect.left) / rect.width * agentBrowser.view.viewportWidth, y: (event.clientY - rect.top) / rect.height * agentBrowser.view.viewportHeight });
  });
  const keydown = event => {
    if (event.isComposing || ["Shift", "Control", "Alt", "Meta", "Dead", "Process", "Unidentified"].includes(event.key)) return;
    const printable = event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey;
    if (event.target === keyboard && (printable || (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "v")) return;
    event.preventDefault();
    flushBrowserText();
    browserUserAction({ action: "press", ...(printable ? { text: event.key } : { key: `${event.ctrlKey || event.metaKey ? "Control+" : ""}${event.altKey ? "Alt+" : ""}${event.shiftKey ? "Shift+" : ""}${event.key === " " ? "Space" : event.key}` }) });
    if (event.key === "Escape") document.getElementById("browser-address").focus();
  };
  screen.addEventListener("keydown", keydown);
  keyboard.addEventListener("keydown", keydown);
  const input = () => {
    agentBrowser.text += keyboard.value;
    keyboard.value = "";
    clearTimeout(agentBrowser.textTimer);
    agentBrowser.textTimer = setTimeout(flushBrowserText, 60);
  };
  keyboard.addEventListener("input", event => { if (!event.isComposing) input(); });
  keyboard.addEventListener("compositionend", input);
  screen.addEventListener("wheel", event => {
    event.preventDefault();
    const pixels = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? agentBrowser.view?.viewportHeight || screen.clientHeight : 1);
    agentBrowser.scroll = Math.max(-2000, Math.min(2000, agentBrowser.scroll + pixels));
    if (agentBrowser.scrollTimer === null) agentBrowser.scrollTimer = setTimeout(flushBrowserScroll, 50);
  }, { passive: false });
  window.addEventListener("pagehide", () => {
    stopAgentBrowserDisplay();
    if (agentBrowser.view) fetch(browserApiUrl(), { method: "DELETE", keepalive: true }).catch(() => {});
  });
  document.addEventListener("visibilitychange", syncAgentBrowserDisplay);
}

function browserApiUrl(suffix = "") {
  return `/api/agent-browser/${encodeURIComponent(agentBrowser.view.id)}${suffix}?browserSessionId=${encodeURIComponent(agentBrowser.owner)}`;
}

function scheduleAgentBrowserResize() {
  clearTimeout(agentBrowser.resizeTimer);
  agentBrowser.resizeTimer = setTimeout(() => {
    const generation = agentBrowser.generation;
    agentBrowser.inputQueue = agentBrowser.inputQueue.then(async () => {
      if (!agentBrowser.view || generation !== agentBrowser.generation || document.getElementById("agent-browser").hidden) return;
      const viewport = document.querySelector(".browser-viewport");
      const width = Math.min(4096, viewport.clientWidth);
      const height = Math.min(4096, viewport.clientHeight);
      if (!width || !height || width === agentBrowser.view.viewportWidth && height === agentBrowser.view.viewportHeight) return;
      document.getElementById("browser-screen").style.pointerEvents = "none";
      const view = await fetchJson(browserApiUrl("/viewport"), { method: "PUT", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ browserSessionId: agentBrowser.owner, width, height }) });
      if (generation === agentBrowser.generation) receiveAgentBrowserView(view);
    }).catch(error => {
      if (generation === agentBrowser.generation) document.getElementById("browser-status").textContent = error.message;
    });
  }, 150);
}

async function openAgentBrowser() {
  if (agentBrowser.busy) return;
  openToolWorkspaceTab("agent-browser");
  agentBrowser.busy = true;
  const generation = ++agentBrowser.generation;
  const owner = state.browserSessionId;
  agentBrowser.controller = new AbortController();
  document.getElementById("browser-status").textContent = "Starting isolated browser…";
  try {
    await agentBrowser.closing;
    if (generation !== agentBrowser.generation) return;
    if (agentBrowser.view) {
      try {
        const existing = await fetchJson(browserApiUrl(), { signal: agentBrowser.controller.signal });
        if (generation === agentBrowser.generation) receiveAgentBrowserView(existing);
        return;
      } catch (error) {
        if (generation !== agentBrowser.generation) return;
        if (error.status !== 404) throw error;
        markAgentBrowserUnavailable(error.message);
      }
    }
    agentBrowser.owner = owner;
    const view = await fetchJson("/api/agent-browser", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ browserSessionId: owner }), signal: agentBrowser.controller.signal });
    if (generation !== agentBrowser.generation) {
      fetch(`/api/agent-browser/${view.id}?browserSessionId=${encodeURIComponent(owner)}`, { method: "DELETE", keepalive: true }).catch(() => {});
      return;
    }
    agentBrowser.view = view;
    receiveAgentBrowserView(view);
  } catch (error) { if (generation === agentBrowser.generation) document.getElementById("browser-status").textContent = error.message; }
  finally { if (generation === agentBrowser.generation) { agentBrowser.busy = false; agentBrowser.controller = null; updateInteractionControls(); } }
}

function closeAgentBrowser() {
  agentBrowser.generation++;
  clearAgentBrowserInput();
  agentBrowser.controller?.abort();
  if (agentBrowser.view) {
    const url = browserApiUrl();
    agentBrowser.closing = agentBrowser.closing.then(() => fetch(url, { method: "DELETE", keepalive: true })).catch(() => {});
  }
  agentBrowser.view = null;
  agentBrowser.busy = false;
  clearAgentBrowserScreenshot();
  closeToolWorkspaceTab("agent-browser");
  updateInteractionControls();
}

function clearAgentBrowserInput() {
  clearTimeout(agentBrowser.textTimer);
  clearTimeout(agentBrowser.scrollTimer);
  agentBrowser.text = "";
  agentBrowser.scroll = 0;
  agentBrowser.inputQueue = Promise.resolve();
  agentBrowser.lastInput = null;
  agentBrowser.textTimer = null;
  agentBrowser.scrollTimer = null;
  document.getElementById("browser-keyboard").value = "";
  document.getElementById("browser-dialog-text").value = "";
}

function markAgentBrowserUnavailable(message) {
  clearAgentBrowserInput();
  agentBrowser.view = null;
  document.getElementById("browser-retry").hidden = false;
  document.getElementById("browser-status").textContent = message;
  clearAgentBrowserScreenshot();
  document.getElementById("browser-dialog").hidden = true;
  updateInteractionControls();
}

async function refreshAgentBrowserAvailability() {
  if (!agentBrowser.view) return;
  const generation = agentBrowser.generation;
  try {
    const view = await fetchJson(browserApiUrl());
    if (generation === agentBrowser.generation && view.revision > (agentBrowser.view?.revision ?? 0)) receiveAgentBrowserView(view);
  }
  catch (error) {
    if (generation === agentBrowser.generation && error.status === 404) markAgentBrowserUnavailable(error.message);
  }
}

function flushBrowserText() {
  clearTimeout(agentBrowser.textTimer);
  const text = agentBrowser.text;
  agentBrowser.text = "";
  if (text) browserUserAction({ action: "press", text });
}

async function flushBrowserScroll() {
  const generation = agentBrowser.generation;
  const deltaY = agentBrowser.scroll;
  agentBrowser.scroll = 0;
  await browserUserAction({ action: "scroll", deltaY });
  if (generation !== agentBrowser.generation) return;
  agentBrowser.scrollTimer = agentBrowser.scroll ? setTimeout(flushBrowserScroll, 30) : null;
}

function browserUserAction(command) {
  const generation = agentBrowser.generation;
  const previous = agentBrowser.lastInput;
  if (command.action === "press" && command.text && previous && !previous.started
    && previous.generation === generation && previous.command.action === "press" && previous.command.text
    && previous.command.text.length + command.text.length <= 8000) {
    previous.command.text += command.text;
    return previous.pending;
  }
  const entry = { command, generation, started: false, pending: null };
  entry.pending = agentBrowser.inputQueue.then(() => {
    entry.started = true;
    return executeBrowserUserAction(entry.command, generation);
  });
  agentBrowser.lastInput = entry;
  agentBrowser.inputQueue = entry.pending.catch(() => {});
  return entry.pending;
}

async function executeBrowserUserAction(command, generation) {
  if (!agentBrowser.view || generation !== agentBrowser.generation) return;
  agentBrowser.busy = true;
  try {
    const result = await fetchJson(browserApiUrl("/actions"), { method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ browserSessionId: agentBrowser.owner, command: { revision: agentBrowser.view.revision, ...command } }) });
    if (generation !== agentBrowser.generation) return;
    receiveAgentBrowserView(result.view);
  } catch (error) {
    if (generation !== agentBrowser.generation) return;
    document.getElementById("browser-status").textContent = error.message;
    reportToolActivity(error.message, "Browser");
    await refreshAgentBrowserAvailability();
  } finally { if (generation === agentBrowser.generation) agentBrowser.busy = false; }
}

function receiveAgentBrowserView(view) {
  if (!agentBrowser.view || view.id !== agentBrowser.view.id || view.revision < agentBrowser.view.revision) return;
  agentBrowser.view = view;
  const screen = document.getElementById("browser-screen");
  screen.style.pointerEvents = screen.naturalWidth === view.viewportWidth && screen.naturalHeight === view.viewportHeight ? "" : "none";
  document.getElementById("browser-retry").hidden = true;
  document.getElementById("browser-address").value = view.url === "about:blank" ? "" : view.url;
  document.getElementById("browser-status").textContent = view.title || "Ready";
  if (view.notice && view.notice !== agentBrowser.lastNotice) reportToolActivity(view.notice, "Browser");
  agentBrowser.lastNotice = view.notice;
  const pages = document.getElementById("browser-pages");
  pages.replaceChildren(...view.pages.map(item => new Option(`${item.id + 1} · ${item.url}`, item.id)));
  pages.value = String(view.activePage);
  pages.hidden = view.pages.length < 2;
  const dialog = document.getElementById("browser-dialog");
  dialog.hidden = !view.dialog;
  document.getElementById("browser-dialog-text").hidden = view.dialog?.type !== "prompt";
  dialog.querySelector("p").textContent = view.dialog ? `${view.dialog.type}: ${view.dialog.message}` : "";
  syncAgentBrowserDisplay();
  scheduleAgentBrowserResize();
}

function clearAgentBrowserScreenshot() {
  stopAgentBrowserDisplay();
  if (agentBrowser.screenshotUrl) URL.revokeObjectURL(agentBrowser.screenshotUrl);
  agentBrowser.screenshotUrl = null;
  const screen = document.getElementById("browser-screen");
  if (screen) {
    screen.hidden = true;
    screen.removeAttribute("src");
    screen.removeAttribute("aria-busy");
    screen.style.pointerEvents = "";
  }
  document.getElementById("browser-agent-pointer").hidden = true;
}

function stopAgentBrowserDisplay() {
  const socket = agentBrowser.displaySocket;
  agentBrowser.displaySocket = null;
  agentBrowser.displayKey = null;
  if (socket) socket.close();
}

function syncAgentBrowserDisplay() {
  const view = agentBrowser.view;
  if (!view || view.dialog || document.hidden || document.getElementById("agent-browser").hidden) {
    stopAgentBrowserDisplay();
    if (view?.dialog) {
      document.getElementById("browser-screen").hidden = true;
      document.getElementById("browser-agent-pointer").hidden = true;
    }
    return;
  }
  const key = `${view.id}:${view.activePage}:${view.viewportWidth}x${view.viewportHeight}`;
  if (agentBrowser.displayKey === key && agentBrowser.displaySocket) return;
  stopAgentBrowserDisplay();
  const url = new URL(browserApiUrl("/display"), location.href);
  url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
  const socket = new WebSocket(url);
  agentBrowser.displaySocket = socket;
  agentBrowser.displayKey = key;
  const current = () => !failed && agentBrowser.displaySocket === socket && agentBrowser.view?.id === view.id;
  const screen = document.getElementById("browser-screen");
  screen.setAttribute("aria-busy", "true");
  screen.style.pointerEvents = "none";
  let pending = null;
  let decoding = false;
  let failed = false;
  const fail = message => {
    if (!current() || failed) return;
    failed = true;
    screen.setAttribute("aria-busy", "false");
    screen.style.pointerEvents = "none";
    document.getElementById("browser-status").textContent = message;
    reportToolActivity(message, "Browser");
    socket.close();
    refreshAgentBrowserAvailability();
  };
  const decode = async () => {
    if (decoding) return;
    decoding = true;
    try {
      while (pending && current()) {
        const blob = pending;
        pending = null;
        const imageUrl = URL.createObjectURL(blob);
        try {
          const image = new Image();
          image.src = imageUrl;
          await image.decode();
          if (!current()) { URL.revokeObjectURL(imageUrl); return; }
          const previous = agentBrowser.screenshotUrl;
          agentBrowser.screenshotUrl = imageUrl;
          screen.src = imageUrl;
          screen.hidden = false;
          screen.style.pointerEvents = image.naturalWidth === agentBrowser.view.viewportWidth && image.naturalHeight === agentBrowser.view.viewportHeight ? "" : "none";
          screen.setAttribute("aria-busy", "false");
          if (previous) URL.revokeObjectURL(previous);
        } catch (error) {
          URL.revokeObjectURL(imageUrl);
          throw error;
        }
      }
    } catch { fail("The live page image could not be decoded. Use Refresh view."); }
    finally { decoding = false; }
  };
  socket.onmessage = event => {
    if (!current()) return;
    if (typeof event.data !== "string") {
      pending = event.data;
      decode();
      return;
    }
    const message = JSON.parse(event.data);
    if (message.type === "error") { fail(message.message); return; }
    if (message.type !== "pointer") return;
    const pointer = document.getElementById("browser-agent-pointer");
    pointer.hidden = !message.pointer;
    if (!message.pointer) return;
    pointer.style.left = `${message.pointer.x / agentBrowser.view.viewportWidth * 100}%`;
    pointer.style.top = `${message.pointer.y / agentBrowser.view.viewportHeight * 100}%`;
    if (pointer.dataset.sequence !== String(message.pointer.sequence)) {
      pointer.dataset.sequence = message.pointer.sequence;
      pointer.getAnimations().forEach(animation => animation.cancel());
      pointer.animate([{ filter: "drop-shadow(0 0 7px #68baff)" }, { filter: "none" }], 600);
    }
  };
  socket.onerror = () => fail("The live page view could not connect. Use Refresh view.");
  socket.onclose = () => { pending = null; fail("The live page view disconnected. Use Refresh view."); };
}
