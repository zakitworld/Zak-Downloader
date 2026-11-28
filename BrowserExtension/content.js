(() => {
  let entries = [];
  let dismissed = false;
  let current;
  let video;

  const host = document.createElement("div");
  host.style.cssText = "all:initial;position:fixed;z-index:2147483647;display:none";
  const shadow = host.attachShadow({ mode: "closed" });
  shadow.innerHTML = '<style>section{display:flex;border-radius:20px;background:#172238;color:white;box-shadow:0 2px 8px #0007;overflow:hidden;font:13px system-ui}button{color:inherit;background:none;border:0;padding:7px 10px;cursor:pointer;font:inherit}button:hover,button:focus-visible{background:#344463}</style><section><button type="button">Download Video</button><button type="button" aria-label="Dismiss video download button">×</button></section>';
  const [save, close] = shadow.querySelectorAll("button");
  document.documentElement.append(host);

  function position() {
    const box = video?.getBoundingClientRect();
    const anchor = box && Math.min(innerWidth, box.right) - 160;
    const visible = !dismissed && current && box && box.width >= 160 && box.bottom > 40 &&
      box.top < innerHeight && anchor > 0 && !document.fullscreenElement;
    host.style.display = visible ? "block" : "none";
    if (visible) {
      host.style.top = Math.max(4, box.top + 8) + "px";
      host.style.left = anchor + "px";
    }
  }

  function selectVideo() {
    current = null;
    video = null;
    for (const node of document.querySelectorAll("video")) {
      const source = node.currentSrc || node.src;
      const entry = entries.find(item => item.url === source) ||
        (!node.paused && source.startsWith("blob:") ? entries.find(item => item.kind !== "Audio") : null);
      if (entry && node.getBoundingClientRect().width >= 160) {
        current = entry;
        video = node;
        break;
      }
    }
    position();
  }

  async function refresh() {
    const reply = await chrome.runtime.sendMessage({ action: "mediaList" }).catch(() => null);
    entries = reply?.entries || [];
    selectVideo();
  }

  save.addEventListener("click", async event => {
    if (!event.isTrusted || !current || save.disabled) return;
    save.disabled = true;
    const reply = await chrome.runtime.sendMessage({ action: "saveMedia", id: current.id }).catch(() => null);
    save.textContent = reply?.ok ? "Saved in app"
      : reply?.status === "PendingProposal" ? "Confirm in app"
      : reply?.status === "Rejected" ? "Request declined" : "App unavailable";
    setTimeout(() => {
      save.textContent = "Download Video";
      save.disabled = false;
    }, 2500);
  });
  close.addEventListener("click", event => {
    if (!event.isTrusted) return;
    dismissed = true;
    position();
  });
  chrome.runtime.onMessage.addListener((message, _, respond) => {
    if (message.action === "mediaTitle") {
      const videos = [...document.querySelectorAll("video")];
      const match = videos.find(node => node.currentSrc === message.url || node.src === message.url)
        || (videos.length === 1 ? videos[0] : null);
      respond({ title: (match?.title || match?.getAttribute("aria-label") || document.title).trim().slice(0, 150) });
    }
    if (message.action === "mediaChanged") void refresh();
  });
  document.addEventListener("play", selectVideo, true);
  document.addEventListener("loadedmetadata", selectVideo, true);
  window.addEventListener("scroll", position, { passive: true, capture: true });
  window.addEventListener("resize", position, { passive: true });
  document.addEventListener("fullscreenchange", position);
  void refresh();
})();
