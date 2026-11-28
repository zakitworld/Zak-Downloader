const host = "com.custom.downloadmanager";
const defaults = {
  enabled: false,
  extensions: "zip, rar, 7z, exe, msi, iso, mp4, mkv, pdf, mp3"
};
const minimumBytes = 1024 * 1024;
const maxCandidates = 15;
const pendingUpdates = new Map();
const requestHeadersById = new Map();
const pendingDownloads = new Set();
const takeoverPrefix = "takeover:";
const declinedPrefix = "declined-takeover:";
const takeoverAlarm = "reconcile-takeovers";
const takeoverLifetime = 120_000;

function address(value) {
  try {
    const url = new URL(value);
    return /^https?:$/.test(url.protocol) && !url.username && !url.password ? url : null;
  } catch {
    return null;
  }
}

function askHost(message) {
  return chrome.runtime.sendNativeMessage(host, message).catch(() => ({
    ok: false, error: "Desktop app or native host unavailable."
  }));
}

function filename(value) {
  return value?.split(/[\\/]/).pop() || null;
}

function downloadName(item, url) {
  const name = filename(item.filename);
  if (name) return name;
  try { return decodeURIComponent(url.pathname.split("/").pop() || "") || null; }
  catch { return null; }
}

function extension(value) {
  return /\.([a-z0-9]+)$/i.exec(value || "")?.[1].toLowerCase();
}

async function sendDownload(message, takeover = null) {
  const requestId = takeover?.requestId ?? crypto.randomUUID();
  const reply = await askHost({
    action: "download",
    requestId,
    expiresUtc: new Date(takeover?.expires ?? Date.now() + takeoverLifetime).toISOString(),
    isAutomaticTakeover: takeover !== null,
    totalBytes: takeover?.totalBytes,
    ...message
  });
  if (takeover || reply?.status) return reply;
  const status = await askHost({ action: "takeoverStatus", requestId });
  return status?.status ? status : reply;
}

async function handoff(url, name, referrer, tabId, firstParty = referrer, adaptive = false, takeover = null, mediaPage = false) {
  const parsed = address(url);
  if (!parsed) return { ok: false, error: "This item has no HTTP download URL." };
  const reference = address(referrer);
  let cookies;
  // Keep browser cookies scoped to first-party requests and the matching browser store.
  if (tabId != null && address(firstParty)?.origin === parsed.origin) {
    const stores = await chrome.cookies.getAllCookieStores();
    const storeId = stores.find(store => store.tabIds.includes(tabId))?.id;
    if (storeId != null) {
      const matches = await chrome.cookies.getAll({ url: parsed.href, storeId });
      cookies = matches.filter(cookie => !cookie.partitionKey)
        .map(cookie => cookie.name + "=" + cookie.value).join("; ");
    }
  }
  const message = {
    url: parsed.href, fileName: name,
    referer: reference?.origin === parsed.origin ? reference.href : reference && reference.origin + "/",
    userAgent: navigator.userAgent, cookies, adaptive, mediaPage
  };
  try { return await sendDownload(message, takeover); }
  finally { delete message.cookies; cookies = undefined; }
}

chrome.downloads.onCreated.addListener(item => {
  void intercept(item).catch(() => {});
});

chrome.downloads.onChanged.addListener(change => {
  if (change.state?.current && change.state.current !== "in_progress")
    void chrome.storage.session.remove(declinedPrefix + change.id).catch(() => {});
  if (!change.filename?.current && !change.finalUrl?.current) return;
  void chrome.downloads.search({ id: change.id }).then(([item]) => {
    if (item) return intercept(item);
  }).catch(() => {});
});

async function intercept(item) {
  if (item.incognito || item.state !== "in_progress" || item.byExtensionId) return;
  const original = address(item.url);
  const resolved = address(item.finalUrl) || original;
  if (!resolved) return;

  const config = await chrome.storage.local.get(defaults);
  const extensions = new Set(config.extensions.toLowerCase().split(/[\s,]+/).map(part => part.replace(/^\./, "")));
  const ext = extension(filename(item.filename)) || extension(resolved.pathname) || extension(original?.pathname);
  if (!config.enabled || !extensions.has(ext) || pendingDownloads.has(item.id)) return;

  pendingDownloads.add(item.id);
  try {
    const declinedKey = declinedPrefix + item.id;
    if ((await chrome.storage.session.get(declinedKey))[declinedKey]) return;
    const existing = await activeTakeovers();
    if (existing.some(request => request.browserDownloadId === item.id)) return;
    const takeover = {
      requestId: crypto.randomUUID(), browserDownloadId: item.id, expires: Date.now() + takeoverLifetime,
      totalBytes: Number.isSafeInteger(item.totalBytes) && item.totalBytes > 0 ? item.totalBytes : undefined
    };
    // Schedule recovery and persist ownership before pausing the browser item.
    if (!await chrome.alarms.get(takeoverAlarm))
      await chrome.alarms.create(takeoverAlarm, { periodInMinutes: 0.5 });
    const key = takeoverPrefix + takeover.requestId;
    await chrome.storage.session.set({ [key]: takeover });
    try {
      await chrome.downloads.pause(item.id);
    } catch {
      // Recovery inspects the browser item if the pause outcome is uncertain.
      await reconcileTakeover(takeover, { status: "Rejected" });
      return;
    }
    const referrer = item.referrer || (original?.origin !== resolved.origin ? original?.href : undefined);
    const reply = await handoff(resolved.href, downloadName(item, resolved), referrer, undefined, referrer, false, takeover)
      .catch(() => null);
    await reconcileTakeover(takeover, reply);
  } finally {
    pendingDownloads.delete(item.id);
  }
}

async function activeTakeovers() {
  const session = await chrome.storage.session.get(null);
  return Object.entries(session).filter(([key]) => key.startsWith(takeoverPrefix)).map(([, value]) => value);
}

async function reconcileTakeover(takeover, reply) {
  const { requestId, browserDownloadId, expires } = takeover;
  if (!["Accepted", "Rejected"].includes(reply?.status))
    reply = await askHost({ action: "takeoverStatus", requestId });
  if (reply?.status === "Unknown")
    reply = await askHost({ action: "rejectTakeover", requestId });
  if (!["Accepted", "Rejected"].includes(reply?.status)) {
    if (Date.now() < expires) return;
    reply = await askHost({ action: "rejectTakeover", requestId });
    if (reply?.status === "PendingProposal") return;
  }

  const [item] = await chrome.downloads.search({ id: browserDownloadId });
  if (reply?.status === "Accepted") {
    if (item?.state === "in_progress") await chrome.downloads.cancel(browserDownloadId);
    if (item && item.state !== "complete") await chrome.downloads.erase({ id: browserDownloadId });
  } else if (item?.state === "in_progress") {
    await chrome.storage.session.set({ [declinedPrefix + browserDownloadId]: true });
    if (item.paused) await chrome.downloads.resume(browserDownloadId);
  }
  await chrome.storage.session.remove(takeoverPrefix + requestId);
}

chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name !== takeoverAlarm) return;
  void activeTakeovers().then(requests => Promise.allSettled(requests.map(async request => {
    const id = request.browserDownloadId;
    if (pendingDownloads.has(id)) return;
    pendingDownloads.add(id);
    try { await reconcileTakeover(request); }
    finally { pendingDownloads.delete(id); }
  }))).catch(() => {});
});

function key(tabId) {
  return "media:" + tabId;
}

async function candidates(tabId) {
  const name = key(tabId);
  const entries = (await chrome.storage.session.get(name))[name] || [];
  return entries.map(({ exact, cookies, authorization, ...candidate }) => candidate);
}

// Older workers kept replayable headers on media candidates. Remove those rows on upgrade.
void chrome.storage.session.get(null).then(async session => {
  const legacy = Object.entries(session).filter(([name, entries]) => name.startsWith("media:") &&
    Array.isArray(entries) && entries.some(entry => Object.hasOwn(entry, "exact")));
  for (const [name] of legacy)
    await updateCandidates(Number(name.slice(6)), async () =>
      chrome.storage.session.set({ [name]: await candidates(Number(name.slice(6))) }));
}).catch(() => {});

function updateCandidates(tabId, operation) {
  const update = (pendingUpdates.get(tabId) || Promise.resolve()).catch(() => {}).then(operation);
  pendingUpdates.set(tabId, update);
  void update.finally(() => {
    if (pendingUpdates.get(tabId) === update) pendingUpdates.delete(tabId);
  }).catch(() => {});
  return update;
}

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status === "loading" || change.url)
    void updateCandidates(tabId, () => chrome.storage.session.remove(key(tabId)));
});
chrome.tabs.onRemoved.addListener(tabId => {
  void updateCandidates(tabId, () => chrome.storage.session.remove(key(tabId)));
});

const mediaRequestFilter = {
  urls: ["http://*/*", "https://*/*"],
  types: ["media", "xmlhttprequest", "other", "main_frame", "sub_frame"]
};

chrome.webRequest.onSendHeaders.addListener(details => {
  if (details.tabId < 0) return;
  const url = address(details.url);
  if (!url) return;
  const referer = details.requestHeaders?.find(field => field.name.toLowerCase() === "referer")?.value;
  if (requestHeadersById.size >= 256)
    requestHeadersById.delete(requestHeadersById.keys().next().value);
  requestHeadersById.set(details.requestId, {
    url: url.href,
    referer
  });
}, mediaRequestFilter, ["requestHeaders", "extraHeaders"]);

function clearRequestHeaders(details) {
  requestHeadersById.delete(details.requestId);
}

chrome.webRequest.onCompleted.addListener(clearRequestHeaders, mediaRequestFilter);
chrome.webRequest.onErrorOccurred.addListener(clearRequestHeaders, mediaRequestFilter);

chrome.webRequest.onHeadersReceived.addListener(details => {
  if (details.tabId >= 0 && details.statusCode >= 200 && details.statusCode < 300)
    void detectMedia(details, requestHeadersById.get(details.requestId)).catch(() => {});
}, { urls: ["http://*/*", "https://*/*"] }, ["responseHeaders"]);

async function detectMedia(details, request) {
  const parsed = address(details.url);
  if (!parsed) return;
  if (request?.url !== parsed.href) request = null;
  const headers = new Map(details.responseHeaders?.map(field => [field.name.toLowerCase(), field.value]));
  const mime = (headers.get("content-type") || "").split(";")[0].trim().toLowerCase();
  const playlist = /\.(m3u8|mpd)$/i.test(parsed.pathname) ||
    ["application/vnd.apple.mpegurl", "application/x-mpegurl", "application/dash+xml"].includes(mime);
  if (!playlist && !/^(audio|video)\//.test(mime)) return;

  const total = /\/(\d+)$/.exec(headers.get("content-range") || "")?.[1];
  const bytes = Number(total || headers.get("content-length"));
  // Adaptive streaming manifests describe a stream and are usually much smaller than the media itself.
  if (!playlist && !(bytes > minimumBytes)) return;
  const tab = await chrome.tabs.get(details.tabId);
  if (tab.incognito || !tab.active || !tab.url) return;

  const titled = await chrome.tabs.sendMessage(tab.id, { action: "mediaTitle", url: parsed.href },
    { frameId: 0 }).catch(() => null);
  const title = titled?.title || tab.title || "Media";
  await updateCandidates(details.tabId, async () => {
    const current = await chrome.tabs.get(details.tabId);
    if (current.url !== tab.url) return;
    const entries = await candidates(tab.id);
    const previous = entries.find(entry => entry.url === parsed.href);
    const item = {
      id: previous?.id || crypto.randomUUID(), url: parsed.href, page: tab.url, title,
      referer: request?.referer,
      name: filename(parsed.pathname) || (playlist ? "Stream manifest" : "Media"),
      kind: playlist ? "Manifest" : mime.startsWith("audio/") ? "Audio" : "Video"
    };
    await chrome.storage.session.set({ [key(tab.id)]: [item, ...entries.filter(entry => entry.id !== item.id)].slice(0, maxCandidates) });
    await chrome.tabs.sendMessage(tab.id, { action: "mediaChanged" }, { frameId: 0 }).catch(() => {});
  });
}

async function processMessage(message, sender) {
  if (sender.id !== chrome.runtime.id) return { ok: false };
  if (message.action === "ping" && !sender.tab) return askHost({ action: "ping" });
  const tabId = sender.tab?.id ?? message.tabId;
  if (!Number.isInteger(tabId)) return { ok: false };
  const tab = await chrome.tabs.get(tabId);
  if (tab.incognito) return { ok: false };
  if (message.action === "sendPage" && !sender.tab) {
    const page = address(tab.url);
    if (!page || !tab.active) return { ok: false, error: "Select an active HTTP or HTTPS page." };
    return handoff(page.href, null, null, tab.id, page.href, false, null, true);
  }
  const entries = (await candidates(tabId)).filter(entry => entry.page === tab.url);

  if (message.action === "mediaList")
    return { ok: true, entries: entries.map(({ id, url, title, kind, name }) => ({ id, url, title, kind, name })) };
  if (message.action !== "saveMedia") return { ok: false };

  const entry = entries.find(item => item.id === message.id);
  if (!entry) return { ok: false, error: "This media is no longer available on the current page." };
  return handoff(entry.url, entry.name, entry.referer, tabId, entry.page, entry.kind === "Manifest");
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  processMessage(message, sender).then(respond, () => respond({ ok: false, error: "Request failed." }));
  return true;
});
