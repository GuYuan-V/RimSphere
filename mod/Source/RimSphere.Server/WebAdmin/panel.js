const $ = (id) => document.getElementById(id);
let timer = null,
  lastData = null,
  cfgDirty = false,
  rstArmed = 0,
  histUp = [],
  histDown = [];
const fmtRate = (b) =>
  b >= 1048576
    ? (b / 1048576).toFixed(2) + " MB/s"
    : b >= 1024
      ? (b / 1024).toFixed(1) + " KB/s"
      : Math.round(b) + " B/s";
const fmtSize = (b) =>
  b >= 1048576
    ? (b / 1048576).toFixed(2) + " MB"
    : (b / 1024).toFixed(1) + " KB";
const fmtUp = (s) =>
  [Math.floor(s / 3600), Math.floor((s % 3600) / 60), Math.floor(s % 60)]
    .map((n) => String(n).padStart(2, "0"))
    .join(":");
const esc = (s) =>
  String(s ?? "").replace(
    /[&<>"']/g,
    (c) =>
      ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[
        c
      ],
  );
function toast(m, bad) {
  const t = $("toast");
  t.textContent = m;
  t.className = bad ? "bad" : "ok";
  setTimeout(() => {
    if (t.textContent === m) t.textContent = "";
  }, 4000);
}
async function api(url, body) {
  const opt =
    body === undefined
      ? {}
      : {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "X-Requested-With": "RimSphere",
          },
          body: JSON.stringify(body),
        };
  const r = await fetch(url, opt);
  const d = await r.json().catch(() => ({}));
  if (r.status === 401 && url !== "/api/login") {
    showLogin();
    throw new Error("unauth");
  }
  return { ok: r.ok, status: r.status, data: d };
}
function clearAccount() {
  $("accountForm").reset();
  $("accountError").textContent = "";
}
function showLogin() {
  drawer(false);
  cfgDirty = false;
  lastSaveList = "";
  $("saveRows").replaceChildren();
  $("toggleMode").disabled = true;
  lastData = null;
  histUp = [];
  histDown = [];
  $("cPwd").value = "";
  $("chatText").value = "";
  $("cmdIn").value = "";
  if (timer) {
    clearInterval(timer);
    timer = null;
  }
  clearAccount();
  $("lp").value = "";
  $("app").classList.add("hide");
  $("loginBox").classList.remove("hide");
}
function showApp(username) {
  $("identity").textContent = username;
  $("lp").value = "";
  $("lu").value = username;
  $("accountUser").defaultValue = username;
  clearAccount();
  showTab("monitor");
  $("loginBox").classList.add("hide");
  $("app").classList.remove("hide");
  refresh();
  if (!timer) timer = setInterval(refresh, 2000);
}
async function doLogin() {
  $("lerr").className = "bad";
  $("lerr").textContent = "";
  try {
    const r = await api("/api/login", {
      username: $("lu").value,
      password: $("lp").value,
    });
    if (!r.ok) {
      $("lerr").textContent = r.data.message || "登录失败";
      return;
    }
    showApp(r.data.username);
  } catch (e) {
    $("lerr").textContent = "连接失败";
  }
}
$("loginForm").addEventListener("submit", (e) => {
  e.preventDefault();
  doLogin();
});
$("accountForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const username = $("accountUser").value.trim(),
    currentPassword = $("accountCurrent").value;
  const newPassword = $("accountNew").value,
    confirmPassword = $("accountConfirm").value;
  const err = $("accountError");
  err.textContent = "";
  if (!username) {
    err.textContent = "请填写用户名。";
    return;
  }
  if (newPassword !== confirmPassword) {
    err.textContent = "两次输入的新密码不一致。";
    return;
  }
  $("accountSave").disabled = true;
  try {
    const r = await api("/api/account", {
      username,
      currentPassword,
      newPassword,
      confirmPassword,
    });
    if (!r.ok) {
      err.textContent = r.data.message || "未能保存账户。";
      return;
    }
    showLogin();
    $("lu").value = username;
    $("lerr").className = "ok";
    $("lerr").textContent = r.data.message;
    $("lp").focus();
  } catch {
    err.textContent = "连接中断，请重新确认账户状态。";
  } finally {
    $("accountSave").disabled = false;
  }
});
async function doLogout() {
  try {
    await api("/api/logout", {});
  } catch {}
  showLogin();
}
chooseTheme(document.documentElement.dataset.mode);
document
  .querySelectorAll("button[data-mode]")
  .forEach((button) =>
    button.addEventListener("click", () =>
      chooseTheme(button.dataset.mode, true),
    ),
  );
systemTheme.addEventListener("change", () => {
  if (document.documentElement.dataset.mode === "system") chooseTheme("system");
});
window.addEventListener("storage", (e) => {
  if (e.key === themeKey) chooseTheme(e.newValue);
});
function drawer(open) {
  $("app").classList.toggle("menu-open", open);
  $("mobileMenu").setAttribute("aria-expanded", String(open));
  if (open) $("sidebar").querySelector("button.active").focus();
}
document.addEventListener("keydown", (e) => {
  if (e.key === "Escape" && $("app").classList.contains("menu-open")) {
    drawer(false);
    $("mobileMenu").focus();
  }
});
function showTab(t) {
  const current = document.querySelector('.tabs [data-tab="' + t + '"]');
  if (!current) return;
  if (t !== "account") clearAccount();
  document.querySelectorAll(".tabs button").forEach((b) => {
    b.classList.toggle("active", b === current);
    if (b === current) b.setAttribute("aria-current", "page");
    else b.removeAttribute("aria-current");
    $("tab-" + b.dataset.tab).classList.toggle("hide", b !== current);
  });
  $("heading").textContent = $("crumb").textContent = Array.from(
    current.childNodes,
  )
    .filter((x) => x.nodeType === Node.TEXT_NODE)
    .map((x) => x.textContent.trim())
    .join("");
  if (t === "saves") refreshSaves();
  if (t === "config" && lastData && !cfgDirty) fillCfg(lastData.config);
  drawer(false);
  window.scrollTo(0, 0);
}
function connected(online) {
  $("liveState").textContent = online ? "运行中" : "连接中断";
  $("liveState").classList.toggle("offline", !online);
  $("connection").textContent = online ? "星环共境服务器" : "等待重新连接";
}
function drawChart() {
  const max = Math.max(1024, ...histUp, ...histDown);
  const points = (a) =>
    a
      .map(
        (v, i) =>
          (((60 - a.length + i) * 800) / 59).toFixed(1) +
          "," +
          (160 - (160 * v) / max).toFixed(2),
      )
      .join(" ");
  const series = (a, color) =>
    '<polyline fill="none" stroke="' +
    color +
    '" stroke-width="2.3" vector-effect="non-scaling-stroke" points="' +
    points(a) +
    '"/>';
  const ticks = [0, 1, 2, 3, 4];
  $("axis").innerHTML = ticks
    .map((i) => "<span>" + fmtRate((max * (4 - i)) / 4) + "</span>")
    .join("");
  $("bwChart").innerHTML =
    ticks
      .map(
        (i) =>
          '<path d="M0 ' +
          i * 40 +
          'h800" stroke="var(--line)" vector-effect="non-scaling-stroke" />',
      )
      .join("") +
    series(histUp, "var(--accent)") +
    series(histDown, "var(--chart2)");
  $("bwLegend").innerHTML =
    "<span>上传 " +
    fmtRate(histUp.at(-1)) +
    "</span><span>下载 " +
    fmtRate(histDown.at(-1)) +
    "</span>";
}
function renderKpis(m) {
  const icon = (id) =>
    '<svg aria-hidden="true"><use href="#i-' + id + '"/></svg>';
  const values = [
    [
      "players",
      "在线玩家",
      m.onlinePlayers + " <small>/ " + m.maxPlayers + " 人</small>",
    ],
    ["colonies", "殖民地", m.settlementCount],
    ["viewers", "镜像观看", m.activeReplicaViewers],
    ["time", "运行时长", fmtUp(m.uptimeSeconds)],
    ["upload", "上传速率", fmtRate(m.totalSentBytesPerSec)],
    ["download", "下载速率", fmtRate(m.totalRecvBytesPerSec)],
    [
      "monitor",
      "累计收发",
      fmtSize(m.totalWireSent) +
        " <small>/ " +
        fmtSize(m.totalWireReceived) +
        "</small>",
    ],
    ["memory", "内存占用", m.memoryMb + " <small>MB</small>"],
  ];
  $("kpis").innerHTML = values
    .map(
      ([id, label, value]) =>
        '<div class="card kpi"><div class="lbl">' +
        label +
        icon(id) +
        '</div><div class="val">' +
        value +
        "</div></div>",
    )
    .join("");
  $("playerCount").textContent = m.onlinePlayers;
  connected(true);
}
function fillCfg(c) {
  $("cName").value = c.serverName || "";
  $("cDesc").value = c.serverDescription || "";
  $("cMax").value = c.maxPlayers || 32;
  $("cPub").value = c.publicAddress || "";
  $("cLan").checked = !!c.enableLanDiscovery;
  $("cPubOn").checked = !!c.advertiseToPublicDirectory;
  $("cDev").checked = !!c.blockDevMode;
  $("cPvp").checked = c.allowPvpWar !== false;
  $("cHomeClock").value = c.homeClock || "pause";
  $("cMod").checked = !!c.enforceModPolicy;
}
let lastSaveList = "";
async function changeSave(request, question) {
  if (!window.confirm(question)) return;
  try {
    const r = await api("/api/saves", { ...request, confirm: true });
    toast(r.data.message || "操作失败", !r.ok);
    if (r.ok && request.action === "slots")
      $("saveSlots").defaultValue = request.slots;
    if (r.ok && request.action === "quota")
      $("saveQuota").defaultValue = request.quotaMiB;
    await refreshSaves();
  } catch {
    toast("连接中断，请刷新列表核对结果。", true);
  }
}
async function refreshSaves() {
  try {
    const response = await api("/api/saves");
    if (!response.ok) return;
    const { strict, versions, quotaMiB, slots, active, waiting } =
      response.data;
    const key = JSON.stringify(response.data);
    if (key === lastSaveList) return;
    lastSaveList = key;
    $("slotStatus").textContent =
      "上传中 " + active + " / " + slots + " 人 · 排队 " + waiting + " 人";
    const input = $("saveSlots");
    if (document.activeElement !== input && input.value === input.defaultValue)
      input.value = input.defaultValue = slots;
    $("applySlots").onclick = () => {
      if (!input.reportValidity()) return;
      const count = Number(input.value);
      changeSave(
        { action: "slots", slots: count },
        "同时允许 " + count + " 人上传？正在上传的玩家会继续传完。",
      );
    };
    $("saveMode").textContent = strict ? "严格模式" : "自由模式";
    $("saveHint").textContent = strict
      ? "独立玩家只能从服务器确认的版本继续。离线游玩不会合并到联机档。"
      : "独立玩家使用自己的本地存档，服务器无法验证离线进度。";
    const toggle = $("toggleMode");
    toggle.disabled = false;
    toggle.textContent = strict ? "切换到自由模式" : "开启严格模式";
    toggle.onclick = () =>
      changeSave(
        { action: "mode", enabled: !strict },
        strict
          ? "恢复本地档准入？已保存的联机版本将保留。"
          : "开启严格模式？独立玩家需使用 0.1.0 或更新的模组，首次导入须经审核。请先备份数据库。",
      );
    const byOwner = new Map();
    let bytes = 0;
    for (const item of versions) {
      if (!byOwner.has(item.playerId)) byOwner.set(item.playerId, []);
      byOwner.get(item.playerId).push(item);
      bytes += item.bytes;
    }
    $("saveUsage").textContent =
      byOwner.size +
      " 位玩家 · " +
      versions.length +
      " 个版本 · " +
      fmtSize(bytes) +
      " / " +
      (quotaMiB ? quotaMiB + " MiB" : "不限");
    const nearLimit = quotaMiB > 0 && bytes >= quotaMiB * 1048576 * 0.8;
    $("saveUsage").className = nearLimit ? "bad" : "muted";
    if (nearLimit) $("saveUsage").textContent += " · 空间紧张，请及时扩容";
    if (
      document.activeElement !== $("saveQuota") &&
      $("saveQuota").value === $("saveQuota").defaultValue
    )
      $("saveQuota").value = $("saveQuota").defaultValue = quotaMiB;
    $("applyQuota").onclick = () => {
      const input = $("saveQuota");
      if (!input.value || !input.reportValidity()) return;
      const quota = Number(input.value);
      changeSave(
        { action: "quota", quotaMiB: quota },
        "将全服联机存档配额调整到 " +
          (quota ? quota + " MiB" : "不限总量") +
          "？",
      );
    };
    const root = $("saveRows");
    root.replaceChildren();
    if (!versions.length) root.textContent = "尚无联机存档。";
    for (const [playerId, chain] of byOwner) {
      const head = chain[0];
      const box = document.createElement("article");
      box.className = "save-chain";
      const name = document.createElement("strong");
      name.textContent = head.name + " · " + playerId;
      box.append(name);
      for (const v of chain) {
        const row = document.createElement("div");
        row.className = "row between";
        const label = document.createElement("span");
        const state = v.held
          ? "待复核"
          : !v.approved
            ? "首次导入待审核"
            : v === head
              ? "当前"
              : "历史";
        label.textContent =
          "#" +
          v.version +
          " · " +
          state +
          " · " +
          new Date(v.created * 1000).toLocaleString() +
          " · " +
          v.tick.toLocaleString() +
          " 刻 · " +
          fmtSize(v.bytes);
        row.append(label);
        const actions = document.createElement("div");
        actions.className = "row";
        const control = (action, text, prompt) => {
          const button = document.createElement("button");
          button.textContent = text;
          button.onclick = () =>
            changeSave(
              { action, playerId, version: head.version, target: v.version },
              head.name + " · #" + v.version + "\n" + prompt,
            );
          actions.append(button);
        };
        if (strict && v === head) {
          if (!v.approved || v.held)
            control(
              "approve",
              v.held ? "解除暂停" : "批准",
              "确认信任此存档并允许该玩家载入？",
            );
          if (!v.approved)
            control(
              "reject",
              "驳回",
              "丢弃待审核的导入副本？玩家本地文件不会改变。",
            );
          else if (!v.held)
            control("hold", "暂停", "暂停该玩家的联机档，直到重新审核？");
        } else if (strict && v.approved && !v.held) {
          control(
            "restore",
            "恢复此版本",
            "确认恢复这位玩家的完整存档？其中所有据点会一起回退，已发生的交易不会撤销。超过 5 个版本将淘汰最早的一份。",
          );
        }
        row.append(actions);
        box.append(row);
      }
      root.append(box);
    }
  } catch {
    toast("读取存档列表失败。", true);
  }
}
function renderMods() {
  if (!lastData) return;
  const q = ($("modSearch").value || "").trim().toLowerCase();
  const rows = (lastData.mods || []).filter(
    (m) =>
      !q ||
      (m.name || "").toLowerCase().includes(q) ||
      (m.packageId || "").toLowerCase().includes(q) ||
      String(m.workshopId || "").includes(q),
  );
  $("modRows").innerHTML =
    rows
      .slice(0, 200)
      .map(
        (m) =>
          `<tr><td>${esc(m.name || m.packageId)}</td><td class="muted">${esc(m.packageId)}${m.workshopId > 0 ? " · 工坊 " + m.workshopId : ""}</td><td><button data-id="${esc(m.packageId)}" onclick="modAct('ban',this.dataset.id)">禁用</button> <button data-id="${esc(m.packageId)}" onclick="modAct('allow',this.dataset.id)">允许</button></td></tr>`,
      )
      .join("") || '<tr><td colspan="3" class="muted">暂无上报模组</td></tr>';
}
function render() {
  const d = lastData;
  const m = d.metrics;
  $("srvTitle").textContent = m.serverName || "星环共境";
  $("srvSub").textContent =
    `游戏端口 ${m.gamePort} · 面板端口 ${m.webPanelPort} · 在线 ${m.onlinePlayers}/${m.maxPlayers}` +
    (m.advertisingPublic ? " · 公网已公开" : "");
  renderKpis(m);
  histUp.push(m.totalSentBytesPerSec);
  histDown.push(m.totalRecvBytesPerSec);
  if (histUp.length > 60) {
    histUp.shift();
    histDown.shift();
  }
  drawChart();
  $("worldInfo").textContent = m.worldSummary;
  $("playerRows").innerHTML =
    (m.players || [])
      .map(
        (p) =>
          `<tr><td><strong>${esc(p.displayName)}</strong><div class="muted">${esc(p.playerId)}</div></td><td>${esc(p.role)}</td><td>${p.pingMs} ms</td><td>${fmtRate(p.sentBytesPerSec)} / ${fmtRate(p.recvBytesPerSec)}</td><td class="muted">${fmtSize(p.totalWireSent)} / ${fmtSize(p.totalWireReceived)}</td><td>${p.modCount}</td><td><button data-id="${esc(p.playerId)}" onclick="playerAct('grant_admin',this.dataset.id)">设为管理</button> <button data-id="${esc(p.playerId)}" onclick="playerAct('revoke_admin',this.dataset.id)">撤销</button> <button class="danger" data-id="${esc(p.playerId)}" onclick="playerAct('kick',this.dataset.id)">踢出</button></td></tr>`,
      )
      .join("") || '<tr><td colspan="7" class="muted">当前无在线玩家</td></tr>';
  $("colonyRows").innerHTML =
    (m.settlements || [])
      .map(
        (s) =>
          `<tr><td>${esc(s.settlementName)}</td><td>${esc(s.ownerName)}</td><td>${s.colonistCount}</td><td>${s.wealth}</td><td>${s.daysPassed}</td><td>${s.coopOpen ? "开放" : "关闭"}</td><td>${s.underRaid ? '<span class="bad">遇袭</span>' : '<span class="ok">正常</span>'}</td></tr>`,
      )
      .join("") || '<tr><td colspan="7" class="muted">暂无殖民地</td></tr>';
  $("chatLog").textContent = (d.chat || [])
    .map(
      (c) =>
        `[${new Date(c.unixTime * 1000).toLocaleTimeString()}] [${c.channel}] ${c.senderName}${c.targetName ? "→" + c.targetName : ""}: ${c.text}`,
    )
    .join("\n");
  $("chatLog").scrollTop = $("chatLog").scrollHeight;
  $("reqModStat").textContent = `核心模组清单：${m.requiredModsCount} 个`;
  $("banTags").innerHTML =
    (d.config.blockedModIds || [])
      .map(
        (id) =>
          `<span class="row" style="margin-bottom:4px"><code>${esc(id)}</code><button data-id="${esc(id)}" onclick="modAct('unban',this.dataset.id)">移除</button></span>`,
      )
      .join("") || '<span class="muted">无</span>';
  $("allowTags").innerHTML =
    (d.config.clientOptionalAllowlist || [])
      .map(
        (id) =>
          `<span class="row" style="margin-bottom:4px"><code>${esc(id)}</code><button data-id="${esc(id)}" onclick="modAct('unallow',this.dataset.id)">移除</button></span>`,
      )
      .join("") || '<span class="muted">无</span>';
  $("adminTags").innerHTML =
    (d.admins || [])
      .map(
        (id) =>
          `<span class="row" style="margin-bottom:4px"><strong>${esc(d.adminNames?.[id] || "尚未登录")}</strong><code>${esc(id)}</code><button data-player="${esc(id)}" onclick="playerAct('revoke_admin',this.dataset.player)">撤销</button></span>`,
      )
      .join("") || '<span class="muted">无</span>';
  renderMods();
  $("srvLog").textContent = (d.logs || []).join("\n");
  $("srvLog").scrollTop = $("srvLog").scrollHeight;
}
async function refresh() {
  try {
    const r = await api("/api/overview");
    if (r.ok) {
      lastData = r.data;
      if (!$("tab-saves").classList.contains("hide")) refreshSaves();
      render();
      if (
        !cfgDirty &&
        !$("tab-config").classList.contains("hide") &&
        !$("tab-config").contains(document.activeElement)
      )
        fillCfg(lastData.config);
    } else connected(false);
  } catch {
    connected(false);
  }
}
async function sendChat(ann) {
  const txt = $("chatText").value.trim();
  if (!txt) return;
  const r = await api("/api/chat", { text: txt, announce: ann });
  toast(r.data.message || "完成", !r.ok);
  if (r.ok) {
    $("chatText").value = "";
    refresh();
  }
}
async function playerAct(action, playerId) {
  if (!playerId) return;
  const r = await api("/api/player/action", { action, playerId });
  toast(r.data.message || "完成", !r.ok);
  if (r.ok) refresh();
}
async function modAct(op, pkg) {
  pkg = (pkg || "").trim();
  if (!pkg) return;
  const r = await api("/api/mods/" + op, { packageId: pkg });
  toast(r.data.message || "完成", !r.ok);
  if (r.ok) {
    $("banAdd").value = "";
    $("allowAdd").value = "";
    refresh();
  }
}
async function syncReqMods() {
  const r = await api("/api/mods/sync-required", {});
  toast(r.data.message || "完成", !r.ok);
  refresh();
}
async function clearReqMods() {
  const r = await api("/api/mods/clear-required", {});
  toast(r.data.message || "完成", !r.ok);
  refresh();
}
async function saveCfg() {
  const c = Object.assign({}, lastData.config, {
    serverName: $("cName").value,
    serverDescription: $("cDesc").value,
    maxPlayers: Number($("cMax").value) || 32,
    publicAddress: $("cPub").value,
    enableLanDiscovery: $("cLan").checked,
    advertiseToPublicDirectory: $("cPubOn").checked,
    blockDevMode: $("cDev").checked,
    allowPvpWar: $("cPvp").checked,
    homeClock: $("cHomeClock").value,
    enforceModPolicy: $("cMod").checked,
  });
  const pwd = $("cPwd").value;
  if (pwd) {
    c.changePassword = true;
    c.password = pwd;
  }
  const r = await api("/api/config", c);
  toast(r.data.message || "完成", !r.ok);
  if (r.ok) {
    cfgDirty = false;
    $("cPwd").value = "";
    refresh();
  }
}
async function resetWorld() {
  const now = Date.now();
  if (now > rstArmed) {
    rstArmed = now + 5000;
    $("rstBtn").textContent = "再次点击确认清空";
    setTimeout(() => {
      if (Date.now() > rstArmed) $("rstBtn").textContent = "清空世界存档";
    }, 5200);
    return;
  }
  rstArmed = 0;
  $("rstBtn").textContent = "清空世界存档";
  const r = await api("/api/world/reset", {});
  toast(r.data.message || "完成", !r.ok);
  refresh();
}
async function runCmd() {
  const cmd = $("cmdIn").value.trim();
  if (!cmd) return;
  $("cmdIn").value = "";
  const r = await api("/api/command", { command: cmd });
  toast(r.data.output || "已执行", !r.data.ok);
  refresh();
}
[
  "cName",
  "cDesc",
  "cMax",
  "cPub",
  "cPwd",
  "cLan",
  "cPubOn",
  "cDev",
  "cPvp",
  "cHomeClock",
  "cMod",
].forEach((id) => $(id).addEventListener("input", () => (cfgDirty = true)));
api("/api/me")
  .then((r) => {
    if (r.ok) showApp(r.data.username);
  })
  .catch(() => showLogin());
