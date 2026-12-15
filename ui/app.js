/* ==========================================================================
   VoiceBridge Studio v2 — Minimalist Cockpit Controller
   ========================================================================== */
(() => {
  const hasHost = !!(window.chrome && window.chrome.webview);

  const DEFAULT_VOICES = [
    { id: "af_alloy", name: "Alloy (英文女)", lang: "en" },
    { id: "af_heart", name: "Heart (英文女)", lang: "en" },
    { id: "am_adam", name: "Adam (英文男)", lang: "en" },
    { id: "zf_xiaoxiao", name: "晓晓 (中文女)", lang: "zh" },
    { id: "zf_xiaoyi", name: "晓伊 (中文女)", lang: "zh" },
    { id: "zm_yunxi", name: "云希 (中文男)", lang: "zh" },
  ];

  const LANG_LABEL = { zh: "中文", en: "英文", ja: "日文", ko: "韩文" };

  const state = {
    config: {
      server_url: "ws://127.0.0.1:18100/ws/bridge",
      server_token: "",
      speak_enabled: true,
      speak_tts_enabled: true,
      speak_input_device_id: "",
      speak_output_device_id: "",
      speak_mode: "fixed",
      speak_src_lang: "zh",
      speak_trg_lang: "en",
      speak_voice: "af_alloy",
      speak_voice_alt: "zf_xiaoxiao",
      speak_gate_db: -38,
      speak_pause_ms: 700,
      speak_monitor_local: false,
      echo_guard_enabled: true,
      highpass_enabled: true,
      ptt_enabled: false,
      hotkey_speak: "Ctrl+Alt+M",
      hotkey_overlay: "Ctrl+Alt+L",
      ptt_key: "F9",
      listen_enabled: true,
      listen_tts_enabled: true,
      listen_processes: ["Weixin.exe"],
      listen_system_loopback: false,
      listen_output_device_id: "",
      listen_mode: "fixed",
      listen_src_lang: "en",
      listen_trg_lang: "zh",
      listen_asr_model: "auto",
      listen_voice: "zf_xiaoxiao",
      listen_voice_alt: "af_alloy",
      listen_gate_db: -42,
      listen_pause_ms: 650,
      tts_speed: 1.05,
      overlay_opacity: 0.95,
      overlay_font_size: 20,
      overlay_click_through: false,
      overlay_show_source: true,
    },
    devices: { inputs: [], outputs: [] },
    audio_apps: [],
    vbcable: { installed: false, installer_bundled: false },
    connection: { state: "connecting", url: "ws://127.0.0.1:18100/ws/bridge", rtt_ms: null, error: null },
    engine_mode: "cloud_bailian",
    server_engines: {},
    voices: DEFAULT_VOICES,
    cloud_config: {
      engine_mode: "cloud_bailian",
      tts_provider: "bailian",
      translation_style: "casual",
      dashscope_api_key: "",
      dashscope_region: "cn-beijing",
      dashscope_workspace: "",
      minimax_api_key: "",
      minimax_region: "cn",
      translation_terms: [],
      cloned_voices: [],
      copilot_enabled: false,
      copilot_guard_mode: "bypass",
      copilot_model: "gpt-6-luna",
      copilot_contact_id: 1,
      copilot_auto_save_voice: false,
    },
    copilot: {
      oauth_ready: false,
      email: "",
      contacts: [],
      contact_detail: null,
      suggestions: [],
      risks: {},
      intercepts: {},
      auto_sync_chat: false,
    },
    voice_record: { recording: false, ready: false, seconds: 0, peak: 0 },
    picked_audio: null,
    clone_busy: false,
    runtime: {
      master_enabled: false,
      speak_active: false,
      listen_active: false,
      ptt_held: false,
      overlay_visible: false,
      global_mic_takeover: false,
      previous_default_mic_name: "",
      listen_bound_apps: [],
      listen_sample_seconds: 0,
      hotkeys: {},
      alerts: [],
    },
  };

  const transcriptNodes = new Map();
  const $ = (id) => document.getElementById(id);

  function send(cmd, payload = {}) {
    if (hasHost) window.chrome.webview.postMessage(JSON.stringify({ cmd, payload }));
  }

  function patchConfig(partial) {
    Object.assign(state.config, partial);
    send("update_config", partial);
    renderAll();
  }

  function dbToPercent(db) {
    const clamped = Math.max(-60, Math.min(0, Number(db) || -60));
    return ((clamped + 60) / 60) * 100;
  }

  function levelToPercent(linear) {
    if (!linear || linear <= 0.0005) return 0;
    const db = 20 * Math.log10(Math.min(1, linear));
    return Math.max(0, Math.min(100, dbToPercent(db)));
  }

  function escapeHtml(s) {
    return String(s ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function showToast(message, level = "info") {
    const stack = $("toast-stack");
    const el = document.createElement("div");
    el.className = `toast ${level}`;
    el.textContent = message;
    stack.appendChild(el);
    setTimeout(() => {
      el.style.opacity = "0";
      el.style.transition = "opacity 0.25s";
      setTimeout(() => el.remove(), 260);
    }, 3000);
  }

  function renderTopbar() {
    const rt = state.runtime;
    const btnMaster = $("btn-master");
    btnMaster.classList.toggle("is-on", !!rt.master_enabled);
    btnMaster.classList.toggle("is-ptt", !!rt.master_enabled && !!state.config.ptt_enabled && !!rt.ptt_held);

    if (!rt.master_enabled) {
      $("master-label").textContent = "同传已关闭 · 点击开启";
    } else if (state.config.ptt_enabled) {
      $("master-label").textContent = rt.ptt_held ? "正在按住说话 · ON AIR" : "待命 · 按住热键说";
    } else {
      $("master-label").textContent = "同传运行中 · ON AIR";
    }

    // Global Mic Takeover button
    const takeOn = !!rt.global_mic_takeover;
    $("btn-takeover").classList.toggle("active", takeOn);
    $("led-takeover").className = `led ${takeOn ? "ready" : ""}`;
    $("label-takeover").textContent = takeOn ? "已接管系统麦 · 他软发译音" : "全局接管系统麦";

    // Brand subtitle & mode awareness
    const url = state.connection.url || state.config.server_url || "";
    const isLocal = url.includes("127.0.0.1") || url.includes("localhost");
    const isCloud = (state.engine_mode || state.cloud_config.engine_mode || "cloud_bailian") === "cloud_bailian"
      || !!state.server_engines.cloud_asr;
    const ttsProv = state.cloud_config.tts_provider || "bailian";
    if (isCloud) {
      $("brand-mode-text").textContent = ttsProv === "minimax"
        ? (isLocal ? "百炼听译 + MiniMax 声线 · 并发" : "远程云端 · MiniMax 声线")
        : (isLocal ? "阿里云百炼 · 双路并发流式同传" : "远程云端 · 百炼流式同传");
    } else {
      $("brand-mode-text").textContent = isLocal ? "本机 Vulkan · 离线双通道" : "远程算力接入 · 离线同传";
    }
    $("footer-server-url").textContent = url.replace(/\?.*$/, "");

    $("cloud-engines-view").style.display = isCloud ? "flex" : "none";
    $("local-engines-view").style.display = isCloud ? "none" : "flex";

    // Single unified health pill
    const cs = state.connection.state || "disconnected";
    let hasErr = cs === "disconnected" || cs === "auth_failed";
    let hasWarn = cs === "connecting";
    let hasUnconfigured = false;

    if (isCloud) {
      $("name-cloud-tts").textContent = ttsProv === "minimax" ? "MiniMax 2.8" : "千问 / CosyVoice";
      const cloudEntries = [
        ["cloud_asr", "led-cloud-asr", "lat-cloud-asr"],
        ["cloud_mt", "led-cloud-mt", "lat-cloud-mt"],
        ["cloud_tts", "led-cloud-tts", "lat-cloud-tts"],
      ];
      for (const [k, ledId, latId] of cloudEntries) {
        const info = state.server_engines[k];
        const st = info?.status || (cs === "connected" ? "starting" : "disconnected");
        const ledClass = st === "unconfigured" ? "starting" : st;
        $(ledId).className = `led ${ledClass}`;
        $(latId).textContent = info?.latency_ms != null ? `${info.latency_ms}ms` : (st === "unconfigured" ? "未配Key" : "--");
        if (st === "error") hasErr = true;
        else if (st === "unconfigured") { hasWarn = true; hasUnconfigured = true; }
        else if (st !== "ready") hasWarn = true;
      }
    } else {
      const engEntries = [
        ["stt_qwen3", "led-qwen3"],
        ["stt_moonshine", "led-moonshine"],
        ["hy_mt", "led-hymt"],
        ["tts_kokoro", "led-kokoro"],
      ];
      for (const [k, ledId] of engEntries) {
        const st = state.server_engines[k]?.status || (cs === "connected" ? "starting" : "disconnected");
        $(ledId).className = `led ${st}`;
        if (st === "error") hasErr = true;
        else if (st !== "ready") hasWarn = true;
      }
    }

    const chip = $("chip-health");
    chip.classList.toggle("has-err", hasErr);
    chip.classList.toggle("has-warn", !hasErr && hasWarn);
    $("led-health").className = `led ${hasErr ? "error" : (hasWarn ? "starting" : "ready")}`;

    if (cs === "auth_failed") $("label-health").textContent = "算力密钥错误";
    else if (cs === "disconnected") $("label-health").textContent = "算力服务端未连";
    else if (cs === "connecting") $("label-health").textContent = "连接算力中…";
    else if (hasErr) $("label-health").textContent = "有引擎异常 · 点此处理";
    else if (hasUnconfigured) $("label-health").textContent = "待填百炼 Key · 点此配置";
    else if (hasWarn) $("label-health").textContent = "引擎预热中…";
    else $("label-health").textContent = state.connection.rtt_ms != null
      ? `${isCloud ? "云端" : "算力"}就绪 · ${state.connection.rtt_ms}ms`
      : (isCloud ? "云端就绪" : "算力就绪");

    $("btn-overlay").classList.toggle("is-active", !!rt.overlay_visible);

    // Real active hotkeys in footer
    const hk = rt.hotkeys || {};
    $("kbd-master").textContent = hk.active_speak_hotkey || state.config.hotkey_speak || "Ctrl+Alt+M";
    $("kbd-overlay").textContent = hk.active_overlay_hotkey || state.config.hotkey_overlay || "Ctrl+Alt+L";
    $("kbd-ptt").textContent = state.config.ptt_key || "F9";
  }

  function renderAlerts() {
    const strip = $("alert-strip");
    const alerts = [];

    if (!state.vbcable.installed) {
      alerts.push({
        level: "warn",
        code: "NO_VBCABLE",
        message: "未检测到虚拟声卡 VB-Cable，其他软件无法接收你的英文语音。",
        actionLabel: "打开 VB-CABLE 官网",
        actionCmd: "install_vbcable",
      });
    }
    if (state.runtime.master_enabled && !state.config.speak_enabled) {
      alerts.push({
        level: "warn",
        code: "SPEAK_CHANNEL_PAUSED",
        message: "「我说话」通道当前已关闭，对方暂时听不到你的翻译语音。",
        actionLabel: "开启我说话",
        actionFn: () => { state.config.speak_enabled = true; send("toggle_channel", { channel: "speak", enabled: true }); renderAll(); },
      });
    }
    if (state.runtime.master_enabled && state.config.speak_enabled && !state.config.speak_tts_enabled) {
      alerts.push({
        level: "error",
        code: "SPEAK_TTS_OFF",
        message: "发声通道「发声」开关已关闭——对方现在听不到你的翻译语音！",
        actionLabel: "立即开启发声",
        actionFn: () => patchConfig({ speak_tts_enabled: true }),
      });
    }
    if (hasLoadedVoices()) {
      const voiceIds = new Set(activeVoices().map((v) => v.id));
      if (state.config.speak_voice && !voiceIds.has(state.config.speak_voice)) {
        alerts.push({
          level: "error",
          code: "SPEAK_VOICE_MISSING",
          message: `发声音色「${state.config.speak_voice}」已不存在或与当前模式不匹配，请重新选择。`,
          actionLabel: "选择音色",
          actionFn: () => focusChannelVoice("speak"),
        });
      }
      if (state.config.listen_voice && !voiceIds.has(state.config.listen_voice)) {
        alerts.push({
          level: "error",
          code: "LISTEN_VOICE_MISSING",
          message: `耳机播报音色「${state.config.listen_voice}」已不存在或与当前模式不匹配，请重新选择。`,
          actionLabel: "选择音色",
          actionFn: () => focusChannelVoice("listen"),
        });
      }
    }

    const seen = new Set(alerts.map((a) => a.code));
    for (const a of state.runtime.alerts || []) {
      if (seen.has(a.code)) continue;
      seen.add(a.code);
      const item = { ...a };
      if (a.code === "DEFAULT_MIC_STILL_VBCABLE") {
        item.actionLabel = "一键还原物理麦";
        item.actionCmd = "restore_default_mic";
      } else if (a.code === "SERVER_OFFLINE" || a.code === "AUTH_FAILED") {
        item.actionLabel = "检查连接";
        item.actionFn = () => openModal("modal-remote");
      }
      alerts.push(item);
    }

    strip.innerHTML = "";
    for (const a of alerts) {
      const div = document.createElement("div");
      div.className = `alert-banner ${a.level === "error" ? "error" : "warn"}`;
      div.innerHTML = `<div class="alert-banner-left"><span class="alert-tag">${a.level === "error" ? "告警" : "提示"}</span><span>${escapeHtml(a.message)}</span></div>`;
      if (a.actionLabel) {
        const btn = document.createElement("button");
        btn.className = `btn btn-xs ${a.level === "error" ? "btn-danger" : "btn-warn"}`;
        btn.textContent = a.actionLabel;
        btn.onclick = () => {
          if (a.actionFn) a.actionFn();
          else if (a.actionCmd) send(a.actionCmd, {});
        };
        div.appendChild(btn);
      }
      strip.appendChild(div);
    }
  }

  function isCloudMode() {
    return (state.engine_mode || state.cloud_config?.engine_mode || "cloud_bailian") === "cloud_bailian"
      || !!state.server_engines?.cloud_asr;
  }

  function hasLoadedVoices() {
    return Array.isArray(state.voices) && state.voices.length > 0 && state.voices !== DEFAULT_VOICES;
  }

  function activeVoices() {
    if (Array.isArray(state.voices) && state.voices.length) return state.voices;
    return isCloudMode() ? [] : DEFAULT_VOICES;
  }

  function voiceDisplayLabel(voiceId) {
    if (!voiceId) return { text: "未选择", missing: true };
    const found = activeVoices().find((v) => v.id === voiceId);
    if (found) {
      const ver = found.model?.includes("3.1") ? " · 3.1" : (found.model?.includes("3.5") ? " · 3.5" : "");
      return { text: `${found.name || found.id}${ver}`, missing: false };
    }
    if (!hasLoadedVoices() && isCloudMode()) return { text: "加载中…", missing: false };
    return { text: "⚠ 音色已失效", missing: true };
  }

  function focusChannelVoice(channel) {
    const drawer = $(channel === "speak" ? "drawer-speak" : "drawer-listen");
    const btn = $(channel === "speak" ? "btn-toggle-speak-drawer" : "btn-toggle-listen-drawer");
    const sel = $(channel === "speak" ? "sel-speak-voice" : "sel-listen-voice");
    if (!drawer.classList.contains("open")) {
      drawer.classList.add("open");
      btn.textContent = "收起调音 ▴";
    }
    sel.focus();
  }

  function populateSelect(el, items, selectedVal, emptyText, keepMissingSelected = false) {
    const target = selectedVal ?? "";
    const sig = JSON.stringify([items.map((i) => [i.id, i.label || i.name]), target, !!keepMissingSelected]);
    const hasMatch = !target || items.some((i) => i.id === target);
    if (document.activeElement === el) return;
    if (el.dataset.selectSig === sig && el.value === target) {
      el.classList.toggle("invalid", keepMissingSelected && !hasMatch && items.length > 0);
      return;
    }
    el.dataset.selectSig = sig;
    el.innerHTML = "";
    if (!items || !items.length) {
      const opt = document.createElement("option");
      opt.value = "";
      opt.textContent = emptyText || "加载中…";
      el.appendChild(opt);
      el.classList.remove("invalid");
      return;
    }
    if (keepMissingSelected && target && !hasMatch) {
      const missingOpt = document.createElement("option");
      missingOpt.value = target;
      missingOpt.textContent = `⚠ 已失效/未知 (${target.slice(0, 18)}…)`;
      missingOpt.selected = true;
      el.appendChild(missingOpt);
    }
    for (const item of items) {
      const opt = document.createElement("option");
      opt.value = item.id;
      opt.textContent = item.label || item.name;
      if (item.id === target) opt.selected = true;
      el.appendChild(opt);
    }
    el.classList.toggle("invalid", keepMissingSelected && !!target && !hasMatch);
  }

  function renderControls() {
    const cfg = state.config;

    // Titles reflecting live direction
    const spSrc = LANG_LABEL[cfg.speak_src_lang] || cfg.speak_src_lang;
    const spTrg = LANG_LABEL[cfg.speak_trg_lang] || cfg.speak_trg_lang;
    $("speak-title-text").textContent = cfg.speak_mode === "auto_bi"
      ? `${spSrc} ↔ ${spTrg} 自动互译 · 送给对方`
      : `${spSrc} → ${spTrg} · 送给对方`;

    const lsSrc = LANG_LABEL[cfg.listen_src_lang] || cfg.listen_src_lang;
    const lsTrg = LANG_LABEL[cfg.listen_trg_lang] || cfg.listen_trg_lang;
    $("listen-title-text").textContent = cfg.listen_mode === "auto_bi"
      ? `${lsSrc} ↔ ${lsTrg} 自动互译 · 念进耳机`
      : `${lsSrc} → ${lsTrg} · 念进耳机`;

    // Devices
    populateSelect(
      $("sel-speak-in"),
      state.devices.inputs.map((d) => ({ id: d.id, label: d.is_default ? `${d.name} (系统默认)` : d.name })),
      cfg.speak_input_device_id,
      "未检测到麦克风"
    );
    const outItems = state.devices.outputs.map((d) => ({
      id: d.id,
      label: d.is_vbcable ? `★ ${d.name} [虚拟麦]` : (d.is_default ? `${d.name} (默认)` : d.name),
    }));
    populateSelect($("sel-speak-out"), outItems, cfg.speak_output_device_id, "未检测到输出设备");
    populateSelect($("sel-listen-out"), outItems, cfg.listen_output_device_id, "未检测到耳机");

    const voiceItems = activeVoices().map((v) => {
      const ver = v.model?.includes("3.1") ? " [3.1]" : (v.model?.includes("3.5") ? " [v3.5]" : "");
      return { id: v.id, label: `${v.name || v.id}${v.owner ? ver : ""}` };
    });
    populateSelect($("sel-speak-voice"), voiceItems, cfg.speak_voice, "云端音色加载中…", true);
    populateSelect($("sel-listen-voice"), voiceItems, cfg.listen_voice, "云端音色加载中…", true);

    const spVoiceInfo = voiceDisplayLabel(cfg.speak_voice);
    $("btn-speak-voice-pill").textContent = `音色：${spVoiceInfo.text}`;
    $("btn-speak-voice-pill").classList.toggle("invalid", spVoiceInfo.missing);
    const lsVoiceInfo = voiceDisplayLabel(cfg.listen_voice);
    $("btn-listen-voice-pill").textContent = `音色：${lsVoiceInfo.text}`;
    $("btn-listen-voice-pill").classList.toggle("invalid", lsVoiceInfo.missing);

    $("sw-speak-enabled").checked = !!cfg.speak_enabled;
    $("sw-listen-enabled").checked = !!cfg.listen_enabled;
    $("sw-speak-tts").checked = !!cfg.speak_tts_enabled;
    $("sw-listen-tts").checked = !!cfg.listen_tts_enabled;
    $("sw-speak-monitor").checked = !!cfg.speak_monitor_local;
    $("sw-echo-guard").checked = !!cfg.echo_guard_enabled;
    $("sw-ptt").checked = !!cfg.ptt_enabled;
    $("sw-listen-system").checked = !!cfg.listen_system_loopback;

    $("speak-gate-slider").value = cfg.speak_gate_db;
    $("speak-gate-val").textContent = `${cfg.speak_gate_db} dB`;
    $("speak-gate-marker").style.left = `${dbToPercent(cfg.speak_gate_db)}%`;

    $("cfg-listen-gate").value = cfg.listen_gate_db;
    $("val-listen-gate").textContent = `${cfg.listen_gate_db}`;
    $("listen-gate-val").textContent = `${cfg.listen_gate_db} dB`;
    $("listen-gate-marker").style.left = `${dbToPercent(cfg.listen_gate_db)}%`;

    const spKey = `${cfg.speak_mode}:${cfg.speak_src_lang}:${cfg.speak_trg_lang}`;
    if ([...$("sel-speak-mode").options].some((o) => o.value === spKey)) $("sel-speak-mode").value = spKey;
    const lsKey = `${cfg.listen_mode}:${cfg.listen_src_lang}:${cfg.listen_trg_lang}`;
    if ([...$("sel-listen-mode").options].some((o) => o.value === lsKey)) $("sel-listen-mode").value = lsKey;
    $("sel-listen-asr").value = cfg.listen_asr_model || "auto";

    $("cfg-speak-pause").value = cfg.speak_pause_ms;
    $("val-speak-pause").textContent = `${cfg.speak_pause_ms}`;
    $("cfg-listen-pause").value = cfg.listen_pause_ms;
    $("val-listen-pause").textContent = `${cfg.listen_pause_ms}`;
    $("cfg-tts-speed").value = cfg.tts_speed;
    $("val-tts-speed").textContent = `${Number(cfg.tts_speed).toFixed(2)}x`;
    $("cfg-highpass").checked = !!cfg.highpass_enabled;
    $("cfg-hotkey-speak").value = cfg.hotkey_speak || "Ctrl+Alt+M";
    $("cfg-hotkey-overlay").value = cfg.hotkey_overlay || "Ctrl+Alt+L";
    $("cfg-overlay-opacity").value = Math.round((cfg.overlay_opacity || 0.95) * 100);
    $("val-overlay-opacity").textContent = `${Math.round((cfg.overlay_opacity || 0.95) * 100)}%`;
    $("cfg-overlay-font").value = cfg.overlay_font_size || 20;
    $("val-overlay-font").textContent = `${cfg.overlay_font_size || 20}px`;
    $("cfg-overlay-clickthrough").checked = !!cfg.overlay_click_through;
    $("cfg-overlay-bilingual").checked = cfg.overlay_show_source !== false;

    const spInName = state.devices.inputs.find((d) => d.id === cfg.speak_input_device_id)?.name || "物理麦克风";
    const spOutName = state.devices.outputs.find((d) => d.id === cfg.speak_output_device_id)?.name || "虚拟麦";
    $("speak-route-summary").textContent = `${spInName} → ${spOutName}`;

    const lsOutName = state.devices.outputs.find((d) => d.id === cfg.listen_output_device_id)?.name || "耳机";
    const lsSourceLabel = cfg.listen_system_loopback
      ? "整机扬声器"
      : (cfg.listen_processes?.length ? cfg.listen_processes.join(" + ") : "未选软件");
    $("listen-route-summary").textContent = `${lsSourceLabel} → ${lsOutName}`;

    const vbOk = !!state.vbcable.installed;
    $("vbcable-footer-status").textContent = vbOk ? "VB-Cable 就绪" : "⚠ 未装 VB-Cable";
    $("vbcable-footer-status").style.color = vbOk ? "#6ee7b7" : "#fde68a";
    $("vb-modal-desc").innerHTML = vbOk
      ? "已检测到 <strong>VB-Audio Virtual Cable</strong>。点击顶部「全局接管系统麦」即可让所有使用系统默认麦的软件直接发送英文语音；若软件单独锁死了麦，请在软件里选 <strong>CABLE Output</strong>。"
      : "尚未安装虚拟声卡，点击下方按钮前往官网下载驱动。";

    // Listen clean-speech sample buffer bar
    const sampleSec = Number(state.runtime.listen_sample_seconds || 0);
    const pct = Math.min(100, (sampleSec / 15) * 100);
    $("listen-sample-label").textContent = `${sampleSec.toFixed(1)}s / 15s`;
    $("listen-sample-bar").style.width = `${pct}%`;
    $("listen-sample-dot").classList.toggle("ready", sampleSec >= 5);
    $("btn-quick-clone-her").textContent = sampleSec >= 5 ? "截取复刻她的声线" : `缓存 ${sampleSec.toFixed(1)}s (<5s)`;
    $("her-cache-seconds").textContent = `${sampleSec.toFixed(1)}s`;
    $("her-cache-bar").style.width = `${pct}%`;
    $("her-cache-text").textContent = sampleSec >= 5
      ? "已凑够清晰语音片段，可立即截取并复刻她的声线"
      : `当前已缓存 ${sampleSec.toFixed(1)} 秒（还需凑够 5.0 秒）`;
    $("btn-clone-her-sample").disabled = state.clone_busy || sampleSec < 5;
  }

  function renderVoiceRecord() {
    const rec = state.voice_record || {};
    const sec = Number(rec.seconds || 0).toFixed(1);
    $("rec-seconds").textContent = `${sec}s / 20.0s`;
    $("rec-peak-bar").style.width = `${rec.recording ? levelToPercent(rec.peak) : (rec.ready ? 100 : 0)}%`;
    if (rec.recording) {
      $("rec-status-text").textContent = "正在录音… 请用平时语速自然说 8~15 秒";
      $("btn-rec-toggle").textContent = "停止录制";
      $("btn-rec-toggle").className = "btn btn-danger";
    } else if (rec.ready) {
      $("rec-status-text").textContent = `已完成干声录制（${sec}s），可点击提交复刻`;
      $("btn-rec-toggle").textContent = "重新录制";
      $("btn-rec-toggle").className = "btn";
    } else {
      $("rec-status-text").textContent = "准备就绪 · 点击开始录制";
      $("btn-rec-toggle").textContent = "开始录制干声";
      $("btn-rec-toggle").className = "btn btn-primary";
    }
    $("btn-clone-recorded").disabled = state.clone_busy || rec.recording || !rec.ready;
    $("btn-clone-picked").disabled = state.clone_busy || !state.picked_audio;
  }

  function renderCloudTerms() {
    const list = $("terms-list");
    const terms = state.cloud_config.translation_terms || [];
    list.innerHTML = "";
    if (!terms.length) {
      list.innerHTML = `<span style="font-size:11px;color:var(--text-muted)">暂无词条，可添加你们的昵称或游戏常用词</span>`;
      return;
    }
    terms.forEach((t, idx) => {
      const chip = document.createElement("span");
      chip.className = "term-chip";
      chip.innerHTML = `<span>${escapeHtml(t.source)} → ${escapeHtml(t.target)}</span>`;
      const del = document.createElement("button");
      del.type = "button";
      del.textContent = "×";
      del.title = "移除此词条";
      del.onclick = () => {
        state.cloud_config.translation_terms.splice(idx, 1);
        renderCloudTerms();
      };
      chip.appendChild(del);
      list.appendChild(chip);
    });
  }

  function renderCloudConfig() {
    const cc = state.cloud_config || {};
    $("cfg-engine-mode").value = cc.engine_mode || "cloud_bailian";
    $("cfg-tts-provider").value = cc.tts_provider || "bailian";
    $("cfg-translation-style").value = cc.translation_style || "casual";
    $("cfg-dashscope-region").value = cc.dashscope_region || "cn-beijing";
    $("cfg-dashscope-workspace").value = cc.dashscope_workspace || "";
    $("cfg-minimax-region").value = cc.minimax_region || "cn";
    const hasDs = !!cc.dashscope_api_key;
    $("lbl-dashscope-status").textContent = hasDs ? "已配置 (****)" : "未配置";
    $("lbl-dashscope-status").style.color = hasDs ? "#86efac" : "#fde68a";
    const hasMm = !!cc.minimax_api_key;
    $("lbl-minimax-status").textContent = hasMm ? "已配置 (****)" : "未配置";
    $("lbl-minimax-status").style.color = hasMm ? "#86efac" : "var(--text-muted)";
    renderCloudTerms();
    renderClonedVoices();
  }

  function formatShortTime(iso) {
    if (!iso) return "";
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return "";
    const pad = (n) => String(n).padStart(2, "0");
    return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
  }

  function modelBadgeLabel(model) {
    if (!model) return "";
    if (model.includes("3.1")) return "Qwen 3.1";
    if (model.includes("3.5")) return "CosyVoice 3.5";
    if (model.includes("speech-2.8")) return "Speech 2.8";
    return model;
  }

  function renderClonedVoices() {
    const box = $("cloned-voice-list");
    const list = state.cloud_config?.cloned_voices?.length
      ? [...state.cloud_config.cloned_voices].reverse()
      : (state.voices || []).filter((v) => v.owner);
    if (!list.length) {
      box.innerHTML = `<div class="section-desc">暂无已复刻声线，上方录制、截取或导入一段音频即可生成。</div>`;
      return;
    }
    const ownerLabel = { me: "我的", her: "她的", custom: "自定义" };
    const provLabel = { bailian: "百炼", minimax: "MiniMax" };
    box.innerHTML = "";
    for (const v of list) {
      const row = document.createElement("div");
      row.className = "cloned-item";
      const info = document.createElement("div");
      info.className = "cloned-item-info";
      const verLabel = modelBadgeLabel(v.model);
      const timeLabel = formatShortTime(v.created_at);
      info.innerHTML = `
        <span class="cloned-name">${escapeHtml(v.name || v.id)}</span>
        <span class="badge-tag ${escapeHtml(v.owner || "")}">${escapeHtml(ownerLabel[v.owner] || "专属")}</span>
        <span class="badge-tag">${escapeHtml(provLabel[v.provider] || v.provider || "")}</span>
        ${verLabel ? `<span class="badge-tag ver">${escapeHtml(verLabel)}</span>` : ""}
        ${timeLabel ? `<span class="cloned-meta mono">${escapeHtml(timeLabel)}</span>` : ""}
      `;
      const actions = document.createElement("div");
      actions.className = "cloned-actions";

      const btnTest = document.createElement("button");
      btnTest.type = "button";
      btnTest.className = "btn btn-xs";
      btnTest.textContent = "试听";
      btnTest.title = "在耳机里试听这条声线";
      btnTest.onclick = () => {
        showToast(`正在生成「${v.name || v.id}」试听…`, "info");
        send("preview_voice", { voice_id: v.id });
      };

      const btnMe = document.createElement("button");
      btnMe.type = "button";
      btnMe.className = `btn btn-xs ${state.config.speak_voice === v.id ? "btn-primary" : ""}`;
      btnMe.textContent = state.config.speak_voice === v.id ? "✓ 我说话" : "设为我用";
      btnMe.onclick = () => { patchConfig({ speak_voice: v.id, speak_voice_alt: v.id }); showToast(`「${v.name}」已设为我说话音色`, "success"); };

      const btnHer = document.createElement("button");
      btnHer.type = "button";
      btnHer.className = `btn btn-xs ${state.config.listen_voice === v.id ? "btn-emerald" : ""}`;
      btnHer.textContent = state.config.listen_voice === v.id ? "✓ 听对方" : "设为听她";
      btnHer.onclick = () => { patchConfig({ listen_voice: v.id, listen_voice_alt: v.id }); showToast(`「${v.name}」已设为听对方音色`, "success"); };

      const btnDel = document.createElement("button");
      btnDel.type = "button";
      btnDel.className = "btn btn-xs btn-danger";
      btnDel.textContent = "删除";
      let confirmTimer = null;
      btnDel.onclick = () => {
        if (btnDel.dataset.confirming !== "1") {
          btnDel.dataset.confirming = "1";
          btnDel.textContent = "确认删除?";
          confirmTimer = setTimeout(() => {
            btnDel.dataset.confirming = "";
            btnDel.textContent = "删除";
          }, 3000);
          return;
        }
        clearTimeout(confirmTimer);
        btnDel.disabled = true;
        btnDel.textContent = "删除中…";
        send("delete_cloned_voice", { voice_id: v.id });
      };

      actions.append(btnTest, btnMe, btnHer, btnDel);
      row.append(info, actions);
      box.appendChild(row);
    }
  }

  function renderAppChips() {
    const box = $("app-chip-list");
    const selected = new Set((state.config.listen_processes || []).map((x) => x.toLowerCase()));
    const boundByName = new Map((state.runtime.listen_bound_apps || []).map((b) => [b.process_name.toLowerCase(), b]));

    const items = [];
    const seen = new Set();
    for (const app of state.audio_apps || []) {
      const k = app.process_name.toLowerCase();
      if (seen.has(k)) continue;
      seen.add(k);
      items.push({ ...app, running: true });
    }
    for (const proc of state.config.listen_processes || []) {
      const k = proc.toLowerCase();
      if (!seen.has(k)) {
        seen.add(k);
        items.push({ process_name: proc, title: "", active: false, peak: 0, running: false });
      }
    }

    if (!items.length) {
      box.innerHTML = `<span style="font-size:11px;color:var(--text-muted)">暂无活跃通话软件 · 打开微信/Discord 后点击「软件与调音 → 刷新」</span>`;
      return;
    }

    box.innerHTML = "";
    for (const app of items) {
      const k = app.process_name.toLowerCase();
      const isSel = selected.has(k);
      const bound = boundByName.get(k);
      const chip = document.createElement("button");
      chip.type = "button";
      chip.className = `app-chip ${isSel ? "selected" : ""} ${isSel && !app.running ? "offline" : ""}`;
      const shortName = app.process_name.replace(/\.exe$/i, "");
      const suffix = bound?.capturing ? " ✓" : (!app.running && isSel ? " (待机)" : "");
      chip.innerHTML = `<span class="wave-dot ${app.active || app.peak > 0.01 ? "speaking" : ""}"></span><span>${escapeHtml(shortName + suffix)}</span>`;
      chip.title = app.title ? `${app.process_name} — ${app.title}` : app.process_name;
      chip.onclick = () => {
        const list = [...(state.config.listen_processes || [])];
        const idx = list.findIndex((p) => p.toLowerCase() === k);
        if (idx >= 0) list.splice(idx, 1);
        else list.push(app.process_name);
        patchConfig({ listen_processes: list, listen_system_loopback: false });
      };
      box.appendChild(chip);
    }
  }

  function renderMeters(m) {
    const spBar = $("speak-in-bar");
    spBar.style.width = `${levelToPercent(m.speak_in)}%`;
    spBar.classList.toggle("gate-open", !!m.speak_gate_open);
    const spPill = $("speak-gate-pill");
    spPill.classList.toggle("open", !!m.speak_gate_open);
    spPill.textContent = !state.runtime.master_enabled || !state.config.speak_enabled
      ? "未开启"
      : (m.speak_gate_open ? "● 正在收音" : "环境音拦截中");
    $("speak-out-bar").style.width = `${levelToPercent(m.speak_out)}%`;

    const lsBar = $("listen-in-bar");
    lsBar.style.width = `${levelToPercent(m.listen_in)}%`;
    lsBar.classList.toggle("gate-open", !!m.listen_gate_open);
    const lsPill = $("listen-gate-pill");
    lsPill.classList.toggle("open", !!m.listen_gate_open);
    lsPill.textContent = !state.runtime.master_enabled || !state.config.listen_enabled
      ? "未开启"
      : (m.listen_gate_open ? "● 正在听对方" : "等待对方说话");
    $("listen-out-bar").style.width = `${levelToPercent(m.listen_out)}%`;
  }

  function upsertTranscript(item) {
    const feed = $(item.channel === "listen" ? "feed-listen" : "feed-speak");
    const empty = feed.querySelector(".empty-state");
    if (empty) empty.remove();

    let node = transcriptNodes.get(item.req_id);
    if (item.status === "cancelled") {
      if (node) { node.remove(); transcriptNodes.delete(item.req_id); }
      return;
    }
    if (!node) {
      node = document.createElement("div");
      node.className = `bubble ${item.channel}`;
      feed.appendChild(node);
      transcriptNodes.set(item.req_id, node);
      while (feed.children.length > 60) feed.removeChild(feed.firstChild);
    }

    const isPartial = item.status === "asr_partial";
    node.className = `bubble ${item.channel} ${item.status === "error" ? "has-error" : ""} ${isPartial ? "is-partial" : ""}`;
    const primary = item.trg_text || item.src_text || "识别中…";
    const secondary = item.trg_text && item.src_text && item.trg_text !== item.src_text ? item.src_text : "";

    let receipt = `<span class="receipt pending">处理中…</span>`;
    if (item.status === "error") {
      receipt = `<span class="receipt err">失败: ${escapeHtml(item.error || "错误")}</span>`;
    } else if (isPartial) {
      receipt = `<span class="receipt pending">● 正在实时听写…</span>`;
    } else if (item.status === "spoken" && item.tts_played) {
      receipt = `<span class="receipt spoken">🔊 已播入 ${escapeHtml(item.target_device_name || "声卡")}</span>`;
    } else if (item.status === "translated") {
      const want = item.channel === "speak" ? state.config.speak_tts_enabled : state.config.listen_tts_enabled;
      receipt = want ? `<span class="receipt pending">合成语音中…</span>` : `<span class="receipt subtitle-only">仅字幕</span>`;
    } else if (item.status === "asr") {
      receipt = `<span class="receipt pending">翻译中…</span>`;
    }

    const lats = [];
    if (item.elapsed_ms?.asr != null) lats.push(`识 ${item.elapsed_ms.asr}ms`);
    if (item.elapsed_ms?.translate != null) lats.push(`译 ${item.elapsed_ms.translate}ms`);
    if (item.elapsed_ms?.tts != null) lats.push(`声 ${item.elapsed_ms.tts}ms`);

    node.innerHTML = `
      <div class="bubble-primary">${escapeHtml(primary)}</div>
      ${secondary ? `<div class="bubble-secondary">${escapeHtml(secondary)}</div>` : ""}
      <div class="bubble-meta">${receipt}<span class="mono">${escapeHtml(item.ts || "")} ${lats.length ? "· " + lats.join(" / ") : ""}</span></div>
    `;

    const risk = state.copilot.risks[item.req_id];
    if (risk && item.channel === "speak") {
      const box = document.createElement("div");
      box.className = `copilot-alert-box ${risk.level === "red" ? "red" : "yellow"}`;
      box.innerHTML = `<div>⚠ <strong>GPT 风险提醒</strong>：${escapeHtml(risk.reason || "这句话可能容易引起误会")}</div>`;
      if (risk.rescue_text) {
        const actions = document.createElement("div");
        actions.className = "copilot-alert-actions";
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "btn btn-xs btn-warn";
        btn.textContent = `补发圆场：${risk.rescue_zh || risk.rescue_text}`;
        btn.onclick = () => {
          send("send_copilot_speech", { text: risk.rescue_text });
          btn.disabled = true;
          btn.textContent = "已补发";
        };
        actions.appendChild(btn);
        box.appendChild(actions);
      }
      node.appendChild(box);
    }

    const intercept = state.copilot.intercepts[item.req_id];
    if (intercept && item.channel === "speak") {
      const box = document.createElement("div");
      box.className = `copilot-alert-box ${intercept.level === "red" ? "red" : "yellow"}`;
      box.innerHTML = `<div>🛑 <strong>发前刹车拦截</strong>：${escapeHtml(intercept.reason || "建议换个说法")}</div>`;
      const actions = document.createElement("div");
      actions.className = "copilot-alert-actions";
      for (const rw of intercept.rewrites || []) {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "btn btn-xs btn-primary";
        btn.textContent = `${rw.label ? rw.label + "：" : ""}${rw.text_zh || rw.text_trg}`;
        btn.title = rw.text_trg;
        btn.onclick = () => {
          delete state.copilot.intercepts[item.req_id];
          send("send_copilot_speech", { text: rw.text_trg });
          upsertTranscript(item);
        };
        actions.appendChild(btn);
      }
      const btnRaw = document.createElement("button");
      btnRaw.type = "button";
      btnRaw.className = "btn btn-xs";
      btnRaw.textContent = "仍按原句发出";
      btnRaw.onclick = () => {
        delete state.copilot.intercepts[item.req_id];
        send("send_copilot_speech", { text: intercept.original_text });
        upsertTranscript(item);
      };
      actions.appendChild(btnRaw);
      box.appendChild(actions);
      node.appendChild(box);
    }

    feed.scrollTop = feed.scrollHeight;
  }

  function renderCopilotBar() {
    const enabled = state.cloud_config?.copilot_enabled === true;
    const mode = state.cloud_config?.copilot_guard_mode || "bypass";
    $("copilot-bar").classList.toggle("is-disabled", !enabled);
    const guardBtn = $("btn-toggle-guard-mode");
    guardBtn.className = `guard-pill ${mode === "intercept" ? "intercept" : "bypass"}`;
    guardBtn.textContent = mode === "intercept" ? "护栏：发前拦截 ⇄" : "护栏：旁路补救 ⇄";

    const box = $("copilot-suggestions");
    const list = state.copilot.suggestions || [];
    if (!enabled) {
      box.innerHTML = `<span class="copilot-empty">GPT 僚机已暂停（点顶部「GPT 僚机」开启）</span>`;
      return;
    }
    if (!list.length) {
      box.innerHTML = `<span class="copilot-empty">对方开口后，这里会自动浮出 2~3 条接地气的接话灵感（点击即念）</span>`;
      return;
    }
    box.innerHTML = "";
    for (const s of list) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "copilot-chip";
      btn.innerHTML = `
        <span class="copilot-chip-trg">${escapeHtml(s.text_trg || "")}</span>
        <span class="copilot-chip-zh">${escapeHtml((s.style ? `[${s.style}] ` : "") + (s.text_zh || ""))}</span>
      `;
      btn.onclick = () => {
        send("send_copilot_speech", { text: s.text_trg });
        showToast(`正在发声：${s.text_zh || s.text_trg}`, "info");
      };
      box.appendChild(btn);
    }
  }

  let creatingNewContact = false;

  function renderCopilotModal() {
    const cc = state.cloud_config || {};
    $("cfg-copilot-enabled").checked = cc.copilot_enabled === true;
    $("cfg-copilot-guard").value = cc.copilot_guard_mode || "bypass";
    $("cfg-copilot-model").value = cc.copilot_model || "gpt-6-luna";
    $("cfg-copilot-autosave").checked = cc.copilot_auto_save_voice === true;

    const statusEl = $("copilot-oauth-status");
    if (state.copilot.oauth_ready) {
      statusEl.textContent = `OAuth 已就绪 (${state.copilot.email || "ChatGPT 订阅"})`;
      statusEl.style.color = "#86efac";
    } else {
      statusEl.textContent = "未启用 Codex 凭据访问或登录态不可用";
      statusEl.style.color = "#fde68a";
    }

    const contacts = state.copilot.contacts || [];
    const sel = $("cfg-copilot-contact");
    const targetId = String(cc.copilot_contact_id ?? 1);
    populateSelect(
      sel,
      contacts.map((c) => ({ id: String(c.id), label: `${c.name} (Tier ${c.tier || 1})` })),
      targetId,
      "暂无联系人"
    );

    const detail = state.copilot.contact_detail;
    const contact = detail?.contact;
    $("contact-editor-title").textContent = creatingNewContact ? "新建联系人档案" : "联系人本地档案";
    $("btn-delete-contact").style.display = creatingNewContact || contacts.length <= 1 ? "none" : "inline-flex";
    if (!creatingNewContact && contact) {
      $("mem-contact-name").value = contact.name || "";
      let aliases = [];
      try { aliases = JSON.parse(contact.aliases_json || "[]"); } catch { aliases = []; }
      $("mem-contact-aliases").value = Array.isArray(aliases) ? aliases.join(", ") : "";
      $("mem-contact-tier").value = String(contact.tier || 3);
      $("mem-contact-lang").value = contact.native_language || "en";
      $("mem-contact-notes").value = contact.notes || "";
    }

    const loopsEl = $("copilot-open-loops");
    const histEl = $("copilot-recent-history");
    const glossaryEl = $("mem-glossary-list");
    if (!detail) {
      loopsEl.innerHTML = "";
      histEl.innerHTML = `<div class="section-desc">加载联系人档案中…</div>`;
      glossaryEl.innerHTML = `<div class="section-desc">加载词汇表中…</div>`;
      return;
    }

    const loops = detail.open_loops || [];
    loopsEl.innerHTML = "";
    if (!loops.length) {
      loopsEl.innerHTML = `<span style="font-size:11px;color:var(--text-muted)">暂无未完结话题钩子</span>`;
    } else {
      for (const l of loops) {
        const chip = document.createElement("span");
        chip.className = "loop-chip";
        chip.innerHTML = `<span>📌 ${escapeHtml(l.title || l.detail || "")}</span>`;
        const del = document.createElement("button");
        del.type = "button";
        del.textContent = "×";
        del.title = "完成/移除话题";
        del.onclick = () => send("delete_memory_loop", { loop_id: l.id, contact_id: contact?.id || 1 });
        chip.appendChild(del);
        loopsEl.appendChild(chip);
      }
    }

    const msgs = detail.messages || [];
    if (!msgs.length) {
      histEl.innerHTML = `<div class="section-desc">暂无已入库消息，开始语音通话或连接手机端后会自动积累。</div>`;
    } else {
      histEl.innerHTML = msgs.slice(-30).map((m) => {
        const dir = m.direction === "outgoing" ? "outgoing" : "incoming";
        const label = dir === "outgoing" ? "我" : (contact?.name || "她");
        const srcTag = m.source && m.source !== "voice" ? `[${m.source}] ` : "";
        return `<div class="hist-row"><span class="hist-dir ${dir}">${escapeHtml(label)}</span><span class="hist-time mono">${escapeHtml(srcTag + (m.sent_at || ""))}</span><span>${escapeHtml(m.text)}</span></div>`;
      }).join("");
    }

    const terms = detail.glossary || [];
    glossaryEl.innerHTML = "";
    if (!terms.length) {
      glossaryEl.innerHTML = `<div class="section-desc">暂无词条，上方添加后将同时作用于翻译与 GPT 僚机。</div>`;
    } else {
      for (const t of terms) {
        const row = document.createElement("div");
        row.className = "glossary-row";
        const scopeLabel = t.scope === "contact" ? "当前联系人" : "全局";
        row.innerHTML = `
          <div style="min-width:0">
            <span class="badge-tag ${t.scope === "contact" ? "her" : "me"}">${scopeLabel}</span>
            <strong>${escapeHtml(t.source_term)}</strong> → <span style="color:#93c5fd">${escapeHtml(t.target_term)}</span>
            ${t.avoid_term ? `<span class="glossary-avoid">（忌用：${escapeHtml(t.avoid_term)}）</span>` : ""}
          </div>
        `;
        const del = document.createElement("button");
        del.type = "button";
        del.className = "btn btn-xs btn-danger";
        del.textContent = "删除";
        del.onclick = () => send("delete_glossary_term", { term_id: t.id, contact_id: contact?.id || 1 });
        row.appendChild(del);
        glossaryEl.appendChild(row);
      }
    }
  }

  function renderAll() {
    renderTopbar();
    renderAlerts();
    renderControls();
    renderCopilotBar();
    renderVoiceRecord();
    renderClonedVoices();
    renderAppChips();
  }

  function switchModalTab(modalId, tabId) {
    const modal = $(modalId);
    modal.querySelectorAll(".tab-btn").forEach((b) => b.classList.toggle("active", b.dataset.tab === tabId));
    modal.querySelectorAll(".tab-pane").forEach((p) => { p.style.display = p.id === tabId ? "flex" : "none"; });
  }

  function openModal(id) {
    $(id).classList.add("open");
    if (id === "modal-remote") {
      $("input-server-url").value = state.config.server_url || "";
      $("input-server-token").value = state.config.server_token || "";
      send("get_share_info", {});
    } else if (id === "modal-settings") {
      $("cfg-dashscope-key").value = "";
      $("cfg-minimax-key").value = "";
      $("cloud-test-status").textContent = "";
      send("get_cloud_config", {});
    } else if (id === "modal-voices") {
      send("get_cloud_config", {});
      send("refresh_voices", {});
      renderVoiceRecord();
      renderClonedVoices();
    } else if (id === "modal-copilot") {
      $("copilot-test-result").textContent = "";
      send("get_cloud_config", {});
      send("get_copilot_status", {});
      send("get_copilot_contact", { contact_id: Number(state.cloud_config?.copilot_contact_id || 1) });
      renderCopilotModal();
    }
  }

  // ---- Interactions ----
  $("btn-master").onclick = () => send("toggle_master", { enabled: !state.runtime.master_enabled });
  $("btn-takeover").onclick = () => send("toggle_global_mic_takeover", { enabled: !state.runtime.global_mic_takeover });

  $("chip-health").onclick = (e) => {
    e.stopPropagation();
    $("engine-popover").classList.toggle("open");
  };
  document.addEventListener("click", (e) => {
    if (!e.target.closest(".health-wrap")) $("engine-popover").classList.remove("open");
  });

  $("btn-toggle-speak-drawer").onclick = () => {
    const open = $("drawer-speak").classList.toggle("open");
    $("btn-toggle-speak-drawer").textContent = open ? "收起调音 ▴" : "设备与调音 ▾";
  };
  $("btn-toggle-listen-drawer").onclick = () => {
    const open = $("drawer-listen").classList.toggle("open");
    $("btn-toggle-listen-drawer").textContent = open ? "收起调音 ▴" : "软件与调音 ▾";
  };

  $("btn-overlay").onclick = () => send("toggle_overlay", {
    visible: !state.runtime.overlay_visible,
    opacity: state.config.overlay_opacity,
    font_size: state.config.overlay_font_size,
    click_through: state.config.overlay_click_through,
  });
  function nextCloneName(base) {
    const existing = new Set((state.cloud_config?.cloned_voices || []).map((v) => v.name));
    if (!existing.has(base)) return base;
    if (!existing.has(`${base} 3.1`)) return `${base} 3.1`;
    let idx = 2;
    while (existing.has(`${base} ${idx}`)) idx++;
    return `${base} ${idx}`;
  }

  function applyCloneTabDefaults(tabId) {
    if (tabId === "clone-tab-mic") {
      $("input-clone-name").value = nextCloneName("我的声线");
      $("sel-clone-assign").value = "speak";
      $("sel-clone-lang").value = state.config.speak_src_lang || "zh";
    } else if (tabId === "clone-tab-her") {
      $("input-clone-name").value = nextCloneName("她的声线");
      $("sel-clone-assign").value = "listen";
      $("sel-clone-lang").value = state.config.listen_src_lang || "en";
    } else if (tabId === "clone-tab-file") {
      $("input-clone-name").value = nextCloneName("自定义声线");
    }
  }

  $("btn-speak-voice-pill").onclick = () => focusChannelVoice("speak");
  $("btn-listen-voice-pill").onclick = () => focusChannelVoice("listen");

  $("btn-voices").onclick = () => {
    openModal("modal-voices");
    switchModalTab("modal-voices", "clone-tab-mic");
    applyCloneTabDefaults("clone-tab-mic");
  };
  $("btn-quick-clone-her").onclick = () => {
    openModal("modal-voices");
    switchModalTab("modal-voices", "clone-tab-her");
    applyCloneTabDefaults("clone-tab-her");
  };
  $("btn-pop-cloud-cfg").onclick = () => {
    $("engine-popover").classList.remove("open");
    openModal("modal-settings");
  };
  $("btn-open-voice-studio-from-cfg").onclick = () => {
    $("modal-settings").classList.remove("open");
    openModal("modal-voices");
  };
  $("btn-copilot").onclick = () => {
    creatingNewContact = false;
    openModal("modal-copilot");
    switchModalTab("modal-copilot", "copilot-tab-main");
  };
  $("btn-open-glossary-tab").onclick = () => {
    creatingNewContact = false;
    openModal("modal-copilot");
    switchModalTab("modal-copilot", "copilot-tab-glossary");
  };
  $("btn-toggle-guard-mode").onclick = () => {
    const cur = state.cloud_config?.copilot_guard_mode || "bypass";
    const next = cur === "intercept" ? "bypass" : "intercept";
    state.cloud_config.copilot_guard_mode = next;
    renderCopilotBar();
    send("save_cloud_config", { copilot_guard_mode: next });
  };
  $("btn-new-contact-toggle").onclick = () => {
    creatingNewContact = !creatingNewContact;
    if (creatingNewContact) {
      $("mem-contact-name").value = "";
      $("mem-contact-aliases").value = "";
      $("mem-contact-tier").value = "3";
      $("mem-contact-lang").value = "en";
      $("mem-contact-notes").value = "";
    }
    renderCopilotModal();
  };
  $("btn-save-contact").onclick = () => {
    const name = $("mem-contact-name").value.trim();
    if (!name) return showToast("请填写联系人姓名", "warn");
    const aliases = $("mem-contact-aliases").value.split(/[,，]/).map((s) => s.trim()).filter(Boolean);
    const id = creatingNewContact ? null : Number($("cfg-copilot-contact").value || 1);
    send("save_memory_contact", {
      id,
      name,
      aliases,
      tier: Number($("mem-contact-tier").value || 3),
      native_language: $("mem-contact-lang").value.trim() || "en",
      notes: $("mem-contact-notes").value.trim(),
    });
    creatingNewContact = false;
  };
  $("btn-delete-contact").onclick = () => {
    const id = Number($("cfg-copilot-contact").value || 0);
    if (!id) return;
    send("delete_memory_contact", { contact_id: id });
  };
  $("btn-add-loop").onclick = () => {
    const title = $("input-new-loop").value.trim();
    if (!title) return showToast("请输入话题钩子内容", "warn");
    send("add_memory_loop", { contact_id: Number($("cfg-copilot-contact").value || 1), title });
    $("input-new-loop").value = "";
  };
  $("btn-add-glossary-term").onclick = () => {
    const source_term = $("mem-term-src").value.trim();
    const target_term = $("mem-term-trg").value.trim();
    const avoid_term = $("mem-term-avoid").value.trim();
    const scope = $("mem-term-scope").value;
    if (!source_term || !target_term) return showToast("请填写原词与指定译法", "warn");
    send("add_glossary_term", {
      scope,
      contact_id: scope === "contact" ? Number($("cfg-copilot-contact").value || 1) : null,
      source_term,
      target_term,
      avoid_term,
      notes: "",
    });
    $("mem-term-src").value = "";
    $("mem-term-trg").value = "";
    $("mem-term-avoid").value = "";
  };
  $("btn-refresh-contact").onclick = () => {
    creatingNewContact = false;
    send("get_copilot_contact", { contact_id: Number($("cfg-copilot-contact").value || 1) });
  };
  $("cfg-copilot-contact").onchange = (e) => {
    creatingNewContact = false;
    send("get_copilot_contact", { contact_id: Number(e.target.value || 1) });
  };
  $("btn-test-copilot").onclick = () => {
    $("copilot-test-result").textContent = "正在测试 ChatGPT OAuth…";
    $("copilot-test-result").style.color = "var(--text-secondary)";
    send("test_copilot", {});
  };
  $("btn-save-copilot").onclick = () => {
    const payload = {
      copilot_enabled: $("cfg-copilot-enabled").checked,
      copilot_guard_mode: $("cfg-copilot-guard").value,
      copilot_model: $("cfg-copilot-model").value,
      copilot_contact_id: Number($("cfg-copilot-contact").value || 1),
      copilot_auto_save_voice: $("cfg-copilot-autosave").checked,
    };
    Object.assign(state.cloud_config, payload);
    renderCopilotBar();
    send("save_cloud_config", payload);
  };

  function bridgeHttpBase() {
    const raw = (state.config.server_url || "ws://127.0.0.1:18100/ws/bridge").trim();
    return raw.replace(/^wss:/i, "https:").replace(/^ws:/i, "http:").replace(/\/ws\/bridge\/?$/i, "");
  }

  async function bridgeFetch(path, opts = {}) {
    const headers = { ...(opts.headers || {}) };
    if (state.config.server_token) headers.Authorization = `Bearer ${state.config.server_token}`;
    if (opts.body && !headers["Content-Type"]) headers["Content-Type"] = "application/json";
    const res = await fetch(`${bridgeHttpBase()}${path}`, { ...opts, headers });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.detail || `HTTP ${res.status}`);
    return data;
  }

  async function loadDesktopPersona() {
    try {
      const p = await bridgeFetch("/api/v1/memory/persona");
      $("desktop-persona-bio").value = p.bio || "";
      $("desktop-persona-style").value = p.style_notes || "";
      $("desktop-persona-avoid").value = p.avoid_phrases || "";
    } catch (err) {
      showToast(`加载人设失败: ${err.message}`, "warn");
    }
  }

  $("btn-save-persona").onclick = async () => {
    try {
      await bridgeFetch("/api/v1/memory/persona", {
        method: "PUT",
        body: JSON.stringify({
          bio: $("desktop-persona-bio").value.trim(),
          style_notes: $("desktop-persona-style").value.trim(),
          avoid_phrases: $("desktop-persona-avoid").value.trim(),
        }),
      });
      showToast("人设已保存，已同步至文字撩聊与语音转述", "ok");
    } catch (err) {
      showToast(err.message, "error");
    }
  };

  $("btn-open-web-wingman").onclick = () => {
    const token = encodeURIComponent(state.config.server_token || "");
    const url = `${bridgeHttpBase()}/web${token ? `?token=${token}` : ""}`;
    window.open(url, "_blank", "noopener");
  };

  let desktopBrainwaveHistory = [];
  $("btn-run-text-copilot").onclick = async () => {
    const mode = $("desktop-text-mode").value;
    const text = $("desktop-text-input").value.trim();
    const contactId = Number($("cfg-copilot-contact").value || state.cloud_config?.copilot_contact_id || 1);
    if (!text) return showToast("请输入内容", "warn");
    const btn = $("btn-run-text-copilot");
    const out = $("desktop-text-output");
    btn.disabled = true;
    out.innerHTML = `<div class="section-desc">GPT 正在分析生成…</div>`;
    try {
      if (mode === "brainwave") {
        const inspect = $("desktop-brainwave-inspect").checked;
        const res = await bridgeFetch("/api/v1/copilot/brainwave", {
          method: "POST",
          body: JSON.stringify({
            contact_id: contactId,
            history: desktopBrainwaveHistory.slice(-16),
            message: text,
            inspect_mode: inspect,
          }),
        });
        desktopBrainwaveHistory.push({ role: "user", content: text }, { role: "assistant", content: res.reply });
        out.innerHTML = `<div class="section-box" style="padding:10px;white-space:pre-wrap;user-select:text">${escapeHtml(res.reply)}</div>`;
      } else {
        const path = mode === "localize" ? "/api/v1/copilot/localize" : "/api/v1/copilot/analyze";
        const body = mode === "localize"
          ? { contact_id: contactId, draft_zh: text, context_hint: "" }
          : { contact_id: contactId, incoming_text: text };
        const res = await bridgeFetch(path, { method: "POST", body: JSON.stringify(body) });
        const badge = res.traffic_light === "red" ? "🔴 红灯" : (res.traffic_light === "yellow" ? "🟡 黄灯" : "🟢 绿灯");
        const head = mode === "localize"
          ? `<div><strong>${badge}</strong> · 意图：${escapeHtml(res.intent)}${res.warning ? ` ｜ ${escapeHtml(res.warning)}` : ""}</div>`
          : `<div><strong>${badge}</strong> · 情绪：${escapeHtml(res.emotion)} ｜ 潜台词：${escapeHtml(res.subtext)}${res.warning ? ` ｜ ${escapeHtml(res.warning)}` : ""}</div>`;
        const opts = (res.options || []).map((o) => `
          <div class="section-box" style="padding:8px;gap:4px">
            <div class="row-inline" style="justify-content:space-between">
              <strong style="font-size:11px;color:#93c5fd">${escapeHtml(o.style)}</strong>
              <button class="btn btn-xs" type="button" data-copy-text="${escapeHtml(o.text)}">复制</button>
            </div>
            <div style="font-size:13px;font-weight:600;user-select:text">${escapeHtml(o.text)}</div>
            <div style="font-size:12px;color:var(--text-secondary)">反译：${escapeHtml(o.back_translation)}</div>
            ${o.tone_note ? `<div style="font-size:11px;color:var(--text-muted)">听感：${escapeHtml(o.tone_note)}</div>` : ""}
          </div>`).join("");
        out.innerHTML = head + opts;
        out.querySelectorAll("[data-copy-text]").forEach((b) => {
          b.onclick = () => {
            navigator.clipboard.writeText(b.dataset.copyText);
            showToast("已复制", "ok");
          };
        });
      }
    } catch (err) {
      out.innerHTML = `<div class="section-desc" style="color:var(--danger)">${escapeHtml(err.message)}</div>`;
    } finally {
      btn.disabled = false;
    }
  };

  $("btn-remote").onclick = () => openModal("modal-remote");
  $("btn-settings").onclick = () => openModal("modal-settings");

  document.querySelectorAll("[data-close]").forEach((b) => { b.onclick = () => $(b.dataset.close).classList.remove("open"); });
  document.querySelectorAll(".modal-backdrop").forEach((bd) => { bd.onclick = (e) => { if (e.target === bd) bd.classList.remove("open"); }; });
  document.querySelectorAll(".tab-btn").forEach((btn) => {
    btn.onclick = () => {
      const modal = btn.closest(".modal");
      if (!modal) return;
      modal.querySelectorAll(".tab-btn").forEach((b) => b.classList.remove("active"));
      btn.classList.add("active");
      modal.querySelectorAll(".tab-pane").forEach((p) => { p.style.display = p.id === btn.dataset.tab ? "flex" : "none"; });
      if (modal.id === "modal-voices") applyCloneTabDefaults(btn.dataset.tab);
      if (btn.dataset.tab === "copilot-tab-text") loadDesktopPersona();
    };
  });
  document.querySelectorAll("[data-engine]").forEach((btn) => {
    btn.onclick = () => {
      showToast(`正在重启引擎 ${btn.dataset.engine}…`, "info");
      send("restart_server_engine", { engine: btn.dataset.engine });
    };
  });

  $("sw-speak-enabled").onchange = (e) => { state.config.speak_enabled = e.target.checked; send("toggle_channel", { channel: "speak", enabled: e.target.checked }); renderAll(); };
  $("sw-listen-enabled").onchange = (e) => { state.config.listen_enabled = e.target.checked; send("toggle_channel", { channel: "listen", enabled: e.target.checked }); renderAll(); };
  $("sw-speak-tts").onchange = (e) => { state.config.speak_tts_enabled = e.target.checked; send("toggle_tts_output", { channel: "speak", enabled: e.target.checked }); renderAll(); };
  $("sw-listen-tts").onchange = (e) => { state.config.listen_tts_enabled = e.target.checked; send("toggle_tts_output", { channel: "listen", enabled: e.target.checked }); renderAll(); };
  $("sw-speak-monitor").onchange = (e) => patchConfig({ speak_monitor_local: e.target.checked });
  $("sw-echo-guard").onchange = (e) => patchConfig({ echo_guard_enabled: e.target.checked });
  $("sw-ptt").onchange = (e) => patchConfig({ ptt_enabled: e.target.checked });
  $("sw-listen-system").onchange = (e) => patchConfig({ listen_system_loopback: e.target.checked });

  $("speak-gate-slider").oninput = (e) => {
    const v = Number(e.target.value);
    $("speak-gate-val").textContent = `${v} dB`;
    $("speak-gate-marker").style.left = `${dbToPercent(v)}%`;
  };
  $("speak-gate-slider").onchange = (e) => patchConfig({ speak_gate_db: Number(e.target.value) });

  $("sel-speak-in").onchange = (e) => patchConfig({ speak_input_device_id: e.target.value });
  $("sel-speak-out").onchange = (e) => patchConfig({ speak_output_device_id: e.target.value });
  $("sel-speak-voice").onchange = (e) => {
    const isCloud = (state.engine_mode || state.cloud_config?.engine_mode) === "cloud_bailian";
    patchConfig(isCloud ? { speak_voice: e.target.value, speak_voice_alt: e.target.value } : { speak_voice: e.target.value });
  };
  $("sel-listen-out").onchange = (e) => patchConfig({ listen_output_device_id: e.target.value });
  $("sel-listen-voice").onchange = (e) => {
    const isCloud = (state.engine_mode || state.cloud_config?.engine_mode) === "cloud_bailian";
    patchConfig(isCloud ? { listen_voice: e.target.value, listen_voice_alt: e.target.value } : { listen_voice: e.target.value });
  };
  $("sel-listen-asr").onchange = (e) => patchConfig({ listen_asr_model: e.target.value });

  $("sel-speak-mode").onchange = (e) => {
    const [mode, src, trg] = e.target.value.split(":");
    patchConfig({ speak_mode: mode, speak_src_lang: src, speak_trg_lang: trg });
  };
  $("sel-listen-mode").onchange = (e) => {
    const [mode, src, trg] = e.target.value.split(":");
    patchConfig({ listen_mode: mode, listen_src_lang: src, listen_trg_lang: trg });
  };

  $("btn-refresh-dev-1").onclick = () => send("refresh_devices");
  $("btn-refresh-dev-2").onclick = () => send("refresh_devices");
  $("btn-refresh-apps").onclick = () => send("refresh_devices");
  $("btn-install-vb").onclick = () => send("install_vbcable");
  $("btn-restore-mic").onclick = () => send("restore_default_mic");

  $("btn-test-speak").onclick = () => {
    showToast("正在往虚拟麦发送测试语音…", "info");
    send("test_audio_output", { channel: "speak", use_tts: state.connection.state === "connected" });
  };
  $("btn-test-listen").onclick = () => {
    showToast("正在往耳机发送中文测试语音…", "info");
    send("test_audio_output", { channel: "listen", use_tts: state.connection.state === "connected" });
  };

  $("btn-clear-speak").onclick = () => { $("feed-speak").innerHTML = `<div class="empty-state"><strong>已清屏</strong>等待新的发声…</div>`; };
  $("btn-clear-listen").onclick = () => { $("feed-listen").innerHTML = `<div class="empty-state"><strong>已清屏</strong>等待对方新的语音…</div>`; };

  $("form-manual-speak").onsubmit = (e) => {
    e.preventDefault();
    const text = $("input-manual-speak").value.trim();
    if (!text) return;
    send("send_manual_text", { channel: "speak", text });
    $("input-manual-speak").value = "";
  };

  $("btn-copy-share-code").onclick = () => send("copy_connect_code", {});
  $("btn-refresh-share-info").onclick = () => send("get_share_info", {});
  $("btn-save-public-ws").onclick = () => send("save_public_ws", { public_ws: $("input-public-ws").value.trim() });
  $("btn-import-code").onclick = () => {
    const code = $("input-import-code").value.trim();
    if (!code) return showToast("请先粘贴 vb1:// 连接码", "warn");
    send("import_share_code", { code });
    $("input-import-code").value = "";
    $("modal-remote").classList.remove("open");
  };
  $("btn-save-remote").onclick = () => {
    patchConfig({ server_url: $("input-server-url").value.trim(), server_token: $("input-server-token").value.trim() });
    $("modal-remote").classList.remove("open");
  };
  $("btn-reset-local").onclick = () => {
    $("input-server-url").value = "ws://127.0.0.1:18100/ws/bridge";
    patchConfig({ server_url: "ws://127.0.0.1:18100/ws/bridge" });
  };

  $("cfg-speak-pause").oninput = (e) => { $("val-speak-pause").textContent = e.target.value; };
  $("cfg-speak-pause").onchange = (e) => patchConfig({ speak_pause_ms: Number(e.target.value) });
  $("cfg-listen-pause").oninput = (e) => { $("val-listen-pause").textContent = e.target.value; };
  $("cfg-listen-pause").onchange = (e) => patchConfig({ listen_pause_ms: Number(e.target.value) });
  $("cfg-listen-gate").oninput = (e) => { $("val-listen-gate").textContent = e.target.value; };
  $("cfg-listen-gate").onchange = (e) => patchConfig({ listen_gate_db: Number(e.target.value) });
  $("cfg-tts-speed").oninput = (e) => { $("val-tts-speed").textContent = `${Number(e.target.value).toFixed(2)}x`; };
  $("cfg-tts-speed").onchange = (e) => patchConfig({ tts_speed: Number(e.target.value) });
  $("cfg-highpass").onchange = (e) => patchConfig({ highpass_enabled: e.target.checked });
  $("cfg-hotkey-speak").onchange = (e) => patchConfig({ hotkey_speak: e.target.value.trim() });
  $("cfg-hotkey-overlay").onchange = (e) => patchConfig({ hotkey_overlay: e.target.value.trim() });

  $("cfg-overlay-opacity").oninput = (e) => { $("val-overlay-opacity").textContent = `${e.target.value}%`; };
  $("cfg-overlay-opacity").onchange = (e) => {
    const opacity = Number(e.target.value) / 100;
    patchConfig({ overlay_opacity: opacity });
    send("toggle_overlay", { visible: state.runtime.overlay_visible, opacity, font_size: state.config.overlay_font_size, click_through: state.config.overlay_click_through });
  };
  $("cfg-overlay-font").oninput = (e) => { $("val-overlay-font").textContent = `${e.target.value}px`; };
  $("cfg-overlay-font").onchange = (e) => {
    const font_size = Number(e.target.value);
    patchConfig({ overlay_font_size: font_size });
    send("toggle_overlay", { visible: state.runtime.overlay_visible, opacity: state.config.overlay_opacity, font_size, click_through: state.config.overlay_click_through });
  };
  $("cfg-overlay-clickthrough").onchange = (e) => {
    const click_through = e.target.checked;
    patchConfig({ overlay_click_through: click_through });
    send("toggle_overlay", { visible: state.runtime.overlay_visible, opacity: state.config.overlay_opacity, font_size: state.config.overlay_font_size, click_through });
  };
  $("cfg-overlay-bilingual").onchange = (e) => patchConfig({ overlay_show_source: e.target.checked });

  // ---- Cloud Config & Voice Cloning Studio ----
  function collectCloudPayload() {
    const payload = {
      engine_mode: $("cfg-engine-mode").value,
      tts_provider: $("cfg-tts-provider").value,
      translation_style: $("cfg-translation-style").value,
      dashscope_region: $("cfg-dashscope-region").value,
      dashscope_workspace: $("cfg-dashscope-workspace").value.trim(),
      minimax_region: $("cfg-minimax-region").value,
      translation_terms: state.cloud_config.translation_terms || [],
    };
    const dsKey = $("cfg-dashscope-key").value.trim();
    if (dsKey) payload.dashscope_api_key = dsKey;
    const mmKey = $("cfg-minimax-key").value.trim();
    if (mmKey) payload.minimax_api_key = mmKey;
    return payload;
  }

  $("btn-add-term").onclick = () => {
    const source = $("input-term-src").value.trim();
    const target = $("input-term-trg").value.trim();
    if (!source || !target) return showToast("请同时填写原词和指定译文", "warn");
    state.cloud_config.translation_terms = [...(state.cloud_config.translation_terms || []), { source, target }];
    $("input-term-src").value = "";
    $("input-term-trg").value = "";
    renderCloudTerms();
  };

  $("btn-save-cloud").onclick = () => {
    send("save_cloud_config", collectCloudPayload());
    $("cfg-dashscope-key").value = "";
    $("cfg-minimax-key").value = "";
  };

  $("btn-test-cloud").onclick = () => {
    $("cloud-test-status").textContent = "测试中…";
    $("cloud-test-status").style.color = "var(--text-secondary)";
    send("test_cloud_config", collectCloudPayload());
  };

  $("btn-refresh-voices").onclick = () => {
    send("get_cloud_config", {});
    send("refresh_voices", {});
  };

  $("btn-rec-toggle").onclick = () => {
    if (state.voice_record?.recording) send("stop_voice_record", { cancel: false });
    else send("start_voice_record", {});
  };

  const CLONE_SCRIPTS = {
    chat: "喂，能听到吗？我这边刚把麦克风调好。今天晚上你想吃点什么，或者一会儿吃完饭咱们一起打两局游戏？别急，我等你消息。",
    mix: "Hey, can you hear me clearly right now? 等我两分钟，我把这边的东西收拾一下就马上过来，今天感觉还挺顺的。",
    story: "哈哈真的假的？我刚刚路过楼下那家店的时候还看到它在排队呢。早知道刚才就先点好外卖了，不过现在出发也完全来得及。",
  };
  document.querySelectorAll(".script-pill").forEach((pill) => {
    pill.onclick = () => {
      document.querySelectorAll(".script-pill").forEach((p) => p.classList.remove("active"));
      pill.classList.add("active");
      $("clone-script-text").textContent = CLONE_SCRIPTS[pill.dataset.script] || CLONE_SCRIPTS.chat;
    };
  });

  function clonePayload(ownerFallback) {
    const assign = $("sel-clone-assign").value;
    const owner = assign === "listen" ? "her" : (assign === "speak" ? "me" : ownerFallback);
    return {
      name: $("input-clone-name").value.trim() || (owner === "her" ? "她的声线" : "我的声线"),
      owner,
      provider: $("sel-clone-provider").value,
      language_hint: $("sel-clone-lang").value,
      assign_channel: assign || null,
    };
  }

  $("btn-clone-recorded").onclick = () => {
    state.clone_busy = true;
    renderVoiceRecord();
    send("clone_recorded_voice", clonePayload("me"));
  };

  $("btn-clone-her-sample").onclick = () => {
    state.clone_busy = true;
    renderControls();
    send("clone_listen_sample", clonePayload("her"));
  };

  $("btn-pick-clone-file").onclick = () => send("pick_clone_audio_file", {});

  $("btn-clone-picked").onclick = () => {
    if (!state.picked_audio) return;
    state.clone_busy = true;
    renderVoiceRecord();
    send("clone_uploaded_voice", {
      ...clonePayload("custom"),
      audio_format: state.picked_audio.audio_format,
      audio_b64: state.picked_audio.audio_b64,
    });
  };

  function handleHostEvent(msg) {
    if (!msg || !msg.event) return;
    const { event, data } = msg;
    if (event === "init_state" || event === "state_patch") {
      if (data.config) Object.assign(state.config, data.config);
      if (data.devices) state.devices = data.devices;
      if (data.audio_apps) state.audio_apps = data.audio_apps;
      if (data.vbcable) state.vbcable = data.vbcable;
      if (data.connection) state.connection = { ...state.connection, ...data.connection };
      if (data.engine_mode) state.engine_mode = data.engine_mode;
      if (data.server_engines) state.server_engines = data.server_engines;
      if (Array.isArray(data.voices)) state.voices = data.voices;
      if (data.runtime) Object.assign(state.runtime, data.runtime);

      if (event === "init_state") {
        renderAll();
      } else {
        if (data.connection || data.engine_mode || data.server_engines || data.runtime) renderTopbar();
        if (data.config || data.vbcable || data.voices || data.runtime) renderAlerts();
        if (data.config || data.devices || data.voices || data.vbcable || data.runtime || data.engine_mode) renderControls();
        if (data.voices || data.config) renderClonedVoices();
        if (data.audio_apps || data.config || data.runtime) renderAppChips();
      }
    } else if (event === "cloud_config") {
      state.cloud_config = { ...state.cloud_config, ...(data || {}) };
      if (data?.engine_mode) state.engine_mode = data.engine_mode;
      renderCloudConfig();
      renderCopilotBar();
      if ($("modal-copilot").classList.contains("open")) renderCopilotModal();
      renderTopbar();
    } else if (event === "copilot_status") {
      state.copilot.oauth_ready = !!data?.oauth_ready;
      state.copilot.email = data?.email || "";
      state.copilot.contacts = data?.contacts || [];
      if ($("modal-copilot").classList.contains("open")) renderCopilotModal();
    } else if (event === "copilot_contact") {
      state.copilot.contact_detail = data || null;
      if ($("modal-copilot").classList.contains("open")) renderCopilotModal();
    } else if (event === "copilot_test_result") {
      $("copilot-test-result").textContent = data?.ok
        ? `✓ OAuth 连通正常 (${data.email || "ChatGPT"}) · ${data.elapsed_ms ?? ""}ms`
        : `✗ 测试失败：${data?.error || "未知错误"}`;
      $("copilot-test-result").style.color = data?.ok ? "#86efac" : "#fca5a5";
    } else if (event === "chat_sync_result") {
      const msgText = data?.message || `抓取完成：新增 ${data?.inserted ?? 0} 条记录`;
      $("chat-sync-status").textContent = msgText;
      if ($("modal-copilot").classList.contains("open")) {
        send("get_copilot_contact", { contact_id: Number($("cfg-copilot-contact").value || 1) });
      }
    } else if (event === "copilot_suggestions") {
      state.copilot.suggestions = data?.suggestions || [];
      renderCopilotBar();
    } else if (event === "copilot_risk") {
      if (data?.req_id) {
        state.copilot.risks[data.req_id] = data;
        const node = transcriptNodes.get(data.req_id);
        if (node) {
          const item = { req_id: data.req_id, channel: "speak" };
          // Re-render only if item is in DOM; keep existing text by attaching box directly
          const old = node.querySelector(".copilot-alert-box");
          if (old) old.remove();
          const box = document.createElement("div");
          box.className = `copilot-alert-box ${data.level === "red" ? "red" : "yellow"}`;
          box.innerHTML = `<div>⚠ <strong>GPT 风险提醒</strong>：${escapeHtml(data.reason || "这句话可能容易引起误会")}</div>`;
          if (data.rescue_text) {
            const actions = document.createElement("div");
            actions.className = "copilot-alert-actions";
            const btn = document.createElement("button");
            btn.type = "button";
            btn.className = "btn btn-xs btn-warn";
            btn.textContent = `补发圆场：${data.rescue_zh || data.rescue_text}`;
            btn.onclick = () => { send("send_copilot_speech", { text: data.rescue_text }); btn.disabled = true; btn.textContent = "已补发"; };
            actions.appendChild(btn);
            box.appendChild(actions);
          }
          node.appendChild(box);
          $("feed-speak").scrollTop = $("feed-speak").scrollHeight;
        }
      }
    } else if (event === "copilot_intercept") {
      if (data?.req_id) {
        state.copilot.intercepts[data.req_id] = data;
        const node = transcriptNodes.get(data.req_id);
        if (node) {
          const old = node.querySelector(".copilot-alert-box");
          if (old) old.remove();
          const box = document.createElement("div");
          box.className = `copilot-alert-box ${data.level === "red" ? "red" : "yellow"}`;
          box.innerHTML = `<div>🛑 <strong>发前刹车拦截</strong>：${escapeHtml(data.reason || "建议换个说法")}</div>`;
          const actions = document.createElement("div");
          actions.className = "copilot-alert-actions";
          for (const rw of data.rewrites || []) {
            const btn = document.createElement("button");
            btn.type = "button";
            btn.className = "btn btn-xs btn-primary";
            btn.textContent = `${rw.label ? rw.label + "：" : ""}${rw.text_zh || rw.text_trg}`;
            btn.title = rw.text_trg;
            btn.onclick = () => { delete state.copilot.intercepts[data.req_id]; box.remove(); send("send_copilot_speech", { text: rw.text_trg }); };
            actions.appendChild(btn);
          }
          const btnRaw = document.createElement("button");
          btnRaw.type = "button";
          btnRaw.className = "btn btn-xs";
          btnRaw.textContent = "仍按原句发出";
          btnRaw.onclick = () => { delete state.copilot.intercepts[data.req_id]; box.remove(); send("send_copilot_speech", { text: data.original_text }); };
          actions.appendChild(btnRaw);
          box.appendChild(actions);
          node.appendChild(box);
          $("feed-speak").scrollTop = $("feed-speak").scrollHeight;
        }
      }
    } else if (event === "cloud_test_result") {
      const checks = data?.checks || {};
      const labels = { cloud_asr: "听写", cloud_mt: "翻译", bailian_tts: "百炼TTS", minimax_tts: "MiniMax" };
      const parts = Object.entries(checks).map(([k, v]) => {
        const name = labels[k] || k;
        return v?.ok ? `${name} ✓ ${v.elapsed_ms ?? ""}ms` : `${name} ✗ ${v?.error || "失败"}`;
      });
      $("cloud-test-status").textContent = parts.join(" · ") || (data?.ok ? "连通正常" : "检测失败");
      $("cloud-test-status").style.color = data?.ok ? "#86efac" : "#fca5a5";
    } else if (event === "voice_record_status") {
      state.voice_record = data || {};
      renderVoiceRecord();
    } else if (event === "picked_clone_audio") {
      state.picked_audio = data || null;
      $("picked-file-label").textContent = data?.filename
        ? `已选：${data.filename} (${Math.round((data.size_bytes || 0) / 1024)} KB)`
        : "尚未选择本地音频文件";
      renderVoiceRecord();
    } else if (event === "voice_cloned") {
      state.clone_busy = false;
      state.picked_audio = null;
      $("picked-file-label").textContent = "尚未选择本地音频文件";
      renderControls();
      renderVoiceRecord();
    } else if (event === "meters") {
      renderMeters(data || {});
    } else if (event === "transcript_item") {
      upsertTranscript(data);
    } else if (event === "share_info") {
      $("share-code-preview").textContent = data?.share_code || data?.lan_share_code || "获取失败";
      if (data?.public_ws != null) $("input-public-ws").value = data.public_ws;
    } else if (event === "toast") {
      if (state.clone_busy && data?.level === "error") {
        state.clone_busy = false;
        renderControls();
        renderVoiceRecord();
      }
      showToast(data?.message || "", data?.level || "info");
    }
  }

  if (hasHost) {
    window.chrome.webview.addEventListener("message", (evt) => {
      try {
        handleHostEvent(typeof evt.data === "string" ? JSON.parse(evt.data) : evt.data);
      } catch (err) { console.error(err); }
    });
    send("get_init_state");
  } else {
    renderAll();
  }
})();
