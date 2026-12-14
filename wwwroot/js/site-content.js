(() => {
  if (window.__controlIdContentBootstrapped) {
    return;
  }
  window.__controlIdContentBootstrapped = true;
  const copyFeedback = new WeakMap();

  document.addEventListener("click", async (event) => {
    const button = event.target instanceof Element ? event.target.closest("[data-copy-target]") : null;
    if (!button) {
      return;
    }

    const source = document.getElementById(button.dataset.copyTarget || "");
    if (!source) {
      return;
    }

    const previous = copyFeedback.get(button);
    if (previous) {
      window.clearTimeout(previous.timer);
    }
    const feedback = { label: previous?.label ?? button.textContent };
    copyFeedback.set(button, feedback);
    const text = source.textContent || "";

    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(text);
      } else {
        const helper = document.createElement("textarea");
        helper.value = text;
        document.body.appendChild(helper);
        try {
          helper.select();
          if (!document.execCommand("copy")) {
            throw new Error("Cópia recusada pelo navegador.");
          }
        } finally {
          helper.remove();
          button.focus({ preventScroll: true });
        }
      }

      if (copyFeedback.get(button) !== feedback) return;
      button.textContent = "Copiado";
    } catch {
      if (copyFeedback.get(button) !== feedback) return;
      button.textContent = "Falhou";
    }
    feedback.timer = window.setTimeout(() => {
      button.textContent = feedback.label;
      copyFeedback.delete(button);
    }, 1400);
  });

  document.querySelectorAll(".app-content table.table").forEach((table) => {
    if (table.parentElement?.classList.contains("table-responsive")) {
      return;
    }

    const wrapper = document.createElement("div");
    wrapper.className = "table-responsive app-table-shell";
    table.parentNode?.insertBefore(wrapper, table);
    wrapper.appendChild(table);
  });

  document.querySelectorAll(".app-content pre:not(.app-code-panel)").forEach((pre) => pre.classList.add("app-code-panel"));
})();
