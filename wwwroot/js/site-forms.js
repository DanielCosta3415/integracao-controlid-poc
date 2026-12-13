(() => {
  document.querySelectorAll("form[data-pending-label]").forEach((form) => {
    form.addEventListener("submit", (event) => {
      const submitter = event.submitter instanceof HTMLElement
        ? event.submitter
        : form.querySelector("button[type='submit'], input[type='submit']");
      form.setAttribute("aria-busy", "true");
      if (submitter instanceof HTMLButtonElement) {
        submitter.textContent = form.dataset.pendingLabel || "Processando...";
        submitter.disabled = true;
      } else if (submitter instanceof HTMLInputElement) {
        submitter.value = form.dataset.pendingLabel || "Processando...";
        submitter.disabled = true;
      }
    });
  });

  document.querySelectorAll("form[data-upload-progress]").forEach((form) => {
    const statusText = form.querySelector("[data-upload-status-text]");
    const progress = form.querySelector("[role='progressbar']");
    const progressBar = form.querySelector("[data-upload-progress-bar]");
    const cancelButton = form.querySelector("[data-upload-cancel]");
    const loginLink = form.querySelector("[data-upload-login]");
    const fileInput = form.querySelector("input[type='file']");
    const submitButton = form.querySelector("button[type='submit']");
    const feedback = document.getElementById("adModeFeedback");
    let activeRequest = null;

    const setProgress = (percentage) => {
      progress?.setAttribute("aria-valuenow", String(percentage));
      if (progressBar) {
        progressBar.style.width = `${percentage}%`;
      }
    };

    const report = (message, outcome = "pending") => {
      if (!statusText) {
        return;
      }

      statusText.classList.toggle("text-danger", outcome === "error" || outcome === "warning");
      statusText.classList.toggle("text-success", outcome === "success");
      statusText.textContent = message;
    };

    form.addEventListener("submit", (event) => {
      if (event.defaultPrevented) {
        return;
      }

      event.preventDefault();
      if (activeRequest || !form.reportValidity()) {
        return;
      }

      const actionUrl = new URL(form.action);
      const payload = new FormData(form);
      const submittedFile = fileInput?.files?.[0];
      const request = new XMLHttpRequest();
      activeRequest = request;
      setProgress(0);
      feedback?.setAttribute("hidden", "");
      loginLink?.setAttribute("hidden", "");
      progress?.removeAttribute("hidden");
      cancelButton?.removeAttribute("hidden");
      submitButton?.setAttribute("aria-disabled", "true");
      report("Preparando envio...");

      const isCurrent = () => activeRequest === request && form.isConnected;
      const finish = (message, outcome = "error") => {
        if (!isCurrent()) {
          return;
        }

        activeRequest = null;
        submitButton?.removeAttribute("aria-disabled");
        if (document.activeElement === cancelButton) {
          submitButton?.focus();
        }
        cancelButton?.setAttribute("hidden", "");
        progress?.setAttribute("hidden", "");
        setProgress(0);
        report(message, outcome);
      };

      request.upload.addEventListener("progress", (progressEvent) => {
        if (!isCurrent() || !progressEvent.lengthComputable || progressEvent.total === 0) {
          return;
        }

        const percentage = Math.min(100, Math.round((progressEvent.loaded / progressEvent.total) * 100));
        setProgress(percentage);
      });

      request.upload.addEventListener("load", () => {
        if (isCurrent()) {
          setProgress(100);
          report("Envio à PoC concluído. Aguardando o resultado do processamento...");
        }
      });

      request.addEventListener("load", () => {
        if (!isCurrent()) {
          return;
        }

        const responseUrl = request.responseURL ? new URL(request.responseURL) : null;
        const redirectedToLogin = loginLink && responseUrl?.origin === actionUrl.origin
          && responseUrl.pathname === new URL(loginLink.href).pathname;
        if (request.status === 401 || redirectedToLogin) {
          loginLink?.removeAttribute("hidden");
          finish("A sessão local expirou. Entre novamente para enviar o vídeo.");
          return;
        }

        const httpErrors = {
          400: "O envio foi rejeitado. Recarregue a página e confira os dados antes de tentar novamente.",
          403: "A conta atual não tem permissão para enviar o vídeo.",
          413: "O arquivo excede o limite de envio.",
          429: "Limite de solicitações atingido. Aguarde antes de tentar novamente."
        };
        if (request.status !== 200) {
          finish(httpErrors[request.status] || `O envio não foi confirmado (HTTP ${request.status}). Confira o estado antes de reenviar.`);
          return;
        }

        if (responseUrl?.origin !== actionUrl.origin || responseUrl.pathname !== actionUrl.pathname
            || !/^text\/html(?:\s*;|$)/i.test(request.getResponseHeader("Content-Type") || "")) {
          finish("Resposta inesperada. Confira o estado do equipamento antes de reenviar.");
          return;
        }

        // Parse the Razor response inertly, then update only the AdMode regions.
        const template = document.createElement("template");
        template.innerHTML = request.responseText;
        const response = template.content.querySelector("#adModeFeedback[data-upload-response]");
        if (!response) {
          finish("Resposta inesperada. Confira o estado do equipamento antes de reenviar.");
          return;
        }

        const badge = document.querySelector("#adModeHeader .app-chip");
        const returnedBadge = template.content.querySelector("#adModeHeader .app-chip");
        if (badge && returnedBadge) {
          badge.className = returnedBadge.className;
          badge.textContent = returnedBadge.textContent;
        }

        ["adModeState", "adModeTechnical"].forEach((id) => {
          const current = document.getElementById(id);
          const incoming = template.content.getElementById(id);
          if (current && incoming) {
            current.replaceChildren(...incoming.childNodes);
            current.hidden = incoming.hidden;
          }
        });

        const messages = response.querySelectorAll(".alert");
        const errors = template.content.querySelectorAll("[data-valmsg-for].field-validation-error");
        const message = [...messages, ...errors].map((node) => node.textContent.trim()).filter(Boolean).join(" ");
        const outcome = message ? response.dataset.outcome : "error";
        if (fileInput && (outcome === "success" || outcome === "warning") && fileInput.files[0] === submittedFile) {
          fileInput.value = "";
        }
        finish(message || "O envio não foi confirmado. Confira os dados e o estado do equipamento.", outcome);
      });

      request.addEventListener("error", () => finish("Falha de comunicação. Confira o estado do equipamento antes de reenviar."));
      request.addEventListener("timeout", () => finish("O tempo de espera terminou. Confira o estado do equipamento antes de reenviar."));
      request.addEventListener("abort", () => finish("Envio cancelado neste navegador. Confira o estado do equipamento antes de reenviar."));

      try {
        request.open(form.method, actionUrl.href);
        request.setRequestHeader("X-Requested-With", "XMLHttpRequest");
        request.send(payload);
      } catch {
        finish("Não foi possível iniciar o envio.");
      }
    });

    cancelButton?.addEventListener("click", () => activeRequest?.abort());
    window.addEventListener("pagehide", () => activeRequest?.abort());
  });
})();
