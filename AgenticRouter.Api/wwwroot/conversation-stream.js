async function* readStreamEvents(stream, idleTimeoutMilliseconds = 0) {
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  let idleTimer = null;
  try {
    while (true) {
      const result = idleTimeoutMilliseconds > 0
        ? await Promise.race([
          reader.read(),
          new Promise((_, reject) => {
            idleTimer = setTimeout(
              () => reject(new Error("Live stream stopped delivering events.")),
              idleTimeoutMilliseconds
            );
          })
        ])
        : await reader.read();
      clearTimeout(idleTimer);
      idleTimer = null;

      if (result.done) {
        break;
      }

      buffer += decoder.decode(result.value, { stream: true });
      const blocks = buffer.split("\n\n");
      buffer = blocks.pop() ?? "";

      for (const block of blocks) {
        const data = block
          .split("\n")
          .filter(line => line.startsWith("data:"))
          .map(line => line.slice(5).trimStart())
          .join("\n");

        if (!data) {
          continue;
        }

        yield JSON.parse(data);
      }
    }
  } catch (error) {
    await reader.cancel().catch(() => {});
    throw error;
  } finally {
    clearTimeout(idleTimer);
    reader.releaseLock();
  }
}

async function consumeEventStream(stream, assistant, options = {}) {
  let answerChunks = [];
  let completed = false;
  let diagnostic = null;
  let terminalState = null;
  let terminalSummary = null;
  let terminalWarning = false;
  const contentBlocks = [];
  const timeline = [];
  const historical = options.historical === true;

  let replaySliceStarted = performance.now();

  for await (const streamEvent of options.events ?? readStreamEvents(stream)) {
    if ((historical || options.cooperative) && performance.now() - replaySliceStarted >= 8) {
      await new Promise(resolve => setTimeout(resolve, 0));
      replaySliceStarted = performance.now();
    }
    if (historical && options.conversationVersion !== state.conversationVersion) break;
    assistant.selectedModel = streamEvent.selectedModel
      ?? assistant.selectedModel;
    if (!historical) timeline.push({ ...streamEvent, toolWindow: undefined });
    await receiveToolWindowEvent(streamEvent, historical);
    const observedOutputTokens = assistant.lastObservedOutputTokens ?? 0;
    if (isMeaningfulRequestActivity(streamEvent, observedOutputTokens)) {
      assistant.lastHostActivityAt = Date.parse(streamEvent.timestamp)
        || Date.now();
      clearSlowRequestAlert(assistant);
    }
    assistant.lastObservedOutputTokens = Math.max(
      observedOutputTokens,
      streamEvent.contextUsage?.outputTokens ?? 0
    );
    if (!historical) captureConversationContentBlock(contentBlocks, streamEvent);
    const updateVisibleState = !historical && !state.readOnlyConversation;
    if (updateVisibleState && streamEvent.type.startsWith("specialist.") && streamEvent.intention) {
      state.activeSpecialist = streamEvent.intention;
      renderSpecialistControl();
    }
    if (!historical && Number.isInteger(assistant.userHistoryIndex)) {
      const prompt = state.history[assistant.userHistoryIndex];
      if (prompt?.role === "user") prompt.turnId = streamEvent.requestId;
    }
    if (updateVisibleState) {
      state.conversationSessionId =
        streamEvent.conversationSessionId ?? state.conversationSessionId;
    }

    if (!historical && streamEvent.toolExecution) {
      const active = streamEvent.toolExecution.active;
      if (active > 1) {
        if (!assistant.parallelToolStatus) {
          assistant.parallelToolStatus = document.createElement("small");
          assistant.parallelToolStatus.className = "native-parallel-status";
          assistant.parallelToolStatus.setAttribute("role", "status");
          assistant.answer.insertAdjacentElement("afterend", assistant.parallelToolStatus);
        }
        assistant.parallelToolStatus.textContent = `${active} tools running concurrently`;
      } else {
        assistant.parallelToolStatus?.remove();
        assistant.parallelToolStatus = null;
      }
    }
    if (["response.completed", "error", "request.cancelled"].includes(streamEvent.type)) {
      assistant.parallelToolStatus?.remove();
      assistant.parallelToolStatus = null;
    }
    const selectedHarness = /^harness\.(.+)-selected$/.exec(streamEvent.type);
    if (streamEvent.type === "ollama.startup-delayed") {
      if (!assistant.ollamaStartupAlert) {
        const alert = document.createElement("div");
        alert.className = "request-slow-alert slow-warning ollama-startup-alert";
        alert.setAttribute("role", "status");
        assistant.answer.insertAdjacentElement("afterend", alert);
        assistant.ollamaStartupAlert = alert;
      }
      assistant.ollamaStartupAlert.textContent = streamEvent.message;
    } else if (["ollama.startup-recovered", "response.completed", "error", "request.cancelled"].includes(streamEvent.type)) {
      assistant.ollamaStartupAlert?.remove();
      assistant.ollamaStartupAlert = null;
    }
    if (selectedHarness && updateVisibleState) {
      state.activeHarness = selectedHarness[1];
      updateStreamingComposerActions();
    }

    if (streamEvent.contextUsage && updateVisibleState) {
      state.contextUsage = streamEvent.contextUsage;
      state.contextUsageRestored = false;
      renderContextUsage();
    }

    if (
      streamEvent.type === "target.model-resolved"
      && streamEvent.selectedModel
    ) {
      if (updateVisibleState) {
        state.activeAgentModel = streamEvent.selectedModel;
        state.activeAgentRole = "primary";
        updateActiveAgentLabel();
        void refreshSelectedModelCapabilities(
          streamEvent.selectedModel,
          "primary"
        );
      }
      renderModelSelection(
        assistant,
        streamEvent.selectedModel,
        assistant.modelSelectionOrigin
      );
    } else if (
      streamEvent.type.startsWith("cloud.local-fallback")
      && streamEvent.selectedModel
    ) {
      if (updateVisibleState) {
        state.activeAgentModel = streamEvent.selectedModel;
        state.activeAgentRole = "fallback";
        updateActiveAgentLabel();
        void refreshSelectedModelCapabilities(
          streamEvent.selectedModel,
          "fallback"
        );
      }
      renderModelSelection(
        assistant,
        streamEvent.selectedModel,
        "fallback"
      );
    }

    updateExecutionSession(
      assistant,
      streamEvent.executionSession,
      updateVisibleState
    );
    if (streamEvent.chatSummary) updateChatSummary(assistant, streamEvent.chatSummary);
    else if (historical && !assistant.executionSession
      && (streamEvent.type === "interaction.chat" || assistant.chatSummary?.historicalFallback)) {
      // Older timelines identify Chat but do not retain aggregate inference metrics.
      updateChatSummary(assistant, {
        historicalFallback: true,
        state: streamEvent.type === "response.completed" ? "completed" : "running",
        model: streamEvent.selectedModel ?? assistant.chatSummary?.model,
        elapsedMilliseconds: streamEvent.elapsedMilliseconds ?? assistant.chatSummary?.elapsedMilliseconds ?? 0
      });
    }
    if (streamEvent.completionCheckId) {
      assistant.completionCheckId = streamEvent.completionCheckId;
      assistant.completionConversationId = streamEvent.conversationSessionId ?? state.conversationSessionId;
      assistant.completionWorkspaceId = state.conversationWorkspaceId ?? activeWorkspaceProfile()?.id;
    }
    if (streamEvent.completionReport) {
      renderCompletionReport(assistant, streamEvent.completionReport);
    }
    if (streamEvent.supervisionProgress) {
      renderSupervisionProgress(
        assistant,
        streamEvent
      );
    }
    renderCurrentActivity(assistant, streamEvent);

    if (
      (
        streamEvent.type === "session-created"
        || streamEvent.type === "session-persisted"
      )
      && updateVisibleState
    ) {
      setPersistenceStatus("Saved locally");
    } else if (
      streamEvent.type.startsWith("session-")
      && (
        streamEvent.type.includes("failed")
        || streamEvent.type.includes("invalid")
        || streamEvent.type.includes("too-large")
      )
      && updateVisibleState
    ) {
      setPersistenceStatus("Save failed");
    }

    if (
      streamEvent.responseSegmentHtml
      && assistant.activeResponse
    ) {
      renderAssistantResponse(
        assistant,
        assistant.activeResponse,
        streamEvent.responseSegmentHtml,
        assistant.activeResponse.chunks.join(""),
        answerChunks.join("")
      );
    }

    if (isAssistantContentBoundary(streamEvent)) {
      closeAssistantContent(assistant);
    }

    if (streamEvent.type === "reasoning.delta") {
      appendAssistantReasoning(
        assistant,
        streamEvent.reasoningDelta ?? "",
        streamEvent.contentBlockId ?? null,
        streamEvent.authorRole ?? streamEvent.supervisionProgress?.role ?? null,
        streamEvent.timestamp
      );
    } else if (streamEvent.type === "response.delta") {
      const delta = streamEvent.delta ?? "";
      answerChunks.push(delta);
      appendAssistantResponse(
        assistant,
        delta,
        streamEvent.responseSegmentHtml
          ?? streamEvent.renderedHtml
          ?? "",
        streamEvent.contentBlockId ?? null,
        null,
        true,
        streamEvent.authorRole ?? null,
        streamEvent.timestamp
      );
    } else if (streamEvent.type === "response.completed") {
      completed = true;
      terminalState = assistant.supervisionProgress?.state === "partial" ? "partial"
        : streamEvent.executionSession?.state === "blocked" ? "blocked"
        : streamEvent.diagnostic?.terminalState ?? "completed";
      diagnostic = streamEvent.diagnostic ?? null;
      closeAssistantReasoning(assistant);
      const responseTail = streamEvent.responseTail ?? "";
      const answer = answerChunks.join("");
      if (responseTail) {
        closeAssistantResponse(assistant);
        const specialistCompletion = streamEvent.specialistCompletion?.trim() ?? "";
        const aggregateAnswer = specialistCompletion
          && responseTail.includes(specialistCompletion)
          ? responseTail
          : answer
          ? `${answer}\n\n---\n${responseTail}`
          : responseTail;
        appendAssistantResponse(
          assistant,
          responseTail,
          streamEvent.responseTailHtml
            ?? streamEvent.renderedHtml
            ?? "",
          `terminal:${streamEvent.requestId}`,
          aggregateAnswer,
          !(specialistCompletion && answer.includes(specialistCompletion)),
          streamEvent.authorRole ?? null,
          streamEvent.timestamp
        );
        answerChunks = [aggregateAnswer];
        closeAssistantResponse(assistant);
      } else if (assistant.activeResponse && streamEvent.renderedHtml) {
        const response = assistant.activeResponse;
        renderAssistantResponse(
          assistant,
          response,
          streamEvent.renderedHtml,
          answer,
          answer
        );
        closeAssistantResponse(assistant);
      } else if (!assistant.hasResponse && streamEvent.renderedHtml) {
        appendAssistantResponse(
          assistant,
          answer || " ",
          streamEvent.renderedHtml,
          `terminal:${streamEvent.requestId}`,
          answer,
          true,
          streamEvent.authorRole ?? null,
          streamEvent.timestamp
        );
        closeAssistantResponse(assistant);
      } else {
        assistant.rawAnswer = answer;
        assistant.copyButton.disabled = !answer;
      }
      renderAssistantSources(
        assistant,
        streamEvent.citations
      );
      assistant.answer.classList.remove("pending");
      addActivity(assistant, streamEvent, false);
      terminalSummary = terminalActivitySummary(
        terminalState === "blocked" ? "Blocked" : terminalState === "partial" ? "Partial"
          : assistant.recovered ? "Recovered" : "Completed",
        streamEvent.elapsedMilliseconds,
        diagnostic,
        assistant.selectedModel
      );
      terminalWarning = assistant.recovered;
      finishActivity(assistant, terminalSummary, terminalWarning);
      assistant.reviewButton.hidden =
        !assistant.executionSession?.reviewAvailable;
      clearSlowRequestAlert(assistant);
    } else if (streamEvent.type === "error") {
      if (!historical && streamEvent.error.stage === "browser-session-unavailable"
        && assistant.toolWindow?.browserId === agentBrowser.view?.id)
        markAgentBrowserUnavailable(streamEvent.error.message);
      terminalState = "failed";
      diagnostic = streamEvent.diagnostic ?? {
        traceId: streamEvent.error.traceId,
        terminalState: "failed",
        persisted: streamEvent.error.diagnosticsPersisted === true
      };
      closeAssistantContent(assistant);
      const errorText = `${streamEvent.error.message}\n`
        + `Reference: ${streamEvent.error.traceId}`;
      answerChunks = [errorText];
      const response = ensureAssistantResponse(
        assistant,
        `error:${streamEvent.error.traceId}`
      );
      response.chunks = [errorText];
      response.body.classList.remove("pending");
      response.body.classList.add("error");
      response.body.textContent = errorText;
      assistant.rawAnswer ||= errorText;
      assistant.copyButton.disabled = !assistant.rawAnswer;
      closeAssistantResponse(assistant);
      addActivity(
        assistant,
        {
          ...streamEvent,
          message:
            `${streamEvent.error.stage}: `
            + `${streamEvent.error.technicalMessage ?? streamEvent.error.message} `
            + `Trace: ${streamEvent.error.traceId}`
        },
        true
      );
      terminalSummary = terminalActivitySummary(
        "Failed",
        streamEvent.elapsedMilliseconds,
        diagnostic,
        assistant.selectedModel
      );
      terminalWarning = false;
      finishActivity(assistant, terminalSummary, false);
      addTraceDiagnosticActions(assistant, diagnostic);
      stopSlowRequestTimer(assistant);
    } else if (streamEvent.type.startsWith("request.slow-")) {
      renderSlowRequestAlert(
        assistant,
        streamEvent,
        historical
      );
      addActivity(
        assistant,
        streamEvent,
        streamEvent.type === "request.slow-critical"
      );
    } else if (streamEvent.type === "request.cancelled") {
      terminalState = "cancelled";
      diagnostic = streamEvent.diagnostic ?? null;
      closeAssistantContent(assistant);
      addActivity(assistant, streamEvent, false);
      assistant.answer.classList.remove("pending");
      terminalSummary = terminalActivitySummary(
        "Canceled",
        streamEvent.elapsedMilliseconds,
        diagnostic,
        assistant.selectedModel
      );
      if (
        assistant.slowDiagnostic?.persisted === true
        && diagnostic?.traceId === assistant.slowDiagnostic.traceId
      ) {
        diagnostic = {
          ...diagnostic,
          terminalState: "cancelled-after-slow-warning",
          persisted: true
        };
        terminalSummary = terminalActivitySummary(
          "Canceled",
          streamEvent.elapsedMilliseconds,
          diagnostic,
          assistant.selectedModel
        );
      }
      terminalWarning = Boolean(diagnostic?.terminalState
        === "cancelled-after-slow-warning");
      finishActivity(assistant, terminalSummary, terminalWarning);
      addTraceDiagnosticActions(assistant, diagnostic);
      stopSlowRequestTimer(assistant);
    } else if (
      streamEvent.type === "supervision.gpu-placement-warning"
      && streamEvent.userInput
    ) {
      addActivity(assistant, streamEvent, false);
      if (!historical) await resolveGpuPlacementWarning(streamEvent.userInput);
    } else if (
      streamEvent.type === "user-input.requested"
      && streamEvent.userInput
    ) {
      if (!historical && state.activeUserInput?.id !== streamEvent.userInput.id) {
        activateUserInput(streamEvent.userInput);
      }
    } else if (
      (streamEvent.type === "user-input.submitted"
        || streamEvent.type === "user-input.cancelled")
      && streamEvent.userInput
    ) {
      if (!historical && state.activeUserInput?.id === streamEvent.userInput.id) {
        clearActiveUserInput();
      }
      if (streamEvent.type === "user-input.submitted") {
        addUserInputTranscript(assistant, streamEvent);
      } else {
        addActivity(assistant, streamEvent, false);
      }
    } else if (
      streamEvent.type === "action.awaiting-approval"
      && streamEvent.localAction
    ) {
      addApprovalActivity(
        assistant,
        streamEvent,
        historical
      );
    } else if (
      streamEvent.localAction
      && updateApprovalActivity(
        assistant,
        streamEvent
      )
    ) {
    } else if (
      streamEvent.type === "action.recovery-decision-required"
      && streamEvent.recoveryDecision
    ) {
      addRecoveryDecisionActivity(
        assistant,
        streamEvent,
        historical
      );
    } else if (streamEvent.type === "action.recovery-resumed"
      || streamEvent.type === "action.recovery-stopped") {
      const pending = assistant.container.querySelector(
        ".recovery-decision:not([data-decision])"
      );
      if (pending) {
        pending.dataset.decision = streamEvent.type;
        pending.querySelector(".approval-status").textContent =
          streamEvent.type === "action.recovery-resumed" ? "Continuing" : "Stopped";
        pending.querySelectorAll("button").forEach(button => { button.disabled = true; });
        pending.open = false;
      }
      if (!historical && assistant.recoveryPreviousAutoFollow) {
        resumeAutoFollow();
      }
      assistant.recoveryPreviousAutoFollow = null;
      addActivity(assistant, streamEvent, false);
    } else if (streamEvent.type === "agent.toolset-requested") {
      addToolsetRequest(
        assistant,
        streamEvent
      );
      addActivity(
        assistant,
        streamEvent,
        false
      );
    } else if (streamEvent.localAction) {
      upsertWorkAction(
        assistant,
        streamEvent
      );
      if (streamEvent.message) {
        addActivity(
          assistant,
          streamEvent,
          streamEvent.type.includes("failed")
            || streamEvent.type.includes("warning")
        );
      }
    } else if (streamEvent.type === "chat.model-progress"
      || ["tool-window.target-selected", "tool-window.proposal", "tool-window.target-rejected", "browser.action-rejected"].includes(streamEvent.type)) {
      closeAssistantContent(assistant);
      assistant.workActivity.hidden = false;
      const message = document.createElement("p");
      message.className = "assistant-work-narrative chat-model-progress";
      message.textContent = streamEvent.message;
      assistant.workActivity.append(message);
      addActivity(assistant, streamEvent, false);
    } else if (streamEvent.message) {
      if (streamEvent.type === "target-request-recovered") {
        assistant.recovered = true;
      }

      addActivity(
        assistant,
        streamEvent,
        streamEvent.type.includes("failed")
          || streamEvent.type.includes("warning")
          || streamEvent.type === "memory-pressure-detected"
      );
    }

    if (
      streamEvent.type === "memory-pressure-detected"
      || streamEvent.type === "target-request-recovered"
    ) {
      if (historical) {
        continue;
      }
      void refreshRuntimeStatus();
    }
  }

  if (terminalSummary) {
    finishActivity(assistant, terminalSummary, terminalWarning);
  }

  return {
    answer: answerChunks.join(""),
    completed,
    diagnostic,
    terminalState,
    contentBlocks: contentBlocks.map(({ chunks, ...block }) => ({
      ...block,
      content: chunks.join("")
    })),
    timeline
  };
}

async function resolveGpuPlacementWarning(request) {
  const approved = await showAppConfirm(
    "The Worker is configured to use multiple GPUs through Vulkan, while the Supervisor is pinned to a single GPU.\n\nThis configuration may cause model reloads, VRAM contention, or reduced performance.\n\nContinue with this configuration?",
    {
      title: "Potential GPU placement conflict",
      confirmLabel: "Continue Anyway"
    }
  );
  const question = request.questions[0];
  await fetchJson(`/api/user-input/${encodeURIComponent(request.id)}/decision`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      browserSessionId: state.browserSessionId,
      executionSessionId: request.executionSessionId,
      answers: approved
        ? [
          {
            questionId: question.id,
            answer: "Continue Anyway"
          }
        ]
        : [],
      cancelled: !approved
    })
  });
}

function captureConversationContentBlock(blocks, streamEvent) {
  const kind = streamEvent.type === "reasoning.delta"
    ? "reasoning"
    : streamEvent.type === "response.delta"
      || (streamEvent.type === "response.completed" && streamEvent.responseTail)
      ? "response"
      : null;
  const content = streamEvent.type === "reasoning.delta"
    ? streamEvent.reasoningDelta
    : streamEvent.type === "response.delta"
      ? streamEvent.delta
      : streamEvent.responseTail;

  if (!kind || !content) {
    return;
  }

  const id = streamEvent.type === "response.completed"
    ? `terminal:${streamEvent.requestId}`
    : streamEvent.contentBlockId ?? null;
  const authorRole = streamEvent.authorRole ?? null;
  const last = blocks.at(-1);

  if (last?.kind === kind && last.id === id && last.authorRole === authorRole) {
    last.chunks.push(content);
    return;
  }

  blocks.push({
    kind,
    content,
    chunks: [content],
    id,
    authorRole
  });
}

function terminalActivitySummary(
  label,
  elapsedMilliseconds,
  diagnostic,
  model
) {
  return [
    label,
    model ? `Model: ${model}` : null,
    elapsedMilliseconds === null || elapsedMilliseconds === undefined
      ? null
      : formatElapsed(elapsedMilliseconds),
    diagnostic?.traceId ? `Trace: ${diagnostic.traceId}` : null
  ].filter(Boolean).join(" · ");
}

function addTraceDiagnosticActions(assistant, diagnostic) {
  const eligibleTerminalState = diagnostic?.terminalState === "failed"
    || diagnostic?.terminalState === "cancelled-after-slow-warning";
  if (
    !diagnostic?.traceId
    || !eligibleTerminalState
    || diagnostic.persisted !== true
    || assistant.container.querySelector(".trace-diagnostic-actions")
  ) {
    return;
  }

  const actions = document.createElement("div");
  actions.className = "trace-diagnostic-actions";
  const investigate = createMessageActionButton(
    "Investigate error",
    "Ask Agentic Router to analyze this sanitized Host trace"
  );
  investigate.classList.add("trace-diagnostic-investigate");
  investigate.addEventListener(
    "click",
    () => queueDiagnosticInvestigation(
      diagnostic.traceId,
      investigate
    )
  );
  actions.append(investigate);
  assistant.answer.insertAdjacentElement("afterend", actions);
}

function slowRequestSubject(status) {
  const base = `${status.harness}/${status.model}`;
  return status.tool ? `${base} · ${status.tool}` : base;
}

function isMeaningfulRequestActivity(streamEvent, observedOutputTokens = 0) {
  if (
    streamEvent.type === "request.heartbeat"
    || streamEvent.type.startsWith("request.slow-")
  ) {
    return false;
  }
  if (streamEvent.type === "context.usage") {
    return (streamEvent.contextUsage?.outputTokens ?? 0)
      > observedOutputTokens;
  }
  if (
    streamEvent.delta
    || streamEvent.reasoningDelta
    || streamEvent.localAction
  ) {
    return true;
  }
  const type = streamEvent.type;
  return type.startsWith("action.")
    || type.startsWith("execution.")
    || type.startsWith("execution-")
    || supervisionEventIsMeaningful(type)
    || (
      type.startsWith("harness.")
      && !type.endsWith("-selected")
      && !type.endsWith("-warning")
      && !type.endsWith("-native-event-preserved")
    )
    || type.includes("tool")
    || type.includes("stdout")
    || type.includes("stderr")
    || type.includes("files-changed")
    || type.includes("edit-applied");
}

function formatRelativeActivity(milliseconds) {
  const duration = Math.max(0, Math.floor(milliseconds / 1000));
  if (duration >= 3600) {
    return `${Math.floor(duration / 3600)}h ${Math.floor((duration % 3600) / 60)}m`;
  }
  if (duration >= 60) {
    return `${Math.floor(duration / 60)}m ${duration % 60}s`;
  }
  return `${duration}s`;
}

function refreshSlowRequestAlert(assistant, now = Date.now()) {
  const alert = assistant.slowRequestAlert;
  const status = assistant.slowRequestStatus;
  if (!alert || !status) {
    return;
  }
  const lastActivityAt = assistant.lastHostActivityAt
    ?? Date.parse(status.lastActivityAt)
    ?? now;
  const startedAt = Date.parse(status.startedAt) || now;
  const idle = Math.max(0, now - lastActivityAt);
  const running = Math.max(0, now - startedAt);
  const subject = slowRequestSubject(status);
  alert.classList.toggle("slow-critical", status.level === "critical");
  alert.classList.toggle("slow-warning", status.level !== "critical");
  alert.setAttribute(
    "role",
    status.level === "critical" ? "alert" : "status"
  );
  alert.textContent = status.level === "critical"
    ? `${subject} has produced no meaningful Host activity for ${formatRelativeActivity(idle)} · total runtime ${formatRelativeActivity(running)}. Consider Stop; the trace will remain available for investigation.`
    : `${subject} has produced no meaningful Host activity for ${formatRelativeActivity(idle)} · total runtime ${formatRelativeActivity(running)}.`;
}

function renderSlowRequestAlert(assistant, streamEvent, historical) {
  if (!streamEvent.slowRequest) {
    return;
  }
  assistant.slowRequestStatus = streamEvent.slowRequest;
  assistant.slowDiagnostic = streamEvent.diagnostic
    ?? assistant.slowDiagnostic;
  assistant.lastHostActivityAt = Date.parse(
    streamEvent.slowRequest.lastActivityAt
  ) || assistant.lastHostActivityAt || Date.now();
  if (!assistant.slowRequestAlert) {
    const alert = document.createElement("div");
    alert.className = "request-slow-alert slow-warning";
    alert.dataset.timelineKind = "slow-request";
    assistant.slowRequestAlert = alert;
    assistant.answer.insertAdjacentElement("afterend", alert);
  }
  refreshSlowRequestAlert(assistant);
  if (!historical && !assistant.slowRequestTimer) {
    assistant.slowRequestTimer = window.setInterval(
      () => refreshSlowRequestAlert(assistant),
      1_000
    );
  }
}

function clearSlowRequestAlert(assistant) {
  stopSlowRequestTimer(assistant);
  assistant.slowRequestAlert?.remove();
  assistant.slowRequestAlert = null;
  assistant.slowRequestStatus = null;
  assistant.slowDiagnostic = null;
}

function stopSlowRequestTimer(assistant) {
  if (assistant.slowRequestTimer) {
    window.clearInterval(assistant.slowRequestTimer);
    assistant.slowRequestTimer = null;
  }
}

async function openTraceDiagnostic(traceId) {
  elements.traceDiagnosticDialog.dataset.traceId = traceId;
  elements.traceDiagnosticId.textContent = traceId;
  elements.traceDiagnosticStatus.textContent = "Loading local diagnostic...";
  elements.traceDiagnosticFacts.replaceChildren();
  elements.traceDiagnosticTimeline.replaceChildren();
  elements.traceDiagnosticDialog.showModal();

  try {
    const report = await fetchJson(`/api/diagnostics/traces/${encodeURIComponent(traceId)}`);
    renderTraceDiagnostic(report);
  } catch (error) {
    elements.traceDiagnosticStatus.textContent = error.message;
  }
}

function closeTraceDiagnostic() {
  if (elements.traceDiagnosticDialog.open) {
    elements.traceDiagnosticDialog.close();
  }
}

function renderTraceDiagnostic(report) {
  elements.traceDiagnosticStatus.textContent = report.truncated
    ? `Diagnostic bounded to ${report.totalEvents} safe events.`
    : `${report.totalEvents} correlated safe events.`;
  const facts = [
    ["Status", report.status],
    ["Code", report.failureCode ?? "none"],
    ["Stage", report.failureStage ?? "none"],
    ["Provider / model", [report.provider, report.model].filter(Boolean).join(" / ") || "unavailable"],
    ["Coordinator", report.coordinator ?? "unavailable"],
    ["Path", report.executionPath ?? "unavailable"],
    ["Reviewable result", report.reviewAvailable ? "yes" : "no"],
    ["Recommendation", report.recommendation]
  ];
  if (report.contextFit) {
    facts.push([
      "Contexto",
      `input ${report.contextFit.estimatedInputTokens ?? "?"} + reserve ${report.contextFit.reservedOutputTokens ?? "?"} = required ${report.contextFit.requiredContextTokens ?? "?"}; maximum ${report.contextFit.maximumContextTokens ?? "?"}`
    ]);
  }

  for (const [label, value] of facts) {
    const term = document.createElement("dt");
    term.textContent = label;
    const detail = document.createElement("dd");
    detail.textContent = value;
    elements.traceDiagnosticFacts.append(term, detail);
  }

  for (const event of report.events ?? []) {
    const item = document.createElement("li");
    const heading = document.createElement("strong");
    heading.textContent = `${event.sequence}. ${event.code}`;
    const meta = document.createElement("span");
    meta.textContent = `${event.stage} · ${event.status}`;
    const summary = document.createElement("p");
    summary.textContent = event.summary;
    item.append(heading, meta, summary);
    elements.traceDiagnosticTimeline.append(item);
  }
}

function addActivity(assistant, streamEvent, isWarningOrError) {
  // Context telemetry feeds the dedicated indicator, not the tool/activity report.
  if (!streamEvent.message || streamEvent.type === "context.usage") {
    return;
  }

  const host = streamEvent.hostFileProgress;
  const hostKey = host ? `${host.operationId}:${host.action}` : null;
  if (host) {
    assistant.hostFileRows ??= new Map();
    const existing = assistant.hostFileRows.get(hostKey);
    if (existing) {
      existing.querySelector(".activity-time").textContent = formatElapsed(host.elapsedMilliseconds);
      existing.querySelector(".activity-message").textContent = `${streamEvent.message}`
        + (Number.isFinite(host.percent) ? ` · ${Math.floor(host.percent)}%` : "")
        + (host.state === "completed" ? ` · ${host.timings.map(item => `${item.action}: ${formatElapsed(item.elapsedMilliseconds)}`).join(" · ")}` : "");
      return;
    }
  }

  const group = ensureActivityGroup(
    assistant,
    streamEvent,
    isWarningOrError
  );
  const row = document.createElement("div");
  row.className = `activity-row${isWarningOrError ? " warning" : ""}`;
  row.dataset.eventType = streamEvent.type;
  const time = document.createElement("span");
  time.className = "activity-time";
  time.textContent = formatElapsed(
    streamEvent.elapsedMilliseconds
  );
  const icon = document.createElement("span");
  icon.className = "activity-icon";
  icon.textContent = activityIconFor(
    streamEvent.type
  );
  if (host) icon.replaceChildren(createHostFilesIcon());
  icon.setAttribute(
    "aria-hidden",
    "true"
  );
  const message = document.createElement("span");
  message.className = "activity-message";
  const inference = streamEvent.inference;
  message.textContent = inference
    ? `${streamEvent.message}\nRun ID: ${streamEvent.chatRunId || streamEvent.requestId}`
      + `\nSeed: ${inference.seedStatus === "requested" ? `${inference.seed} (requested)` : "unavailable"}`
    : streamEvent.message;
  if (host) {
    message.textContent += (Number.isFinite(host.percent) ? ` · ${Math.floor(host.percent)}%` : "")
      + (host.state === "completed" ? ` · ${host.timings.map(item => `${item.action}: ${formatElapsed(item.elapsedMilliseconds)}`).join(" · ")}` : "");
  }
  if (inference) message.style.whiteSpace = "pre-line";
  row.append(time, icon, message);
  group.body.append(row);
  if (host) assistant.hostFileRows.set(hostKey, row);
  group.count++;
  assistant.technicalEventCount++;
  group.countLabel.textContent =
    `${group.count} ${group.count === 1 ? "event" : "events"}`;
  if (assistant.details.dataset.terminal !== "true") {
    assistant.summary.textContent =
      `Technical details · ${assistant.technicalEventCount} `
      + `${assistant.technicalEventCount === 1 ? "event" : "events"}`;
  }
}

function ensureActivityGroup(assistant, streamEvent, isWarningOrError) {
  const definition = activityGroupFor(
    streamEvent
  );

  const existing = assistant.activityGroups.get(definition.key);

  if (existing) {
    if (isWarningOrError) {
      existing.details.classList.add("warning");
    }

    return existing;
  }

  const details = document.createElement("details");
  details.className = `activity-group${isWarningOrError ? " warning" : ""}`;
  const summary = document.createElement("summary");
  const time = document.createElement("span");
  time.className = "activity-time";
  time.textContent = formatElapsed(
    streamEvent.elapsedMilliseconds
  );
  const icon = document.createElement("span");
  icon.className = "activity-icon";
  icon.textContent = activityIconFor(
    streamEvent.type
  );
  icon.setAttribute(
    "aria-hidden",
    "true"
  );
  const title = document.createElement("strong");
  title.className = "activity-group-title";
  title.textContent = definition.title;
  const countLabel = document.createElement("span");
  countLabel.className = "activity-group-count";
  const body = document.createElement("div");
  body.className = "activity-group-body";
  summary.append(time, icon, title, countLabel);
  details.append(summary, body);
  assistant.activityList.append(details);
  const group = {
    details,
    body,
    countLabel,
    count: 0
  };
  assistant.activityGroups.set(definition.key, group);
  return group;
}

function activityGroupFor(streamEvent) {
  const type = streamEvent.type ?? "";
  const action = streamEvent.localAction;

  if (action?.actionId) {
    return {
      key: `action:${action.actionId}`,
      title: action.summary
    };
  }

  if (
    type.startsWith("action.planning")
    || type.startsWith("execution-plan")
    || type === "execution-step-completed"
  ) {
    return {
      key: "planning",
      title: "Planning"
    };
  }

  if (type.includes("recovery")) {
    return {
      key: "recovery",
      title: "Recovery"
    };
  }

  if (
    type.startsWith("agent.")
    || type.startsWith("target.")
    || type.startsWith("router.")
    || type.startsWith("model.")
    || type.startsWith("ollama.")
  ) {
    return {
      key: "agents",
      title: "Agents and routing"
    };
  }

  if (
    type.startsWith("workspace")
    || type.startsWith("project-")
    || type.startsWith("baseline-")
    || type.startsWith("repository-")
    || type.startsWith("preexisting-")
  ) {
    return {
      key: "workspace",
      title: "Workspace and project"
    };
  }

  if (type.startsWith("validation-")) {
    return {
      key: "validation",
      title: "Validation"
    };
  }

  if (
    type.startsWith("response.")
    || type.startsWith("request.")
    || type.startsWith("turn.")
  ) {
    return {
      key: "response",
      title: "Response"
    };
  }

  return {
    key: "execution",
    title: "Execution"
  };
}

function activityIconFor(type) {
  if (type.includes("error") || type.includes("failed")) {
    return "!";
  }

  if (type.includes("warning") || type.includes("denied")) {
    return "◇";
  }

  if (type.startsWith("action.")) {
    return type.includes("planning")
      ? "⌁"
      : type.includes("completed") || type.includes("applied")
        ? "✓"
        : "›";
  }

  if (type.startsWith("execution-plan")) {
    return "☷";
  }

  if (type.startsWith("agent.") || type.startsWith("target.")) {
    return "⚡";
  }

  if (type.startsWith("validation-")) {
    return "✓";
  }

  return "·";
}

function renderCompletionReport(assistant, report) {
  const panel = assistant.completionReport;
  if (!panel || !report) return;
  assistant.completionReportResult = report;
  panel.hidden = false;
  const details = document.createElement("details");
  const heading = document.createElement("summary");
  heading.textContent = t("completion_report.title");
  const note = document.createElement("p");
  note.textContent = t("completion_report.advisory", { model: report.model });
  const body = document.createElement("div");
  body.className = "completion-report-text";
  body.style.whiteSpace = "pre-wrap";
  body.style.overflowWrap = "anywhere";
  body.textContent = report.text;
  details.append(heading, note, body);
  panel.replaceChildren(details);
}

function renderCompletionSummary(assistant, lines) {
  const filesByPath = new Map();
  const otherLines = new Set();
  let processCount = 0;
  let processFailures = 0;
  for (const line of lines ?? []) {
    const file = /^(Created|Modified|Deleted|Deleted folder): (.+)$/.exec(line);
    const processes = /^Processes: (\d+) run · \d+ succeeded · (\d+) failed$/.exec(line);
    if (file) {
      filesByPath.set(file[2], line);
    } else if (processes) {
      processCount += Number(processes[1]);
      processFailures += Number(processes[2]);
    } else if (line.startsWith("Process: ")) {
      processCount++;
      processFailures += line.endsWith("· exit 0") ? 0 : 1;
    } else {
      otherLines.add(line);
    }
  }
  const completionLines = [...filesByPath.values()];
  if (processCount) {
    completionLines.push(
      `Processes: ${processCount} run · ${processCount - processFailures} succeeded · ${processFailures} failed`
    );
  }
  completionLines.push(...otherLines);
  assistant.completionSummary.hidden = completionLines.length === 0;
  assistant.completionSummary.replaceChildren();
  if (completionLines.length) {
    const details = document.createElement("details");
    const heading = document.createElement("summary");
    const files = completionLines.filter(line => /^(Created|Modified|Deleted|Deleted folder): /.test(line));
    heading.textContent = `Host summary · ${files.length} file${files.length === 1 ? "" : "s"}`;
    const list = document.createElement("ul");
    for (const line of completionLines) {
      const item = document.createElement("li");
      const file = /^(Created|Modified|Deleted|Deleted folder): (.+)$/.exec(line);
      if (file || line.startsWith("Processes:")) {
        const link = document.createElement("button");
        link.type = "button";
        link.className = "text-link";
        link.textContent = line;
        link.addEventListener("click", () => void openChangeReview(
          assistant.executionSession?.id,
          file?.[2] ?? null,
          null,
          file ? null : "processes"
        ));
        item.append(link);
      } else {
        item.textContent = line;
      }
      list.append(item);
    }
    details.append(heading, list);
    assistant.completionSummary.append(details);
  }
}

function updateExecutionSession(assistant, session, updateVisibleState = true) {
  if (!session) {
    return;
  }

  assistant.executionSession = session;
  renderCompletionSummary(assistant, session.completionSummary);
  if (updateVisibleState) {
    state.latestExecutionSessionId = session.id;
  }
  if (session.plan?.objective) {
    assistant.workActivity.hidden = false;
    ensureWorkNarrative(
      assistant,
      session.state === "running"
        ? `Working on: ${session.plan.objective}`
        : `Objective: ${session.plan.objective}`,
      true
    );
  }
  assistant.sessionHeader.hidden = false;
  assistant.sessionHeader.replaceChildren();
  const stateLabel = document.createElement("strong");
  stateLabel.textContent = session.state;
  const coordinator = document.createElement("span");
  coordinator.textContent =
    `Target: ${session.selectedModel || "unavailable"} · `
    + `Specialist: ${session.coordinatorModel} · `
    + session.executionPath;
  coordinator.title = [
    session.routingEvidence
      ? `Auto Model × Harness: ${session.routingEvidence.selectedModel} × ${benchmarkHarnessLabel(session.routingEvidence.selectedHarness)} · ${routingBasisLabel(session.routingEvidence)} · ${session.routingEvidence.confidence} · recommendation ${session.routingEvidence.recommendationId.slice(0, 12)}`
      : null,
    session.conformanceIdentity
      ? `Conformance: ${session.conformanceIdentity}`
      : null,
    session.handoffReason
      ? `Handoff: ${session.handoffReason}`
      : null
  ].filter(Boolean).join("\n");
  const counts = document.createElement("span");
  counts.className = "execution-session-counts";
  counts.textContent =
    `${session.actionCount} actions · ${session.changedFileCount} files · `
    + `planning ${session.planningFailureCount} · `
    + `tool failures ${session.consecutiveToolFailureCount} · `
    + formatElapsed(session.elapsedMilliseconds);
  assistant.sessionHeader.append(
    stateLabel,
    coordinator,
    counts
  );
  updateExecutionStatusPlacement(assistant);
  renderExecutionPlan(assistant, session);

  if (session.reviewAvailable && session.state !== "running") {
    assistant.reviewButton.hidden = false;
  }
}

function updateChatSummary(assistant, summary) {
  assistant.chatSummary = summary;
  assistant.sessionHeader.hidden = false;
  assistant.sessionHeader.classList.add("chat-session-header");
  assistant.sessionFooter.classList.add("chat-session-footer");
  assistant.sessionFooter.setAttribute("aria-label", "Final Chat status");
  const status = document.createElement("strong");
  status.textContent = summary.state;
  const model = document.createElement("span");
  model.textContent = `Model: ${summary.model || assistant.selectedModel || "resolving"} · Chat`;
  const counts = document.createElement("span");
  counts.className = "execution-session-counts";
  counts.textContent = [
    Number.isInteger(summary.readCount) ? `${summary.readCount} ${summary.readCount === 1 ? "read" : "reads"}` : null,
    Number.isInteger(summary.searchCount) ? `${summary.searchCount} ${summary.searchCount === 1 ? "search" : "searches"}` : null,
    summary.browserActionCount > 0 ? `${summary.browserActionCount} browser ${summary.browserActionCount === 1 ? "action" : "actions"}` : null,
    Number.isInteger(summary.toolFailureCount) ? `${summary.toolFailureCount} tool failures` : null,
    formatElapsed(summary.elapsedMilliseconds)
  ].filter(Boolean).join(" · ");
  assistant.sessionHeader.replaceChildren(status, model, counts);
  updateExecutionStatusPlacement(assistant);
}

function updateExecutionStatusPlacement(assistant) {
  const terminal = assistant.details.dataset.terminal === "true";
  assistant.sessionHeader.querySelector(".execution-footer-metrics")?.remove();
  if (!terminal && !assistant.sessionHeader.hidden) {
    assistant.sessionHeader.append(renderInferenceMetrics(assistant));
  }
  assistant.sessionHeader.classList.toggle("is-live", !terminal && !assistant.sessionHeader.hidden);
  assistant.sessionFooter.hidden = !terminal || assistant.sessionHeader.hidden;
  if (!assistant.sessionFooter.hidden) {
    renderExecutionFooter(assistant);
  }
}

function renderInferenceMetrics(assistant) {
  const badges = document.createElement("div");
  badges.className = "execution-footer-metrics";
  const supervision = assistant.supervisionProgress;
  if (!supervision) {
    appendInferenceMetricBadges(badges, assistant.executionSession?.inferenceMetrics ?? assistant.chatSummary?.inferenceMetrics);
    return badges;
  }

  for (const [role, metrics] of [
    ["supervisor", supervision.supervisorInferenceMetrics],
    ["worker", supervision.workerInferenceMetrics]
  ]) {
    const group = document.createElement("div");
    group.className = "execution-role-metrics";
    group.dataset.metricRole = role;
    const label = document.createElement("strong");
    label.className = "execution-metric-role-label";
    label.textContent = supervisionRoleLabel(role);
    group.append(label);
    appendInferenceMetricBadges(group, metrics, "reported by this role");
    badges.append(group);
  }
  return badges;
}

function appendInferenceMetricBadges(badges, metrics, tokenScope = "reported by the models across this turn") {
  const outputTokens = metrics?.outputTokens ?? metrics?.partial?.outputTokens;
  const throughput = metrics?.tokensPerSecond ?? metrics?.partial?.tokensPerSecond;
  const partialTokens = metrics?.outputTokens == null && outputTokens != null;
  const partialThroughput = metrics?.tokensPerSecond == null && throughput != null;
  const timingSource = partialThroughput ? metrics.partial.generationTimingSource : metrics?.generationTimingSource;
  const estimatedThroughput = ["stream", "mixed", "request-estimate", "mixed-estimate"].includes(timingSource);
  const addMetric = (key, value, label, icon, title, unavailableReason, partial = false) => {
    const available = Number.isFinite(value) && value >= 0;
    if (!available && !unavailableReason) return;
    const invalid = !available && (value != null || metrics?.telemetryError);
    const badge = document.createElement("span");
    badge.className = "execution-footer-metric";
    badge.dataset.metric = key;
    const estimated = key === "throughput" && estimatedThroughput;
    badge.dataset.metricState = available ? partial ? "partial" : estimated ? "estimated" : "available" : invalid ? "error" : "unavailable";
    if (partial) title += ` ${metrics.telemetryError ?? "Some inferences lack the required measurements."}`;
    badge.title = available ? title : invalid ? metrics?.telemetryError
      ?? `Invalid ${label === "tokens" ? "token count" : "generation timing"}.` : unavailableReason;
    const glyph = document.createElement("span");
    glyph.className = "execution-footer-metric-icon";
    glyph.setAttribute("aria-hidden", "true");
    glyph.textContent = icon;
    const number = document.createElement("strong");
    number.textContent = !available ? (invalid ? "error" : "unavailable") : key === "tokens"
      ? new Intl.NumberFormat().format(value)
      : key === "ttft" ? `${(value / 1000).toFixed(2)}s` : `${estimated ? "≈" : ""}${value.toFixed(2)}`;
    const unit = document.createElement("span");
    unit.textContent = partial ? `${label} · partial` : label;
    if (available && estimated)
      badge.setAttribute("aria-label", `Estimated ${value.toFixed(2)} tokens per second. ${title}`);
    badge.append(glyph, number, unit);
    badges.append(badge);
  };
  const throughputTitle = timingSource === "request-estimate"
      ? "Estimated average: provider-reported output tokens divided by the request time measured by AR. Includes network, prompt processing, reasoning and hosted tools; excludes Host tool execution. Not the model's decode speed."
    : timingSource === "mixed-estimate"
      ? "Estimated aggregate: combines measured request durations with other generation timings. Request durations include network, prompt processing, reasoning and hosted tools; Host tool execution is excluded."
    : ["stream", "mixed"].includes(timingSource)
      ? "Output tokens divided by provider generation durations where reported, otherwise measured first-to-last token intervals. Excludes prefill, tools and waiting."
      : "Output tokens divided by measured model generation time. Excludes tools and waiting.";
  addMetric("throughput", throughput, "tok/s", "↯",
    throughputTitle + (partialThroughput ? " Only inferences with both measurements contribute." : ""),
    outputTokens == null ? "Provider token count unavailable."
      : outputTokens === 0 ? "No output tokens reported." : "Generation time unavailable.", partialThroughput);
  addMetric("tokens", outputTokens, "tokens", "◫",
    `${partialTokens ? "Measured subtotal of" : "Total"} output tokens ${tokenScope}, including reasoning where reported.`,
    "Provider token count unavailable.", partialTokens);
  addMetric("ttft", metrics?.timeToFirstTokenMilliseconds, "TTFT", "◷",
    metrics?.firstTokenTimingSource === "after-model-load"
      ? "Time to the first output token after subtracting provider-reported model loading. Includes prompt processing and reasoning's first token."
      : "From inference dispatch to the first output token. Model loading duration is unavailable; it has not been subtracted.");
}

function renderExecutionFooter(assistant) {
  const footer = assistant.sessionFooter;
  const heading = document.createElement("div");
  heading.className = "execution-footer-heading";
  heading.append(assistant.completionSummary);
  const metadata = document.createElement("div");
  metadata.className = "execution-footer-metadata";
  if (assistant.terminalSummary) {
    // Keep the recorded turn duration distinct from the execution duration below.
    const parts = assistant.terminalSummary.split(" · ");
    renderTerminalActivitySummary(metadata, parts.filter(
      part => part.startsWith("Trace: ") || /^\d/.test(part)
    ).join(" · "));
    assistant.summary.textContent = assistant.terminalSummary.split(" · Trace: ")[0];
  }
  heading.append(metadata);
  const [stateLabel, route, counts] = assistant.sessionHeader.childNodes;
  const identity = document.createElement("div");
  identity.className = "execution-footer-identity";
  if (stateLabel) {
    const status = stateLabel.cloneNode(true);
    status.classList.add("execution-footer-state");
    identity.append(status);
  }
  const runtime = document.createElement("div");
  runtime.className = "execution-footer-runtime";
  runtime.title = route?.title || "";
  for (const text of (route?.textContent || "").split(" · ")) {
    const item = document.createElement("span");
    item.textContent = text;
    runtime.append(item);
  }
  identity.append(runtime);

  const badges = renderInferenceMetrics(assistant);

  const activity = document.createElement("div");
  activity.className = "execution-footer-activity";
  for (const text of (counts?.textContent || "").split(" · ")) {
    const item = document.createElement("span");
    item.textContent = text;
    activity.append(item);
  }
  const runtimePanel = document.createElement("div");
  runtimePanel.className = "execution-footer-panel";
  runtimePanel.append(identity);
  if (badges.childElementCount) runtimePanel.append(badges);
  const bottom = document.createElement("div");
  bottom.className = "execution-footer-bottom";
  bottom.append(activity, assistant.actions);
  // Move existing controls rather than duplicating their state or handlers.
  footer.replaceChildren(heading, runtimePanel, bottom);
  assistant.actions.querySelector(".completion-check")?.remove();
  if (assistant.completionCheckId || assistant.completionReportResult) {
    const check = document.createElement("button");
    check.type = "button";
    check.className = "secondary-button completion-check";
    check.textContent = assistant.completionChecking ? "Checking…" : "Completion check";
    check.title = "Optional model review of recorded evidence. Does not execute or repair the task.";
    check.disabled = Boolean(assistant.completionChecking);
    check.addEventListener("click", () => void requestCompletionCheck(assistant));
    assistant.actions.append(check);
  }
}

function renderExecutionPlan(assistant, session) {
  const plan = session?.plan;
  if (!plan) {
    assistant.planPanel.hidden = true;
    assistant.planPanel.classList.remove("docked");
    assistant.planBody.replaceChildren();
    return;
  }

  document.querySelectorAll(".execution-plan.docked").forEach(
    panel => {
      if (panel !== assistant.planPanel) {
        panel.classList.remove("docked");
      }
    }
  );
  assistant.planPanel.classList.add("docked");
  assistant.planPanel.hidden = false;
  assistant.planPanel.dataset.state = session.state;
  const totalSteps = plan.steps.length;
  const supervised = session.planSource === "supervisor";
  const countLabel = supervised ? "items" : "steps";
  const planLabel = supervised && !plan.steps.some(step => step.planSteps?.length) ? "Work queue" : "Plan";
  const completedSteps = Math.min(plan.completedStepCount, totalSteps);
  const complete = totalSteps > 0 && completedSteps === totalSteps;
  const failed = plan.steps.some(
    step => step.status === "failed" || step.status === "blocked"
  );
  const titleArea = document.createElement("span");
  titleArea.className = "execution-plan-title-area";
  const icon = document.createElement("span");
  icon.className = "execution-plan-icon";
  icon.setAttribute("aria-hidden", "true");
  icon.textContent = complete ? "✓" : failed ? "!" : "●";
  const title = document.createElement("span");
  title.className = "execution-plan-title";
  title.textContent = supervised ? planLabel : `Plan · ${compactPlanText(plan.objective, 84)}`;
  if (!supervised) title.title = plan.objective;
  titleArea.append(icon, title);

  const meta = document.createElement("span");
  meta.className = "execution-plan-meta";
  const stepCount = document.createElement("span");
  stepCount.className = "execution-plan-step-count";
  stepCount.textContent = `${completedSteps}/${totalSteps} ${countLabel}`;
  const chevron = document.createElement("span");
  chevron.className = "execution-plan-chevron";
  chevron.setAttribute("aria-hidden", "true");
  chevron.textContent = "⌄";
  meta.append(stepCount, chevron);

  const progressTrack = document.createElement("span");
  progressTrack.className = "execution-plan-progress-track";
  progressTrack.setAttribute("role", "progressbar");
  progressTrack.setAttribute("aria-label", `${planLabel} progress`);
  progressTrack.setAttribute("aria-valuemin", "0");
  progressTrack.setAttribute("aria-valuemax", String(totalSteps));
  progressTrack.setAttribute("aria-valuenow", String(completedSteps));
  const progressFill = document.createElement("span");
  progressFill.className = "execution-plan-progress-fill";
  progressFill.style.width = totalSteps > 0
    ? `${completedSteps * 100 / totalSteps}%`
    : "0%";
  progressTrack.append(progressFill);
  assistant.planSummary.replaceChildren(titleArea, meta, progressTrack);
  assistant.planSummary.setAttribute(
    "aria-label",
    supervised
      ? `${planLabel}. ${completedSteps} of ${totalSteps} items complete.`
      : `Plan: ${plan.objective}. ${completedSteps} of ${totalSteps} steps complete.`
  );
  assistant.planBody.replaceChildren();
  const list = document.createElement("ol");

  for (const step of plan.steps) {
    const item = document.createElement("li");
    item.className = `plan-step ${step.status}`;
    item.dataset.stepId = step.id;
    const marker = document.createElement("span");
    marker.className = "plan-step-marker";
    marker.textContent = {
      completed: "✓",
      failed: "×",
      blocked: "!",
      deferred: "↷",
      skipped: "–",
      "in-progress": "●"
    }[step.status] ?? "○";
    const title = document.createElement("span");
    title.textContent = compactPlanText(step.title);
    if (title.textContent !== step.title) {
      title.title = step.title;
    }
    const status = document.createElement("small");
    status.textContent = step.attemptCount > 0
      ? `${step.status} · ${step.attemptCount} ${step.attemptCount === 1 ? "attempt" : "attempts"}`
      : step.status;
    if (step.dependencies?.length) {
      status.title = `Depends on: ${step.dependencies.join(", ")}`;
    }
    item.append(marker, title, status);
    if (step.planSteps?.length) {
      const outline = document.createElement("ol");
      outline.className = "plan-item-steps";
      for (const action of step.planSteps) {
        const line = document.createElement("li");
        line.textContent = action;
        outline.append(line);
      }
      item.append(outline);
    }
    if (step.lastDiscrepancy) {
      const detail = document.createElement("small");
      detail.className = "plan-step-detail";
      detail.textContent = step.lastDiscrepancy;
      item.append(detail);
    }
    list.append(item);
  }

  const activeIndex = plan.steps.findIndex(
    step => step.id === plan.currentStepId
  );
  const displayedStep = activeIndex >= 0
    ? activeIndex + 1
    : Math.min(plan.completedStepCount + 1, plan.steps.length);
  const footer = document.createElement("p");
  footer.className = "execution-plan-progress";
  footer.textContent = session.planSource === "supervisor"
    ? `Supervisor-managed queue · ${supervisionPhaseLabel(session.supervisionPhase)}`
    : `${session.changedFileCount} changed files`;
  footer.title = `${supervised ? "Item" : "Step"} ${displayedStep}/${totalSteps}`;
  assistant.planBody.append(list, footer);
}

function collapseExecutionPlansFromOutside(event) {
  document.querySelectorAll(".execution-plan.docked[open]").forEach(
    panel => {
      if (!panel.contains(event.target)) {
        panel.open = false;
      }
    }
  );
}

function undockExecutionPlans() {
  elements.messages.querySelectorAll(".execution-plan.docked").forEach(
    panel => panel.classList.remove("docked")
  );
}

function initializeComposerShellMetrics() {
  const chatHeader = elements.conversationView.querySelector(".chat-header");
  const updateHeight = () => {
    const height = Math.ceil(
      elements.composerShell.getBoundingClientRect().height
    );
    const workspaceRect = elements.conversationView.getBoundingClientRect();
    elements.conversationView.style.setProperty(
      "--composer-shell-height",
      `${height}px`
    );
    elements.conversationView.style.setProperty(
      "--workspace-center-x",
      `${workspaceRect.left + workspaceRect.width / 2}px`
    );
    elements.conversationView.style.setProperty(
      "--chat-header-height",
      `${Math.ceil(chatHeader.getBoundingClientRect().height)}px`
    );
  };
  state.composerResizeObserver?.disconnect();
  state.composerResizeObserver = new ResizeObserver(updateHeight);
  state.composerResizeObserver.observe(elements.composerShell);
  state.composerResizeObserver.observe(elements.conversationView);
  state.composerResizeObserver.observe(chatHeader);
  updateHeight();
}


async function requestCompletionCheck(assistant) {
  if (assistant.completionChecking) return;
  if (!assistant.completionReportResult) {
    assistant.completionChecking = true;
    renderExecutionFooter(assistant);
    assistant.completionReport.hidden = false;
    assistant.completionReport.textContent = "Checking the recorded result…";
    try {
      const report = await fetchJson(`/api/completion-checks/${encodeURIComponent(assistant.completionCheckId)}`, {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ browserSessionId: state.browserSessionId,
          conversationSessionId: assistant.completionConversationId,
          workspaceId: assistant.completionWorkspaceId })
      });
      renderCompletionReport(assistant, report);
    } catch (error) {
      assistant.completionReport.textContent = error.message;
    } finally {
      assistant.completionChecking = false;
      renderExecutionFooter(assistant);
    }
  }
  const details = assistant.completionReport.querySelector("details");
  if (details) details.open = true;
}
