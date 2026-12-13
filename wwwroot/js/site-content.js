(() => {
  if (window.__controlIdContentBootstrapped) {
    return;
  }
  window.__controlIdContentBootstrapped = true;

  document.addEventListener("click", async (event) => {
    const button = event.target instanceof Element ? event.target.closest("[data-copy-target]") : null;
    if (!button) {
      return;
    }

    const source = document.getElementById(button.dataset.copyTarget || "");
    if (!source) {
      return;
    }

    const originalLabel = button.textContent;
    const text = source.textContent || "";

    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(text);
      } else {
        const helper = document.createElement("textarea");
        helper.value = text;
        document.body.appendChild(helper);
        helper.select();
        document.execCommand("copy");
        helper.remove();
      }

      button.textContent = "Copiado";
    } catch {
      button.textContent = "Falhou";
    }
    window.setTimeout(() => { button.textContent = originalLabel; }, 1400);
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
