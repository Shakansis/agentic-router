let storyProseCache, storyReviewRequest, displayedReview, storyReviewPaint = 0;

function storyProse() {
  const document = storyEditor.elements["story-document"].value;
  if (storyProseCache?.document === document) return storyProseCache.promise;
  const promise = fetchJson("/api/story-editor/prose", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ document })
  }).catch(error => {
    if (storyProseCache?.promise === promise) storyProseCache = null;
    throw error;
  });
  storyProseCache = { document, promise };
  return promise;
}

function storyTextRange(passage, from, length) {
  const to = from + length;
  const first = passage.spans.find(s => s.offset <= from && from < s.offset + s.length);
  const last = passage.spans.find(s => s.offset < to && to <= s.offset + s.length);
  if (!first || !last) return null;
  const range = {
    start: first.start + (first.end - first.start === first.length ? from - first.offset : 0),
    end: last.end - (last.end - last.start === last.length ? last.offset + last.length - to : 0)
  };
  for (const wrap of passage.formatting) {
    if (from === wrap.offset && to > wrap.offset + wrap.length) range.start = Math.min(range.start, wrap.start);
    if (from < wrap.offset && to === wrap.offset + wrap.length) range.end = Math.max(range.end, wrap.end);
  }
  return range;
}

async function storyReviewOptions() {
  const settings = state.settings;
  const bytes = new TextEncoder().encode(JSON.stringify([settings?.inferenceProfiles?.["rpg-storytelling"],
    settings?.intentions?.["rpg-storytelling"], settings?.defaultModel]));
  const profile = Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", bytes)), b => b.toString(16).padStart(2, "0")).join("");
  return { model: elements.modelSelector.value, thinking: elements.thinkingSelector.value || null,
    profile,
    instruction: storyEditor.elements["story-instruction"].value, workspaceId: state.conversationWorkspaceId ?? activeWorkspaceProfile()?.id };
}

function wordCounts(blocks) {
  const counts = new Map();
  for (const block of blocks) {
    for (const word of storyWords(block.text)) {
      const key = word[0].normalize("NFC").toLocaleLowerCase("pt-BR");
      if (!storyCommonWords.has(key)) counts.set(key, (counts.get(key) ?? 0) + 1);
    }
  }
  return counts;
}

function priorReviewDecisions(review, stage) {
  const decisions = new Map();
  if (!review) return decisions;
  for (const block of review.blocks) {
    for (const f of block[stage] ?? []) {
      const key = findingSignature(block.text, f, review.blocks);
      // Identical passages with independent decisions need fresh confirmation.
      decisions.set(key, decisions.has(key) ? "pending" : f.decision);
    }
  }
  return decisions;
}

function findingSignature(text, finding, blocks) {
  const ref = finding.related;
  return JSON.stringify([text, finding.offset, finding.quote, finding.kind, finding.replacement,
    ref && [blocks[ref.block]?.text, ref.offset, ref.quote]]);
}

function sameReviewOptions(left, right) {
  return Boolean(left && right) && ["model", "thinking", "profile", "instruction", "workspaceId"]
    .every(key => (left[key] ?? null) === (right[key] ?? null));
}

function reviewPlan(passages, previous, options) {
  const blocks = passages.map(p => ({ text: p.text }));
  const plan = { blocks, options, seed: previous?.seed ?? null, model: previous?.model ?? null,
    seedStatus: previous?.seedStatus, unverified: 0 };
  if (!sameReviewOptions(previous?.options, options)) {
    plan.model = null;
    return plan;
  }
  const old = previous.blocks;
  if (old.length === blocks.length && blocks.every((b, i) => b.text === old[i].text))
    return { ...plan, blocks: old.map(b => ({ ...b })), unverified: previous.unverified ?? 0 };
  const oldCounts = wordCounts(old), counts = wordCounts(blocks);
  const locations = new Map(), seen = new Set();
  old.forEach((b, i) => locations.set(b.text, locations.has(b.text) ? -1 : i));
  for (const block of blocks) {
    if (seen.has(block.text)) locations.set(block.text, -1);
    seen.add(block.text);
  }
  const moved = new Map();
  blocks.forEach((block, i) => {
    const j = locations.get(block.text);
    if (j == null || j < 0 || blocks[i - 1]?.text !== old[j - 1]?.text
      || blocks[i + 1]?.text !== old[j + 1]?.text) return;
    moved.set(j, i);
  });
  for (const [j, i] of moved) {
    const block = blocks[i];
    block.spelling = old[j].spelling;
    if (old[j].context?.every(f => !f.related || moved.has(f.related.block)) && storyWords(block.text).every(match => {
      const k = match[0].normalize("NFC").toLocaleLowerCase("pt-BR");
      return oldCounts.get(k) === counts.get(k);
    })) block.context = old[j].context.map(f => ({ ...f, block: i,
      related: f.related ? { ...f.related, block: moved.get(f.related.block) } : null }));
  }
  return plan;
}

function initializeStoryContextReview() {
  document.getElementById("story-update-review").onclick = () => updateStoryReview(false);
  document.getElementById("story-restart-review").onclick = () => updateStoryReview(true);
  document.getElementById("story-stop-review").onclick = () => storyReviewRequest?.abort();
  for (const control of [elements.modelSelector, elements.thinkingSelector, storyEditor.elements["story-instruction"]])
    control.addEventListener(control.tagName === "TEXTAREA" ? "input" : "change", storyReviewDraftChanged);
}

function storyReviewDraftChanged() {
  displayedReview = null;
  storyReviewPaint++;
  storyReviewRequest?.abort();
  document.getElementById("story-context-findings").replaceChildren();
  if (storyEditor.review) {
    document.getElementById("story-context-status").textContent = "Draft or settings changed. Update to review affected passages.";
    clearTimeout(storyEditor.reviewTimer);
    storyEditor.reviewTimer = setTimeout(() => paintStoryReview(), 200);
  } else document.getElementById("story-context-review").hidden = true;
}

async function updateStoryReview(restart) {
  if (storyReviewRequest || storyEditor.controller || state.requestController) return;
  const revision = storyEditor.revision;
  const controller = new AbortController();
  storyReviewRequest = controller;
  storyEditor.controller = controller;
  updateInteractionControls();
  updateHarnessControls();
  updateStoryProposalControls();
  const panel = document.getElementById("story-context-review"), status = document.getElementById("story-context-status");
  panel.hidden = false;
  document.getElementById("story-stop-review").hidden = false;
  try {
    const options = await storyReviewOptions();
    const current = async () => sameReviewOptions(options, await storyReviewOptions())
      && !controller.signal.aborted && revision === storyEditor.revision;
    const passages = await storyProse();
    if (!await current()) return;
    if (!passages.length) { status.textContent = "Enter prose to review."; return; }
    const plan = reviewPlan(passages, restart ? null : storyEditor.review, options);
    if (plan.seed == null) {
      do { plan.seed = crypto.getRandomValues(new Uint32Array(1))[0] & 0x7fffffff; }
      while (plan.seed === 0 || restart && plan.seed === storyEditor.review?.seed);
    }
    // A reload during the first model call can resume with the same seed on Update.
    // A restart keeps the already completed review until its replacement succeeds.
    if (!storyEditor.review) {
      storyEditor.review = { ...plan, blocks: plan.blocks.map(b => ({ text: b.text })) };
      document.getElementById("story-restart-review").hidden = false;
      scheduleStoryRecovery();
    }
    for (const stage of ["spelling", "context"]) {
      const targets = plan.blocks.flatMap((block, i) => block[stage] ? [] : [i]);
      if (targets.length) {
        status.textContent = stage === "spelling" ? "Checking spelling in context…" : "Reviewing words, phrases and sentence structure…";
        const result = await fetchJson("/api/story-editor/review", {
          method: "POST", headers: { "Content-Type": "application/json" }, signal: controller.signal,
          body: JSON.stringify({ ...options, model: plan.model ?? options.model, document: storyEditor.elements["story-document"].value,
            stage, targets, seed: plan.seed })
        });
        if (!await current()) return;
        plan.seed = result.seed;
        plan.seedStatus = result.seedStatus;
        plan.model = result.model;
        const previous = storyEditor.review;
        const decisions = priorReviewDecisions(!restart && sameReviewOptions(previous?.options, options)
          ? previous : null, stage);
        for (const i of targets) plan.blocks[i][stage] = [];
        for (const f of result.findings) {
          const block = plan.blocks[f.block], ref = f.related;
          if (ref && plan.blocks[ref.block][stage]?.some(other => other.kind === f.kind
            && other.offset === ref.offset && other.related?.block === f.block && other.related.offset === f.offset)) continue;
          const signature = findingSignature(block.text, f, plan.blocks);
          block[stage].push({ ...f, decision: decisions.get(signature) ?? "pending" });
        }
        if (result.unverified) plan.unverified = (plan.unverified ?? 0) + result.unverified;
      }
      if (stage === "spelling" && plan.blocks.some(b => b.spelling.some(f => f.decision === "pending"))) break;
    }
    storyEditor.review = plan;
    await paintStoryReview();
    scheduleStoryRecovery();
  } catch (error) {
    status.textContent = controller.signal.aborted ? "Review interrupted. Earlier findings are preserved." : error.message;
  } finally {
    storyReviewRequest = null;
    storyEditor.controller = null;
    document.getElementById("story-stop-review").hidden = true;
    updateInteractionControls();
    updateHarnessControls();
    updateStoryProposalControls();
  }
}

async function paintStoryReview() {
  const previous = storyEditor.review;
  if (!previous) return;
  const paint = ++storyReviewPaint;
  let passages;
  try { passages = await storyProse(); }
  catch (error) { if (paint === storyReviewPaint) document.getElementById("story-context-status").textContent = error.message; return; }
  const options = await storyReviewOptions();
  if (paint !== storyReviewPaint) return;
  const plan = reviewPlan(passages, previous, options);
  displayedReview = { plan, revision: storyEditor.revision };
  document.getElementById("story-context-review").hidden = false;
  document.getElementById("story-restart-review").hidden = false;
  const list = document.getElementById("story-context-findings");
  list.replaceChildren();
  const spelling = plan.blocks.some(b => b.spelling?.some(f => f.decision === "pending"));
  let confirmed = 0, candidates = 0;
  plan.blocks.forEach((block, i) => {
    for (const f of [...(block.spelling ?? []), ...(spelling ? [] : block.context ?? [])]) {
      if (f.kind !== "spelling") {
        if (f.decision === "confirmed") confirmed++;
        if (f.decision === "pending") candidates++;
      }
      const row = document.createElement("article");
      const title = document.createElement("strong"), detail = document.createElement("p");
      title.textContent = f.kind + " · “" + f.quote + "”";
      detail.textContent = (f.related ? "“" + f.related.quote + "” · " : "") + f.reason
        + (f.replacement ? " → " + f.replacement : "");
      row.append(title, detail);
      const range = storyTextRange(passages[i], f.offset, f.quote.length);
      const act = (label, callback) => {
        const button = document.createElement("button");
        button.className = "secondary-button"; button.type = "button"; button.textContent = label;
        button.onclick = () => {
          if (displayedReview?.plan !== plan || displayedReview.revision !== storyEditor.revision || storyReviewRequest) return;
          callback();
        };
        row.append(button);
      };
      const draft = storyEditor.elements["story-document"];
      if (range) act("Select passage", () => {
        setStoryDisplayMode("raw"); draft.setSelectionRange(range.start, range.end); updateStorySelection();
      });
      const decide = value => { f.decision = value; storyEditor.review = plan; void paintStoryReview(); scheduleStoryRecovery(); };
      if (f.decision === "pending") {
        act(f.kind === "spelling" ? "Keep spelling" : "Intentional", () => decide("kept"));
        if (f.kind !== "spelling") act("Count as issue", () => decide("confirmed"));
      } else act(f.decision === "kept" ? "Kept · reconsider" : "Counted · reconsider", () => decide("pending"));
      if (range && f.decision !== "kept" && f.replacement && draft.value.slice(range.start, range.end) === f.quote)
        act("Apply suggestion", () => {
          if (draft.value.length - f.quote.length + f.replacement.length > 200000) return storyStatus("Replacement exceeds the draft limit.");
          const before = draft.value;
          draft.setRangeText(f.replacement, range.start, range.end, "select");
          storyDraftChanged();
          storyEditor.undo = { document: before, revision: storyEditor.revision };
          updateStoryProposalControls(); scheduleStoryRecovery();
        });
      else if (range && f.decision !== "kept" && f.replacement) act("Review Markdown rewrite", () => {
        const passage = passages[i], target = storyTextRange(passage, 0, passage.text.length);
        setStoryDisplayMode("raw");
        draft.setSelectionRange(target.start, target.end);
        updateStorySelection();
        void requestStoryProposal("revise", plan.seed,
          ("Preserve the Markdown formatting and links. Apply this editorial suggestion in context: "
            + JSON.stringify({ quote: f.quote, replacement: f.replacement })).slice(0, 2000));
      });
      list.append(row);
    }
  });
  const incomplete = plan.blocks.some(b => !b.spelling || !b.context);
  document.getElementById("story-context-status").textContent = spelling
    ? "Review the spelling suggestions, then update to check repetition."
    : `${confirmed} confirmed · ${candidates} to review. ${incomplete ? "Update to check affected passages." : "Review up to date."}`
      + (previous.unverified ? ` ${previous.unverified} unverified suggestions excluded.` : "")
      + (previous.seedStatus === "unavailable" ? " Seed unavailable for this provider." : "");
}
