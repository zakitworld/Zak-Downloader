const enabled = document.querySelector("#enabled");
const extensions = document.querySelector("#extensions");
const status = document.querySelector("#status");
const media = document.querySelector("#media");
const feedback = document.querySelector("#feedback");
const sendPage = document.querySelector("#send-page");

async function send(message) {
  try { return await chrome.runtime.sendMessage(message); }
  catch { return { ok: false, error: "The browser bridge is unavailable." }; }
}

async function initialize() {
  const settings = await chrome.storage.local.get({
    enabled: false, extensions: "zip, rar, 7z, exe, msi, iso, mp4, mkv, pdf, mp3"
  });
  enabled.checked = settings.enabled;
  extensions.value = settings.extensions;
  enabled.addEventListener("change", () => chrome.storage.local.set({ enabled: enabled.checked }));
  extensions.addEventListener("change", () => chrome.storage.local.set({ extensions: extensions.value }));

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  sendPage.disabled = !tab?.id || tab.incognito || !/^https?:/i.test(tab.url || "");
  sendPage.addEventListener("click", async () => {
    sendPage.disabled = true;
    try {
      const reply = await send({ action: "sendPage", tabId: tab.id });
      feedback.textContent = reply?.ok ? "Saved in Zak Downloader."
        : reply?.status === "PendingProposal" ? "Choose a media format in Zak Downloader."
        : reply?.status === "Rejected" ? "Media request declined." : reply?.error || "Could not send this page.";
      feedback.hidden = false;
    } finally { sendPage.disabled = false; }
  });
  const [connection, items] = await Promise.all([
    send({ action: "ping" }),
    send({ action: "mediaList", tabId: tab?.id })
  ]);
  status.textContent = connection?.ok ? "App connected" : "App offline";
  status.dataset.connected = String(connection?.ok === true);
  media.replaceChildren();
  if (!items?.entries?.length) {
    const empty = document.createElement("li");
    empty.textContent = "No media detected yet.";
    media.append(empty);
    return;
  }

  const groups = new Map();
  for (const item of items.entries) {
    const title = item.title || "Media";
    if (!groups.has(title)) {
      const group = document.createElement("li");
      group.className = "media-group";
      const heading = document.createElement("h3");
      heading.textContent = title;
      const list = document.createElement("ul");
      group.append(heading, list);
      media.append(group);
      groups.set(title, list);
    }
    const row = document.createElement("li");
    const label = document.createElement("span");
    label.textContent = item.name;
    label.title = item.kind + " · " + item.name;
    const button = document.createElement("button");
    button.textContent = item.kind === "Manifest" ? "Save MP4" : "Download";
    button.addEventListener("click", async () => {
      button.disabled = true;
      const reply = await send({ action: "saveMedia", tabId: tab.id, id: item.id });
      feedback.textContent = reply?.ok ? "Saved in Zak Downloader."
        : reply?.status === "PendingProposal" ? "Finish adding the download in Zak Downloader."
        : reply?.status === "Rejected" ? "Download request declined."
        : reply?.error || "Could not send this media.";
      feedback.hidden = false;
      button.disabled = false;
    });
    row.append(label, button);
    groups.get(title).append(row);
  }
}

initialize().catch(() => {
  status.textContent = "App unavailable";
  media.textContent = "Media list unavailable.";
});
