(() => {
  const sidebar = document.getElementById("docs-sidebar");
  const menuToggle = document.getElementById("docs-menu-toggle");
  const searchInput = document.getElementById("docs-search");
  const searchStatus = document.getElementById("docs-search-status");
  const navLinks = Array.from(document.querySelectorAll(".docs-nav-list a"));
  const navGroups = Array.from(document.querySelectorAll(".docs-nav-group"));
  const sections = Array.from(document.querySelectorAll(".docs-section[id]"));

  // Mobile drawer toggle
  if (menuToggle && sidebar) {
    menuToggle.addEventListener("click", () => {
      const open = sidebar.classList.toggle("open");
      menuToggle.setAttribute("aria-expanded", String(open));
      menuToggle.textContent = open ? "✕ Close menu" : "☰ Documentation menu";
    });

    navLinks.forEach((link) => {
      link.addEventListener("click", () => {
        if (sidebar.classList.contains("open")) {
          sidebar.classList.remove("open");
          menuToggle.setAttribute("aria-expanded", "false");
          menuToggle.textContent = "☰ Documentation menu";
        }
      });
    });
  }

  // Copy buttons inside every code block
  document.querySelectorAll(".code-copy-btn").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const container = btn.closest(".docs-code");
      const codeEl = container?.querySelector("pre code");
      if (!codeEl) return;
      const text = codeEl.textContent || "";
      const original = btn.textContent;
      try {
        await navigator.clipboard.writeText(text);
        btn.textContent = "Copied";
        btn.classList.add("copied");
      } catch {
        btn.textContent = "Select";
        const range = document.createRange();
        range.selectNodeContents(codeEl);
        const sel = window.getSelection();
        sel?.removeAllRanges();
        sel?.addRange(range);
      }
      window.setTimeout(() => {
        btn.textContent = original;
        btn.classList.remove("copied");
      }, 1700);
    });
  });

  // Interactive code tabs
  document.querySelectorAll(".code-tabs").forEach((tabs) => {
    const buttons = Array.from(tabs.querySelectorAll(".code-tab-btn"));
    const panels = Array.from(tabs.querySelectorAll(".code-tab-panel"));
    buttons.forEach((btn, idx) => {
      btn.addEventListener("click", () => {
        buttons.forEach((b, i) => b.setAttribute("aria-selected", String(i === idx)));
        panels.forEach((p, i) => p.classList.toggle("active", i === idx));
      });
    });
  });

  // Build search index from sidebar label + corresponding section text
  const sectionById = new Map(sections.map((s) => [s.id, s]));
  const linkMeta = navLinks.map((a) => {
    const id = (a.getAttribute("href") || "").replace(/^#/, "");
    const sec = sectionById.get(id);
    const keywords = (a.dataset.keywords || "").toLowerCase();
    const label = (a.textContent || "").toLowerCase();
    const body = sec ? (sec.textContent || "").toLowerCase() : "";
    return { a, li: a.closest("li"), id, sec, haystack: `${label} ${keywords} ${body}` };
  });

  function applyFilter(rawQuery) {
    const q = rawQuery.trim().toLowerCase();
    const terms = q ? q.split(/\s+/).filter(Boolean) : [];
    let matches = 0;

    linkMeta.forEach(({ li, sec, haystack }) => {
      const hit = terms.length === 0 || terms.every((t) => haystack.includes(t));
      if (li) li.classList.toggle("hidden", !hit);
      if (sec) sec.classList.toggle("search-match", terms.length > 0 && hit);
      if (hit) matches++;
    });

    navGroups.forEach((group) => {
      const visibleCount = group.querySelectorAll("li:not(.hidden)").length;
      group.classList.toggle("hidden", visibleCount === 0);
    });

    if (searchStatus) {
      if (!q) {
        searchStatus.textContent = "";
      } else if (matches === 0) {
        searchStatus.textContent = "No matching sections found.";
      } else {
        searchStatus.textContent = `${matches} matching section${matches === 1 ? "" : "s"}`;
      }
    }
  }

  if (searchInput) {
    searchInput.addEventListener("input", () => applyFilter(searchInput.value));
    searchInput.addEventListener("keydown", (e) => {
      if (e.key === "Escape") {
        searchInput.value = "";
        applyFilter("");
        searchInput.blur();
      } else if (e.key === "Enter") {
        const firstVisible = navLinks.find((a) => !a.closest("li")?.classList.contains("hidden"));
        if (firstVisible) {
          firstVisible.click();
          firstVisible.focus();
        }
      }
    });

    // Press '/' anywhere outside inputs to focus docs search
    document.addEventListener("keydown", (e) => {
      if (
        e.key === "/" &&
        !e.ctrlKey &&
        !e.metaKey &&
        !e.altKey &&
        document.activeElement?.tagName !== "INPUT" &&
        document.activeElement?.tagName !== "TEXTAREA"
      ) {
        e.preventDefault();
        searchInput.focus();
        searchInput.select();
      }
    });
  }

  // Scrollspy active link highlighting
  if ("IntersectionObserver" in window && sections.length > 0) {
    const linkById = new Map(
      navLinks.map((a) => [(a.getAttribute("href") || "").replace(/^#/, ""), a]),
    );
    let currentId = sections[0].id;

    const setActive = (id) => {
      if (!id || !linkById.has(id)) return;
      currentId = id;
      navLinks.forEach((a) => a.classList.remove("active"));
      const activeLink = linkById.get(id);
      activeLink?.classList.add("active");
    };

    const observer = new IntersectionObserver(
      (entries) => {
        const visible = entries
          .filter((entry) => entry.isIntersecting)
          .sort((a, b) => a.boundingClientRect.top - b.boundingClientRect.top);
        if (visible.length > 0) {
          setActive(visible[0].target.id);
        }
      },
      { rootMargin: "-90px 0px -65% 0px", threshold: 0.01 },
    );

    sections.forEach((sec) => observer.observe(sec));
    setActive(window.location.hash.replace(/^#/, "") || currentId);
  }
})();
