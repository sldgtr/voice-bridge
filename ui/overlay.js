(() => {
  const hasHost = !!(window.chrome && window.chrome.webview);
  const recent = [];
  let showSource = true;

  function send(cmd, payload = {}) {
    if (hasHost) window.chrome.webview.postMessage(JSON.stringify({ cmd, payload }));
  }

  function escapeHtml(s) {
    return String(s ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  function render() {
    const box = document.getElementById("ov-lines");
    const latest = recent[recent.length - 1];
    if (!latest) {
      box.innerHTML = `<div class="lyric-idle">VoiceBridge 桌面字幕就绪 · 鼠标移入可拖动与调字号</div>`;
      return;
    }

    const ch = latest.channel === "listen" ? "listen" : "speak";
    const who = ch === "listen" ? "对方" : "我";
    const main = latest.trg_text || latest.src_text || "";
    const sub = showSource && latest.trg_text && latest.src_text && latest.trg_text !== latest.src_text
      ? latest.src_text
      : "";

    box.innerHTML = `
      <div class="lyric-main ${ch}"><span class="speaker-pill ${ch}">${who}</span>${escapeHtml(main)}</div>
      ${sub ? `<div class="lyric-sub">${escapeHtml(sub)}</div>` : ""}
    `;
  }

  // Drag from either the handle or the subtitle text itself
  function startDrag(e) {
    if (e.button !== 0 || e.target.closest("button")) return;
    send("overlay_drag", {});
  }

  document.getElementById("drag-handle").addEventListener("mousedown", startDrag);
  document.getElementById("ov-lines").addEventListener("mousedown", startDrag);

  document.getElementById("ov-toggle-master").onclick = () => send("overlay_action", { action: "toggle_master" });
  document.getElementById("ov-bilingual").onclick = () => {
    showSource = !showSource;
    document.getElementById("ov-bilingual").textContent = showSource ? "双语" : "纯译";
    render();
    send("overlay_action", { action: "toggle_bilingual" });
  };
  document.getElementById("ov-font-down").onclick = () => send("overlay_action", { action: "font_down" });
  document.getElementById("ov-font-up").onclick = () => send("overlay_action", { action: "font_up" });
  document.getElementById("ov-lock").onclick = () => send("overlay_action", { action: "lock" });
  document.getElementById("ov-close").onclick = () => send("overlay_action", { action: "hide" });

  if (hasHost) {
    window.chrome.webview.addEventListener("message", (evt) => {
      try {
        const msg = typeof evt.data === "string" ? JSON.parse(evt.data) : evt.data;
        if (msg.event === "transcript_item" && msg.data) {
          const idx = recent.findIndex((x) => x.req_id === msg.data.req_id);
          if (idx >= 0) recent[idx] = msg.data;
          else recent.push(msg.data);
          while (recent.length > 6) recent.shift();
          render();
        } else if (msg.event === "init_state" || msg.event === "state_patch") {
          const rt = msg.data?.runtime;
          const cfg = msg.data?.config;
          if (rt && typeof rt.master_enabled === "boolean") {
            document.getElementById("ov-dot").classList.toggle("on", rt.master_enabled);
            document.getElementById("ov-toggle-master").classList.toggle("active", rt.master_enabled);
            document.getElementById("ov-state").textContent = rt.master_enabled ? "同传中" : "待机";
          }
          if (cfg) {
            if (cfg.overlay_font_size) {
              document.documentElement.style.setProperty("--font-size", `${Math.max(16, cfg.overlay_font_size + 4)}px`);
            }
            if (cfg.overlay_opacity) {
              document.documentElement.style.setProperty("--text-alpha", String(cfg.overlay_opacity));
            }
            if (typeof cfg.overlay_show_source === "boolean") {
              showSource = cfg.overlay_show_source;
              document.getElementById("ov-bilingual").textContent = showSource ? "双语" : "纯译";
              render();
            }
          }
        }
      } catch {}
    });
    send("get_init_state");
  }
})();
