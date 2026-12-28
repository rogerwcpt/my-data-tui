(() => {
  "use strict";

  const SHOTS = [
    {
      src: "assets/screenshots/01-fk-join-autocomplete.png",
      title: "FK-Aware JOIN Autocompletion (Ctrl+Space)",
      desc: "Typing FROM orders o JOIN immediately ranks all 4 explicit Northwind foreign-key joins first — complete with collision-free aliases and ON conditions — alongside the expanded Schema Explorer.",
      alt: "mydatatui showing FK-aware JOIN autocompletion popup on Northwind PostgreSQL database",
    },
    {
      src: "assets/screenshots/02-join-results.png",
      title: "Live Multi-Table JOIN & Paged Results Grid (F9)",
      desc: "500-row DataGrip-style paging in 8 ms across Northwind's 2,155-row 4-table join, with lazy Ctrl+N pagination and F6 numeric-aware sorting.",
      alt: "mydatatui showing live 4-table Northwind JOIN results grid",
    },
    {
      src: "assets/screenshots/03-json-inspector.png",
      title: "Vertical JSONB Cell Inspector (F7)",
      desc: "Inspect structured jsonb/json payloads pretty-printed alongside a full vertical record breakdown for wide tables.",
      alt: "mydatatui showing vertical JSONB cell inspector on Northwind orders",
    },
    {
      src: "assets/screenshots/04-export-modal.png",
      title: "Full Result Set Streaming Export — CSV & Excel (.xlsx) (Ctrl+E)",
      desc: "Export all 2,155 database rows (not just the 500 loaded in the grid) in O(1) memory to CSV, native Excel (.xlsx), JSON, JSONL, or Markdown.",
      alt: "mydatatui Export Results modal with Excel (.xlsx) and full database result set selected",
    },
    {
      src: "assets/screenshots/05-explain-visualizer.png",
      title: "PostgreSQL EXPLAIN (ANALYZE, BUFFERS) Visualizer (Alt+E)",
      desc: "Collapsible query plan tree with actual timings, cost percentages, sequential scan badges, and selected node details — plus SQLite EXPLAIN QUERY PLAN support.",
      alt: "mydatatui EXPLAIN ANALYZE BUFFERS visualizer tree on Northwind 4-table join",
    },
    {
      src: "assets/screenshots/06-destructive-guardrail.png",
      title: "Multi-Tab Editor & Destructive Query Guardrail",
      desc: "UPDATE/DELETE without WHERE, TRUNCATE, and DROP require explicit confirmation with Cancel focused by default — plus per-profile readOnly enforcement.",
      alt: "mydatatui destructive query guardrail confirmation modal for DELETE without WHERE",
    },
  ];

  const CLI_SNIPPETS = {
    query: {
      caption: "Strict stdout/stderr separation & exit code 3 write protection",
      code: `# Pipe JSONL directly to jq (timing prints to stderr only)
mydb-cli query -p northwind "SELECT order_id, freight FROM orders LIMIT 5" --format jsonl | jq .

# Fetch all rows without the default 500-row cap
mydb-cli query -p northwind "SELECT * FROM customers" --all --format table

# Write statements fail with exit code 3 unless --allow-write is passed (always blocked on readOnly)
mydb-cli query -p northwind "UPDATE orders SET freight = 12.50 WHERE order_id = 10248" --allow-write`,
    },
    export: {
      caption: "O(1)-memory full-result-set streaming export (auto-detects format from --out extension)",
      code: `# Export all rows directly to native Excel (.xlsx) — no 500-row cap
mydb-cli query -p northwind --out northwind-orders.xlsx \\
  "SELECT o.order_id, c.company_name, o.ship_country, o.freight FROM orders o JOIN customers c ON c.customer_id = o.customer_id"

# Pipe a .sql script via stdin and stream to CSV or JSONL
cat report.sql | mydb-cli query -p northwind --out report.csv
cat report.sql | mydb-cli query -p northwind --format jsonl --out report.jsonl`,
    },
    explain: {
      caption: "Inspect PostgreSQL EXPLAIN JSON / ANALYZE+BUFFERS, SQLite EXPLAIN QUERY PLAN & schema metadata",
      code: `# Render PostgreSQL EXPLAIN (ANALYZE, BUFFERS) cost & timing tree
mydb-cli explain -p northwind --analyze \\
  "SELECT * FROM orders o JOIN customers c ON c.customer_id = o.customer_id"

# Inspect schema tables or a single table's columns & keys
mydb-cli schema -p northwind --format table
mydb-cli schema -p northwind --table public.orders --format json`,
    },
    complete: {
      caption: "Debug Completion Engine v2, function signatures & optional postgres-language-server linting",
      code: `# FK-aware JOIN completion (live DB or offline --schema-file)
mydb-cli complete -p northwind --sql "SELECT * FROM orders o JOIN " --format json

# Function signature help at cursor
mydb-cli complete -p northwind --sql "SELECT date_trunc('day', " --signature

# Lint SQL via optional postgres-language-server JSON-RPC bridge
mydb-cli lint "SELECT FROM orders" --format table`,
    },
    sqlite: {
      caption: "First-class SQLite support using the exact same CLI commands & profiles.json",
      code: `# List & validate mixed PostgreSQL + SQLite profiles
mydb-cli profiles list
mydb-cli profiles validate

# Query, explain, introspect & complete against SQLite files
mydb-cli schema -p local-sqlite --format table
mydb-cli explain -p local-sqlite "SELECT * FROM orders WHERE user_id = 1"
mydb-cli query -p local-sqlite "SELECT * FROM orders" --out orders.xlsx`,
    },
  };

  let activeShotIndex = 0;

  const shotImg = document.getElementById("shot-img");
  const shotTitle = document.getElementById("shot-title");
  const shotDesc = document.getElementById("shot-desc");
  const shotTabs = Array.from(document.querySelectorAll(".shot-tab"));
  const shotThumbs = Array.from(document.querySelectorAll(".thumb"));

  function setShot(index) {
    activeShotIndex = (index + SHOTS.length) % SHOTS.length;
    const shot = SHOTS[activeShotIndex];
    if (shotImg) {
      shotImg.src = shot.src;
      shotImg.alt = shot.alt;
    }
    if (shotTitle) shotTitle.textContent = shot.title;
    if (shotDesc) shotDesc.textContent = shot.desc;

    shotTabs.forEach((el) => {
      const match = Number(el.dataset.shot) === activeShotIndex;
      el.classList.toggle("is-active", match);
      el.setAttribute("aria-selected", String(match));
    });

    shotThumbs.forEach((el) => {
      el.classList.toggle("is-active", Number(el.dataset.shot) === activeShotIndex);
    });
  }

  shotTabs.forEach((btn) => {
    btn.addEventListener("click", () => setShot(Number(btn.dataset.shot)));
  });

  shotThumbs.forEach((btn) => {
    btn.addEventListener("click", () => setShot(Number(btn.dataset.shot)));
  });

  // Lightbox
  const lightbox = document.getElementById("lightbox");
  const lbImg = document.getElementById("lightbox-img");
  const lbTitle = document.getElementById("lightbox-title");

  function openLightbox(index) {
    setShot(index);
    const shot = SHOTS[activeShotIndex];
    if (!lightbox || !lbImg || !lbTitle) return;
    lbImg.src = shot.src;
    lbImg.alt = shot.alt;
    lbTitle.textContent = shot.title;
    lightbox.hidden = false;
    document.body.style.overflow = "hidden";
  }

  function closeLightbox() {
    if (!lightbox) return;
    lightbox.hidden = true;
    document.body.style.overflow = "";
  }

  document.getElementById("shot-frame-btn")?.addEventListener("click", () => openLightbox(activeShotIndex));
  document.getElementById("shot-zoom-btn")?.addEventListener("click", () => openLightbox(activeShotIndex));
  document.querySelectorAll("[data-open-shot]").forEach((btn) => {
    btn.addEventListener("click", () => openLightbox(Number(btn.getAttribute("data-open-shot"))));
  });
  document.querySelectorAll("[data-close-lightbox]").forEach((el) => {
    el.addEventListener("click", closeLightbox);
  });
  document.getElementById("lb-prev")?.addEventListener("click", () => openLightbox(activeShotIndex - 1));
  document.getElementById("lb-next")?.addEventListener("click", () => openLightbox(activeShotIndex + 1));

  document.addEventListener("keydown", (e) => {
    if (lightbox && !lightbox.hidden) {
      if (e.key === "Escape") closeLightbox();
      if (e.key === "ArrowLeft") openLightbox(activeShotIndex - 1);
      if (e.key === "ArrowRight") openLightbox(activeShotIndex + 1);
    }
  });

  // CLI tabs
  const cliTabs = Array.from(document.querySelectorAll(".cli-tab"));
  const cliCode = document.getElementById("cli-code");
  const cliCaption = document.getElementById("cli-caption");

  cliTabs.forEach((tab) => {
    tab.addEventListener("click", () => {
      const key = tab.dataset.cli;
      const entry = key ? CLI_SNIPPETS[key] : null;
      if (!entry) return;
      cliTabs.forEach((t) => {
        const active = t === tab;
        t.classList.toggle("is-active", active);
        t.setAttribute("aria-selected", String(active));
      });
      if (cliCaption) cliCaption.textContent = entry.caption;
      if (cliCode) cliCode.textContent = entry.code;
    });
  });

  // Shortcut filter
  const filterInput = document.getElementById("shortcut-filter");
  const shortcutItems = Array.from(document.querySelectorAll(".shortcut-item"));
  const shortcutCount = document.getElementById("shortcut-count");

  function updateShortcutCount() {
    const visible = shortcutItems.filter((item) => !item.classList.contains("is-hidden")).length;
    if (shortcutCount) {
      shortcutCount.textContent = `${visible} shortcut${visible === 1 ? "" : "s"}`;
    }
  }

  filterInput?.addEventListener("input", () => {
    const q = filterInput.value.trim().toLowerCase();
    shortcutItems.forEach((item) => {
      const hay = (item.dataset.search || "") + " " + (item.textContent || "").toLowerCase();
      item.classList.toggle("is-hidden", q.length > 0 && !hay.includes(q));
    });
    updateShortcutCount();
  });
  updateShortcutCount();

  // Copy buttons
  document.querySelectorAll("[data-copy-target]").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const targetId = btn.getAttribute("data-copy-target");
      const target = targetId ? document.getElementById(targetId) : null;
      if (!target) return;
      const text = target.textContent || "";
      try {
        await navigator.clipboard.writeText(text);
        const orig = btn.textContent;
        btn.textContent = "Copied!";
        btn.classList.add("copied");
        setTimeout(() => {
          btn.textContent = orig;
          btn.classList.remove("copied");
        }, 1400);
      } catch {
        // Fallback for non-HTTPS file:// contexts
        const ta = document.createElement("textarea");
        ta.value = text;
        document.body.appendChild(ta);
        ta.select();
        document.execCommand("copy");
        document.body.removeChild(ta);
      }
    });
  });

  // Dark / Light theme toggle (mirrors F8 in mydatatui)
  const themeBtn = document.getElementById("theme-toggle");
  const root = document.documentElement;

  function applyTheme(theme) {
    root.setAttribute("data-theme", theme);
    if (themeBtn) {
      const icon = themeBtn.querySelector(".theme-icon");
      const label = themeBtn.querySelector(".theme-label");
      if (icon) icon.textContent = theme === "dark" ? "☀" : "☾";
      if (label) label.textContent = theme === "dark" ? "Light" : "Dark";
    }
  }

  try {
    const saved = localStorage.getItem("mydb-site-theme");
    if (saved === "light" || saved === "dark") {
      applyTheme(saved);
    }
  } catch {
    // Ignore storage errors on file://
  }

  themeBtn?.addEventListener("click", () => {
    const next = root.getAttribute("data-theme") === "dark" ? "light" : "dark";
    applyTheme(next);
    try {
      localStorage.setItem("mydb-site-theme", next);
    } catch {
      // Ignore
    }
  });
})();
