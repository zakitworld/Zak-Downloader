const { strict: assert } = require("node:assert");
const { randomUUID } = require("node:crypto");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { test } = require("node:test");
const vm = require("node:vm");

const worker = readFileSync(join(__dirname, "../BrowserExtension/background.js"), "utf8");
const url = "https://files.example/file.zip";

function browser(nativeReply, cookieStores = [], tab = {}) {
  const session = {};
  const operations = [];
  const item = { id: 42, state: "in_progress", paused: false, url, totalBytes: 2_048 };
  const event = () => ({ addListener() {} });
  const chrome = {
    storage: {
      local: { get: async () => ({ enabled: true, extensions: "zip" }) },
      session: {
        get: async () => ({ ...session }),
        set: async values => Object.assign(session, values),
        remove: async key => { delete session[key]; }
      }
    },
    alarms: { get: async () => null, create: async () => {}, onAlarm: event() },
    cookies: {
      getAllCookieStores: async () => cookieStores,
      getAll: async options => {
        operations.push("cookie-store:" + options.storeId);
        return [{ name: "session", value: "private" }, { name: "partitioned", value: "ignored", partitionKey: {} }];
      }
    },
    downloads: {
      onCreated: event(), onChanged: event(),
      search: async () => item.state === "erased" ? [] : [item],
      pause: async () => { operations.push("pause"); item.paused = true; },
      resume: async () => { operations.push("resume"); item.paused = false; },
      cancel: async () => { operations.push("cancel"); item.state = "interrupted"; },
      erase: async () => { operations.push("erase"); item.state = "erased"; }
    },
    runtime: {
      id: "test-extension",
      onMessage: event(),
      sendNativeMessage: async (_, message) => {
        operations.push(message.action);
        return nativeReply(message);
      }
    },
    tabs: { onUpdated: event(), onRemoved: event(), get: async () => tab },
    webRequest: { onSendHeaders: event(), onCompleted: event(), onErrorOccurred: event(), onHeadersReceived: event() }
  };
  const restartWorker = () => {
    const context = vm.createContext({ chrome, item, URL, navigator: { userAgent: "test" }, crypto: { randomUUID } });
    vm.runInContext(worker, context);
    return context;
  };
  return { item, operations, session, restartWorker };
}

test("reconciles a lost acceptance reply before canceling the browser item", async () => {
  let requestId;
  const { operations, session, restartWorker } = browser(message => {
    if (message.action === "download") {
      requestId = message.requestId;
      assert.equal(message.isAutomaticTakeover, true);
      assert.equal(message.totalBytes, 2_048);
      assert.equal(message.fileName, "file.zip");
      assert.equal(session["takeover:" + requestId].browserDownloadId, 42);
      throw Error("Lost IPC reply after commit");
    }
    assert.equal(message.action, "takeoverStatus");
    assert.equal(message.requestId, requestId);
    return { status: "Accepted" };
  });
  await vm.runInContext("intercept(item)", restartWorker());
  assert.deepEqual(operations, ["pause", "download", "takeoverStatus", "cancel", "erase"]);
  assert.deepEqual(session, {});
});

test("popup page handoff requests media extraction without intercepting a browser download", async () => {
  const { operations, restartWorker } = browser(message => {
    assert.equal(message.url, "https://www.youtube.com/watch?v=example");
    assert.equal(message.mediaPage, true);
    assert.equal(message.isAutomaticTakeover, false);
    assert.equal(message.cookies, "session=private");
    return { status: "Accepted" };
  }, [{ id: "page-store", tabIds: [17] }], {
    id: 17, url: "https://www.youtube.com/watch?v=example", active: true, incognito: false
  });
  const reply = await vm.runInContext('processMessage({ action: "sendPage", tabId: 17 }, { id: "test-extension" })',
    restartWorker());
  assert.equal(reply.status, "Accepted");
  assert.deepEqual(operations, ["cookie-store:page-store", "download"]);
});

test("worker restart preserves a pending confirmation and dismissal resumes the browser", async () => {
  let rejected = false;
  const { operations, session, restartWorker } = browser(message => {
    if (message.action === "download") throw Error("Timed out while dialog was open");
    return { status: rejected ? "Rejected" : "PendingProposal" };
  });
  await vm.runInContext("intercept(item)", restartWorker());
  assert.deepEqual(operations, ["pause", "download", "takeoverStatus"]);
  assert.equal(Object.keys(session).length, 1);

  rejected = true;
  await vm.runInContext("activeTakeovers().then(requests => reconcileTakeover(requests[0]))", restartWorker());
  await vm.runInContext("intercept(item)", restartWorker());
  assert.deepEqual(operations, ["pause", "download", "takeoverStatus", "takeoverStatus", "resume"]);
  assert.deepEqual(session, { "declined-takeover:42": true });
});

test("unreachable desktop resumes the browser after the proposal expires", async () => {
  const { operations, session, restartWorker } = browser(() => { throw Error("Offline"); });
  await vm.runInContext("intercept(item)", restartWorker());
  const [request] = Object.values(session);
  request.expires = Date.now() - 1;
  await vm.runInContext("activeTakeovers().then(requests => reconcileTakeover(requests[0]))", restartWorker());
  assert.deepEqual(operations, ["pause", "download", "takeoverStatus", "takeoverStatus", "rejectTakeover", "resume"]);
  assert.deepEqual(session, { "declined-takeover:42": true });
});

test("handoff reads cookies only from the resolved tab store and leaves no candidate credentials", async () => {
  const messages = [];
  const { operations, session, restartWorker } = browser(message => {
    messages.push({ ...message });
    return { status: "Accepted" };
  }, [{ id: "exact", tabIds: [17] }, { id: "other", tabIds: [23] }]);
  const context = restartWorker();
  await vm.runInContext('handoff(item.url, "file.zip", item.url, 17)', context);
  await vm.runInContext('handoff(item.url, "file.zip", item.url, 100)', context);
  await vm.runInContext('handoff(item.url, "file.zip", "https://third.example/", 17)', context);
  assert.deepEqual(operations, ["cookie-store:exact", "download", "download", "download"]);
  assert.equal(messages[0].cookies, "session=private");
  assert.equal(messages[1].cookies, undefined);
  assert.equal(messages[2].cookies, undefined);
  assert.deepEqual(session, {});
});
