import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import vm from "node:vm";
import { createRequire } from "node:module";
import { fileURLToPath, pathToFileURL } from "node:url";

// Exercise the actual bundled bridge script without a desktop, shell, network,
// clipboard or provider. This checks bridge behavior, not native AT acceptance.
const html = fs.readFileSync(new URL("../SupraChat/TerminalAssets/terminal.html", import.meta.url), "utf8");
const script = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].at(-1)[1];
const token = "TERMINAL_DOCUMENT_TOKEN";
const request = "0123456789abcdef0123456789abcdef";

function harness(lines = [], mediaValues = {}) {
    const messages = [];
    const media = new Map();
    const attributes = new Map();
    let terminal;
    class Terminal {
        static strings = {};
        constructor(options) {
            terminal = this;
            this.options = options;
            this.cols = 80;
            this.rows = 24;
            this.writes = [];
            this.buffer = { active: {
                length: lines.length,
                getLine: (index) => ({ translateToString: () => lines[index] })
            } };
            this.textarea = { setAttribute: (name, value) => attributes.set(name, value) };
        }
        loadAddon() {}
        open() {}
        attachCustomKeyEventHandler(callback) { this.key = callback; }
        onData(callback) { this.input = callback; }
        onResize(callback) { this.resize = callback; }
        write(value) { this.writes.push(value); }
        reset() { this.resets = (this.resets ?? 0) + 1; }
        focus() { this.focused = true; }
        getSelection() { return "selected text"; }
    }
    const elements = { terminal: {}, "system-colors": {} };
    const document = {
        addEventListener: (_name, callback) => { document.ready = callback; },
        getElementById: (id) => elements[id],
        documentElement: { style: {} }, body: { style: {} }
    };
    const window = {
        invokeCSharpAction: (body) => messages.push(JSON.parse(body)),
        matchMedia: (query) => {
            const item = {
                matches: !!mediaValues[query],
                addEventListener: (_name, callback) => { item.change = callback; }
            };
            media.set(query, item);
            return item;
        }
    };
    const context = vm.createContext({
        window, document, Terminal, TextEncoder,
        FitAddon: { FitAddon: class { fit() {} } },
        ResizeObserver: class { observe() {} },
        getComputedStyle: () => ({ backgroundColor: "rgb(0, 0, 0)", color: "rgb(255, 255, 255)" })
    });
    vm.runInContext(script, context);
    document.ready();
    return { terminal, messages, media, attributes, action: window.terminalAction };
}

function key(overrides = {}) {
    return {
        key: "F6", type: "keydown", ctrlKey: false, altKey: false, metaKey: false,
        shiftKey: false, isComposing: false, keyCode: 117, repeat: false,
        getModifierState: () => false,
        preventDefault() { this.prevented = true; },
        stopPropagation() { this.stopped = true; },
        ...overrides
    };
}

test("F6 and Shift+F6 request native regions without sending terminal input", () => {
    const { terminal, messages } = harness();
    const next = key();
    assert.equal(terminal.key(next), false);
    assert.equal(next.prevented, true);
    assert.equal(next.stopped, true);
    assert.deepEqual(messages.at(-1), { token, kind: "focus-region", direction: "next" });
    assert.equal(terminal.key(key({ shiftKey: true })), false);
    assert.deepEqual(messages.at(-1), { token, kind: "focus-region", direction: "previous" });
    assert.equal(messages.some(x => x.kind === "input"), false);
});

test("F6 repeat and keyup are consumed without duplicate navigation", () => {
    const { terminal, messages } = harness();
    const before = messages.length;
    assert.equal(terminal.key(key({ repeat: true })), false);
    assert.equal(terminal.key(key({ type: "keyup" })), false);
    assert.equal(messages.length, before);
});

test("ordinary typing, Tab, modified function keys, AltGraph and IME are preserved", () => {
    const { terminal, messages } = harness();
    const before = messages.length;
    for (const overrides of [
        { key: "a" }, { key: "Tab" }, { key: "Tab", shiftKey: true },
        { key: "Enter" }, { key: "Escape" }, { key: "1", ctrlKey: true, altKey: true },
        { ctrlKey: true }, { altKey: true }, { metaKey: true },
        { isComposing: true }, { keyCode: 229 }, { getModifierState: (name) => name === "AltGraph" }
    ]) {
        const event = key(overrides);
        assert.equal(terminal.key(event), true, JSON.stringify(overrides));
        assert.equal(event.prevented, undefined);
    }
    assert.equal(messages.length, before);
    terminal.input("ภาษาไทย 😀\t");
    assert.deepEqual(messages.at(-1), { token, kind: "input", text: "ภาษาไทย 😀\t" });
});

test("input and selection remain bounded and preserve literal content", () => {
    const { terminal, messages, action } = harness();
    const before = messages.length;
    terminal.input("x".repeat(16385));
    assert.equal(messages.length, before);
    const literal = "');globalThis.injected=true;//\n<script>not executable</script>";
    action(token, "write", literal);
    assert.deepEqual(terminal.writes, [literal]);
    action(token, "write", { command: "arbitrary" });
    assert.equal(terminal.writes.length, 1);
    action(token, "selection", request);
    assert.equal(messages.at(-1).requestId, request);
    assert.equal(messages.at(-1).text, "selected text");
});

test("wrong document token and unknown actions cannot alter terminal or request output", () => {
    const { terminal, messages, action } = harness(["private output"]);
    const before = messages.length;
    for (const command of ["write", "reset", "focus", "snapshot", "selection", "preferences"])
        action("stale-document-token", command, request);
    action(token, "execute", "whoami");
    assert.equal(messages.length, before);
    assert.deepEqual(terminal.writes, []);
    assert.equal(terminal.resets, undefined);
    assert.equal(terminal.focused, undefined);
});

test("native output snapshot is explicit, request-fenced and read only", () => {
    const { terminal, messages, action } = harness(["first", "second", "", ""]);
    const before = messages.length;
    action(token, "snapshot", "not-a-request-id");
    action(token, "snapshot", { requestId: request });
    assert.equal(messages.length, before);
    action(token, "snapshot", request);
    assert.deepEqual(messages.at(-1), { token, kind: "snapshot", requestId: request, text: "first\nsecond" });
    assert.deepEqual(terminal.writes, []);
    assert.equal(messages.some(x => x.kind === "input"), false);
});

test("selection replies echo the request identity and refuse missing or malformed identities", () => {
    const { messages, action } = harness();
    const before = messages.length;
    action(token, "selection");
    action(token, "selection", "old");
    action(token, "selection", {});
    assert.equal(messages.length, before);
    action(token, "selection", request);
    assert.deepEqual(messages.at(-1), { token, kind: "selection", requestId: request, text: "selected text" });
});

test("snapshot stays within 16 KiB UTF-8 and never splits a Unicode code point", () => {
    for (const lines of [["é".repeat(20000)], ["😀".repeat(10000)], Array(3000).fill("ภาษาไทย")]) {
        const { messages, action } = harness(lines);
        action(token, "snapshot", request);
        const snapshot = messages.at(-1).text;
        assert.ok(Buffer.byteLength(snapshot, "utf8") <= 16384);
        assert.ok(snapshot.length > 0);
        assert.equal(snapshot.isWellFormed(), true);
        assert.equal(snapshot.includes("\ufffd"), false);
        assert.ok(JSON.stringify(messages.at(-1)).length < 110000);
    }
});

test("empty terminal returns an empty snapshot instead of fabricated output", () => {
    const { messages, action } = harness(["", ""]);
    action(token, "snapshot", request);
    assert.equal(messages.at(-1).text, "");
});

test("terminal exposes reader descriptions and minimum text contrast", () => {
    const { terminal, attributes } = harness();
    assert.equal(terminal.options.screenReaderMode, true);
    assert.equal(terminal.options.minimumContrastRatio, 4.5);
    assert.equal(terminal.options.smoothScrollDuration, 0);
    assert.equal(attributes.get("aria-describedby"), "terminal-help");
});

test("appearance and font preferences change the existing terminal without reset", () => {
    const { terminal, action } = harness();
    action(token, "preferences", { fontSize: 28, reducedMotion: true, appearance: "Dark" });
    assert.equal(terminal.options.fontSize, 28);
    assert.equal(terminal.options.cursorBlink, false);
    assert.equal(terminal.options.theme.background, "#171717");
    action(token, "preferences", { fontSize: 1, reducedMotion: false, appearance: "Light" });
    assert.equal(terminal.options.fontSize, 11.2);
    assert.equal(terminal.options.theme.background, "#ffffff");
    assert.equal(terminal.resets, undefined);
    assert.deepEqual(terminal.writes, []);
});

test("invalid preference payload is refused, and system reduced motion is respected", () => {
    const { terminal, action, media } = harness([], { "(prefers-reduced-motion: reduce)": true });
    assert.equal(terminal.options.cursorBlink, false);
    action(token, "preferences", { fontSize: 100, reducedMotion: false, appearance: "System" });
    assert.equal(terminal.options.fontSize, 28);
    assert.equal(terminal.options.cursorBlink, false);
    for (const payload of [null, "Dark", {}, { fontSize: NaN, reducedMotion: false, appearance: "Dark" },
        { fontSize: 12, reducedMotion: "false", appearance: "Dark" },
        { fontSize: 12, reducedMotion: false, appearance: "untrusted" }])
        action(token, "preferences", payload);
    assert.equal(terminal.options.fontSize, 28);
    const reduced = media.get("(prefers-reduced-motion: reduce)");
    reduced.matches = false;
    reduced.change();
    assert.equal(terminal.options.cursorBlink, true);
    const dark = media.get("(prefers-color-scheme: dark)");
    dark.matches = true;
    dark.change();
    assert.equal(terminal.options.theme.background, "#171717");
});

test("forced colors use the system foreground and background", () => {
    const { terminal } = harness([], { "(forced-colors: active)": true });
    assert.equal(terminal.options.theme.foreground, "rgb(255, 255, 255)");
    assert.equal(terminal.options.theme.background, "rgb(0, 0, 0)");
});

test("bundled xterm renderer preserves input, escapes focus and exposes readable output", async (t) => {
    // Public CI can require this check with SUPRACHAT_REQUIRE_TERMINAL_BROWSER=yes
    // and point SUPRACHAT_PLAYWRIGHT_PACKAGE at its installed Playwright package.
    // A missing local browser is explicitly SKIP; no binary is downloaded here.
    const required = process.env.SUPRACHAT_REQUIRE_TERMINAL_BROWSER === "yes";
    const require = createRequire(import.meta.url);
    const packageName = process.env.SUPRACHAT_PLAYWRIGHT_PACKAGE ??
        (process.env.CODEX_PRIMARY_RUNTIME_NODE_MODULES
            ? path.join(process.env.CODEX_PRIMARY_RUNTIME_NODE_MODULES, "playwright") : "playwright");
    let chromium;
    try {
        ({ chromium } = require(packageName));
    } catch (error) {
        if (required) throw error;
        t.skip("Playwright package unavailable; renderer/native accessibility not qualified.");
        return;
    }
    let browser;
    try {
        browser = await chromium.launch({
            headless: true,
            ...(process.env.SUPRACHAT_CHROMIUM_EXECUTABLE
                ? { executablePath: process.env.SUPRACHAT_CHROMIUM_EXECUTABLE } : {})
        });
    } catch (error) {
        if (required || !String(error).includes("Executable doesn't exist")) throw error;
        t.skip("Chromium executable unavailable; renderer/native accessibility not qualified.");
        return;
    }
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "suprachat-terminal-check-"));
    const screenshotDirectory = process.env.SUPRACHAT_TERMINAL_SCREENSHOT_DIR;
    let page;
    const errors = [];
    t.after(async () => {
        try {
            // Keep evidence from the actual failing state, including when an
            // earlier assertion prevents the normal light-theme screenshot.
            if (screenshotDirectory) {
                fs.mkdirSync(screenshotDirectory, { recursive: true });
                const captureFailures = [];
                if (page && !page.isClosed()) {
                    try {
                        await page.screenshot({
                            path: path.join(screenshotDirectory, "terminal-final.png"), timeout: 2000
                        });
                    } catch (error) {
                        captureFailures.push(`Screenshot: ${error.message}`);
                    }
                    try {
                        fs.writeFileSync(path.join(screenshotDirectory, "terminal-final.aria.yml"),
                            await page.locator("#terminal").ariaSnapshot({ timeout: 2000 }));
                    } catch (error) {
                        captureFailures.push(`Accessibility snapshot: ${error.message}`);
                    }
                } else {
                    captureFailures.push("Terminal page was unavailable for capture.");
                }
                fs.writeFileSync(path.join(screenshotDirectory, "terminal-final-diagnostics.json"),
                    JSON.stringify({ pageErrors: errors, captureFailures }, null, 2));
            }
        } catch (error) {
            // A diagnostics failure must not replace the original test failure.
            t.diagnostic(`Terminal diagnostics could not be saved: ${error.message}`);
        } finally {
            try {
                await browser.close();
            } finally {
                fs.rmSync(directory, { recursive: true, force: true });
            }
        }
    });
    const assets = fileURLToPath(new URL("../SupraChat/TerminalAssets/", import.meta.url));
    let bundled = html;
    for (const [file, marker] of [["xterm.css", "/* XTERM_CSS */"], ["xterm.js", "/* XTERM_JS */"],
        ["addon-fit.js", "/* FIT_JS */"]])
        bundled = bundled.replace(marker, () => fs.readFileSync(path.join(assets, file), "utf8"));
    bundled = bundled.replaceAll(token, request);
    const documentPath = path.join(directory, "terminal.html");
    fs.writeFileSync(documentPath, bundled);
    page = await browser.newPage({ viewport: { width: 900, height: 480 }, reducedMotion: "reduce" });
    page.setDefaultTimeout(10000);
    page.on("pageerror", error => errors.push(error.message));
    await page.addInitScript(() => {
        window.receipts = [];
        window.invokeCSharpAction = body => window.receipts.push(JSON.parse(body));
    });
    await page.goto(pathToFileURL(documentPath).href);
    await page.waitForFunction(() => window.receipts.some(x => x.kind === "ready"));
    await page.evaluate(value => window.terminalAction(value, "focus"), request);
    await page.keyboard.press("F6");
    await page.keyboard.press("Shift+F6");
    await page.keyboard.type("SYNTHETIC_INPUT");
    const focused = await page.evaluate(() => ({
        requests: window.receipts.filter(x => x.kind === "focus-region").map(x => x.direction),
        input: window.receipts.filter(x => x.kind === "input").map(x => x.text).join("")
    }));
    assert.deepEqual(focused.requests, ["next", "previous"]);
    assert.equal(focused.input, "SYNTHETIC_INPUT");
    await page.evaluate(value => window.terminalAction(value, "write",
        "\u001b[31mSYNTHETIC_OUTPUT\u001b[0m\r\nภาษาไทย 😀\r\n"), request);
    await page.waitForFunction(value => {
        window.terminalAction(value, "snapshot", value);
        return window.receipts.some(x => x.kind === "snapshot" && x.text.includes("SYNTHETIC_OUTPUT"));
    }, request);
    const snapshot = await page.evaluate(() => window.receipts.filter(x => x.kind === "snapshot").at(-1));
    assert.ok(snapshot.text.includes("ภาษาไทย"));
    assert.ok(snapshot.text.includes("😀"));
    assert.equal(snapshot.text.includes("\u001b"), false);
    assert.ok(Buffer.byteLength(snapshot.text, "utf8") <= 16384);
    const textarea = page.locator("textarea");
    assert.match(await textarea.getAttribute("aria-label"), /F6/);
    assert.equal(await textarea.getAttribute("aria-describedby"), "terminal-help");
    // xterm debounces its semantic accessibility rows separately from parsing
    // the buffer. Wait for that real output with the existing 10-second bound,
    // then independently inspect the accessibility snapshot.
    await page.getByRole("listitem").filter({ hasText: "SYNTHETIC_OUTPUT" }).waitFor({ state: "visible" });
    assert.match(await page.locator("#terminal").ariaSnapshot(), /SYNTHETIC_OUTPUT/);
    const initialColumns = await page.evaluate(() => window.receipts.find(x => x.kind === "ready").cols);
    await page.evaluate(value => window.terminalAction(value, "preferences",
        { fontSize: 28, reducedMotion: true, appearance: "Light" }), request);
    await page.waitForFunction(columns =>
        window.receipts.filter(x => x.kind === "resize").at(-1)?.cols < columns, initialColumns);
    assert.equal(await page.evaluate(() => getComputedStyle(document.body).backgroundColor), "rgb(255, 255, 255)");
    assert.equal(await page.evaluate(() => document.activeElement === document.querySelector("textarea")), true);
    assert.equal(await page.evaluate(() => window.receipts.filter(x => x.kind === "ready").length), 1);
    if (screenshotDirectory) {
        fs.mkdirSync(screenshotDirectory, { recursive: true });
        await page.screenshot({ path: path.join(screenshotDirectory, "terminal-light-200.png") });
    }
    await page.emulateMedia({ forcedColors: "active" });
    await page.waitForFunction(() => getComputedStyle(document.body).backgroundColor ===
        getComputedStyle(document.getElementById("system-colors")).backgroundColor);
    const semanticOutput = page.getByRole("listitem").filter({ hasText: "SYNTHETIC_OUTPUT" });
    const overlayColor = await semanticOutput.evaluate(element => getComputedStyle(element).color);
    assert.equal(overlayColor, "rgba(0, 0, 0, 0)",
        "Forced colors must not paint xterm's nonvisual semantic output over the terminal.");
    assert.match(await page.locator("#terminal").ariaSnapshot(), /SYNTHETIC_OUTPUT/);
    assert.deepEqual(errors, []);
});
