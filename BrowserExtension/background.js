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

function extension(value) {
  return /\.([a-z0-9]+)$/i.exec(value || "")?.[1].toLowerCase();
}

async function handoff(url, name, referrer, tabId, firstParty = referrer, adaptive = false) {
  const parsed = address(url);
  if (!parsed) return { ok: false, error: "This item has no HTTP download URL." };
  const reference = address(referrer);
  let cookies;
  // Keep browser cookies scoped to first-party requests and the matching browser store.
  if (!firstParty || address(firstParty)?.origin === parsed.origin) {
    const stores = tabId == null ? [] : await chrome.cookies.getAllCookieStores();
    const storeId = stores.find(store => store.tabIds.includes(tabId))?.id;
    const matches = await chrome.cookies.getAll({ url: parsed.href, ...(storeId && { storeId }) });
    cookies = matches.filter(cookie => !cookie.partitionKey)
      .map(cookie => cookie.name + "=" + cookie.value).join("; ");
  }
  return askHost({
    action: "download", url: parsed.href, fileName: name, referer: reference?.href,
    userAgent: navigator.userAgent, cookies, adaptive
  });
}

chrome.downloads.onCreated.addListener(item => {
  void intercept(item).catch(() => {});
});

chrome.downloads.onChanged.addListener(change => {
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
  let paused = false;
  let canceled = false;
  try {
    await chrome.downloads.pause(item.id);
    paused = true;
    const referrer = item.referrer || (original?.origin !== resolved.origin ? original?.href : undefined);
    const reply = await handoff(resolved.href, filename(item.filename), referrer);
    if (reply?.ok) {
      await chrome.downloads.cancel(item.id);
      canceled = true;
      await chrome.downloads.erase({ id: item.id });
    }
  } finally {
    if (paused && !canceled) await chrome.downloads.resume(item.id).catch(() => {});
    pendingDownloads.delete(item.id);
  }
}

function key(tabId) {
  return "media:" + tabId;
}

async function candidates(tabId) {
  const name = key(tabId);
  return (await chrome.storage.session.get(name))[name] || [];
}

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
  const adaptive = /\.(m3u8|mpd)$/i.test(url.pathname);
  const sent = new Map(details.requestHeaders?.map(field => [field.name.toLowerCase(), field.value]));
  if (requestHeadersById.size >= 256)
    requestHeadersById.delete(requestHeadersById.keys().next().value);
  requestHeadersById.set(details.requestId, {
    url: url.href,
    referer: sent.get("referer"),
    exact: adaptive ? {
      referer: sent.get("referer"),
      origin: sent.get("origin"),
      userAgent: sent.get("user-agent"),
      cookies: sent.get("cookie")
    } : null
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
      referer: request?.referer, exact: playlist ? request?.exact : null,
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
  const entries = (await candidates(tabId)).filter(entry => entry.page === tab.url);

  if (message.action === "mediaList")
    return { ok: true, entries: entries.map(({ id, url, title, kind, name }) => ({ id, url, title, kind, name })) };
  if (message.action !== "saveMedia") return { ok: false };

  const entry = entries.find(item => item.id === message.id);
  if (!entry) return { ok: false, error: "This media is no longer available on the current page." };
  if (entry.kind === "Manifest") {
    if (entry.exact) return askHost({
      action: "download", url: entry.url, fileName: entry.name, adaptive: true, ...entry.exact
    });
    return handoff(entry.url, entry.name, entry.referer, tabId, entry.page, true);
  }
  return handoff(entry.url, entry.name, entry.referer, tabId, entry.page);
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  processMessage(message, sender).then(respond, () => respond({ ok: false, error: "Request failed." }));
  return true;
});
