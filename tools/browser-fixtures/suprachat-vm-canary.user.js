// ==UserScript==
// @name SupraChat isolated native VM canary
// @namespace https://suprachat.invalid/synthetic-fixtures
// @version 0.0.1
// @description Synthetic loopback GM storage and content injection fixture; never install in a personal profile.
// @match http://127.0.0.1/suprachat-vm-fixture/*
// @run-at document-start
// @inject-into content
// @noframes
// @grant GM.getValue
// @grant GM.setValue
// ==/UserScript==

(async () => {
  "use strict";
  if (location.hostname !== "127.0.0.1" ||
      !location.pathname.startsWith("/suprachat-vm-fixture/")) return;

  const report = receipt => {
    const publish = () => document.documentElement?.setAttribute(
      "data-suprachat-vm-canary", JSON.stringify(receipt));
    if (document.documentElement) publish();
    else document.addEventListener("DOMContentLoaded", publish, { once: true });
  };
  try {
    const key = "suprachat.synthetic.native.canary.counter";
    const previous = await GM.getValue(key, 0);
    if (!Number.isSafeInteger(previous) || previous < 0 || previous > 10)
      throw new Error("fixture counter boundary");
    await GM.setValue(key, previous + 1);
    const observed = await GM.getValue(key, -1);
    report({ schema: "suprachat-vm-canary/v1", contentScriptObserved: true,
      gmStorageReadback: observed === previous + 1, counter: observed,
      syntheticOnly: true });
  } catch {
    report({ schema: "suprachat-vm-canary/v1", contentScriptObserved: true,
      gmStorageReadback: false, syntheticOnly: true });
  }
})();
