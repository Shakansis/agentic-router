const engineProviders = ["strata", "seppia"];
const seppiaDefaults = { contextTokens: 131072, gpuIndex: 0, minimumVramMib: 0, idleTimeoutSeconds: 900 };

function engineSection(provider) {
  return document.getElementById("settings-" + provider);
}

function engineMode(section) {
  return section.querySelector("[data-engine-mode]").value;
}

function updateEngineMode(section) {
  const external = engineMode(section) === "external";
  for (const field of section.querySelectorAll("[data-engine-url], [data-engine-context]")) {
    field.closest("label").hidden = !external;
    field.disabled = !external;
  }
  section.querySelector("[data-engine-action='test']").hidden = !external;
  section.querySelector("[data-engine-result='test']").hidden = !external;
  const managed = section.querySelector("[data-engine-managed]");
  managed.hidden = external;
  for (const field of managed.querySelectorAll("input")) field.disabled = external;
}

function renderEngineSetup(settings) {
  for (const provider of engineProviders) {
    const section = engineSection(provider);
    const url = settings[provider + "Url"] ?? "";
    section.querySelector("[data-engine-mode]").value = url ? "external" : "managed";
    section.querySelector("[data-engine-url]").value = url;
    updateEngineMode(section);
  }
  const section = engineSection("seppia");
  section.querySelector("[data-engine-context]").value = settings.seppiaContextTokens ?? "";
  for (const field of section.querySelectorAll("[data-seppia-profile]")) {
    const name = field.dataset.seppiaProfile;
    field.value = settings.seppiaManaged?.[name] ?? seppiaDefaults[name] ?? "";
  }
}

function collectEngineSettings() {
  const externalUrl = provider => {
    const section = engineSection(provider);
    return engineMode(section) === "external" ? section.querySelector("[data-engine-url]").value.trim() : "";
  };
  const section = engineSection("seppia");
  const context = section.querySelector("[data-engine-context]").valueAsNumber;
  let profile = state.settings.seppiaManaged ?? null;
  if (engineMode(section) === "managed") {
    const edited = Object.fromEntries(Array.from(section.querySelectorAll("[data-seppia-profile]"), field => [
      field.dataset.seppiaProfile, field.type === "number" ? field.valueAsNumber : field.value.trim()
    ]));
    if (edited.executable === profile?.executable) edited.engineVersion = profile.engineVersion;
    profile = edited.executable || edited.model || edited.drafter || edited.vision ? edited : null;
  }
  return {
    strataUrl: externalUrl("strata"),
    seppiaUrl: externalUrl("seppia"),
    seppiaContextTokens: Number.isNaN(context) ? null : context,
    seppiaManaged: profile
  };
}

function validateEngineSettings() {
  for (const provider of engineProviders) {
    const section = engineSection(provider);
    if (engineMode(section) !== "external") continue;
    const input = section.querySelector("[data-engine-url]");
    if (!input.value.trim() || !input.validity.valid) {
      section.querySelector("[data-engine-result='test']").textContent = "Enter an HTTP or HTTPS server address.";
      input.focus();
      return false;
    }
  }
  return true;
}

function bindEngineSetup() {
  for (const provider of engineProviders) {
    const section = engineSection(provider);
    const input = section.querySelector("[data-engine-executable]");
    const pathButton = section.querySelector("[data-engine-action='path']");
    const executableResult = section.querySelector("[data-engine-result='executable']");
    const endpointResult = section.querySelector("[data-engine-result='test']");
    const route = "/api/setup/engines/" + provider;

    section.querySelector("[data-engine-mode]").addEventListener("change", () => {
      updateEngineMode(section);
      endpointResult.textContent = "";
    });
    section.querySelector("[data-engine-url]").addEventListener("input", () => { endpointResult.textContent = ""; });
    input.addEventListener("input", () => {
      pathButton.hidden = true;
      executableResult.textContent = "";
    });

    async function request(action, body) {
      return fetchJson(route + "/" + action, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body)
      });
    }

    function showExecutable(executable) {
      const detail = executable.inUserPath ? "Directory is on the user PATH." : "Directory is outside the user PATH.";
      executableResult.textContent = [executable.version ? "Version " + executable.version + "." : "", detail]
        .filter(Boolean).join(" ");
      pathButton.hidden = executable.inUserPath || !executable.canAddToUserPath;
    }

    section.addEventListener("click", async event => {
      const button = event.target.closest("[data-engine-action]");
      if (!button) return;
      const action = button.dataset.engineAction;
      const result = action === "test" ? endpointResult : executableResult;
      const path = input.value.trim();
      button.disabled = true;
      try {
        if (action === "find") {
          const candidates = await fetchJson(route + "/executables");
          input.list.replaceChildren(...candidates.map(executable => {
            const option = document.createElement("option");
            option.value = executable.path;
            option.label = executable.inUserPath ? "On user PATH" : "Outside user PATH";
            return option;
          }));
          if (candidates.length === 0) {
            result.textContent = "No executable found. Enter its absolute path.";
            return;
          }
          if (!input.value.trim()) {
            input.value = candidates[0].path;
            input.dispatchEvent(new Event("input", { bubbles: true }));
          }
          const selected = candidates.find(candidate => candidate.path === input.value);
          result.textContent = candidates.length + (candidates.length === 1 ? " executable found." : " executables found.")
            + (selected ? selected.inUserPath ? " Selected directory is on the user PATH."
              : " Selected directory is outside the user PATH." : " Select a suggestion or enter a path.");
          input.focus();
        } else if (action === "verify") {
          const executable = await request("verify", { path });
          if (input.value.trim() === path) showExecutable(executable);
        } else if (action === "path") {
          const approved = await showAppConfirm(
            "Add the directory containing " + path + " to your user PATH? Existing entries will be preserved.",
            { title: "Update user PATH", confirmLabel: "Add to PATH" }
          );
          if (approved && input.value.trim() === path) {
            const executable = await request("user-path", { path, confirmed: true });
            if (input.value.trim() === path) showExecutable(executable);
          }
        } else {
          const url = section.querySelector("[data-engine-url]").value.trim();
          const context = section.querySelector("[data-engine-context]")?.valueAsNumber;
          const models = await request("test", { url, contextTokens: Number.isInteger(context) ? context : null });
          result.textContent = models.length ? models.map(model =>
            model.name + (model.contextTokens ? " · " + formatInteger(model.contextTokens) + " tokens"
              + (model.contextSource === "seppia-configured-context" ? " (configured)" : "") : "")).join(", ")
            : "The server responded with an empty model list.";
        }
      } catch (error) {
        result.textContent = error.message;
      } finally {
        button.disabled = false;
      }
    });
  }
}
