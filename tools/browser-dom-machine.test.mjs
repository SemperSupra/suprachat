import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import http from "node:http";
import { spawn } from "node:child_process";

// Actual C# JSON-RPC host -> separate Playwright browser -> owned loopback DOM.
// No native WebView, user profile, extension, or authenticated provider claims.
const fixture = `<!doctype html><html><head><title>Machine DOM fixture</title></head><body>
<main><article data-message-author-role="assistant">SYNTHETIC_MACHINE_RESPONSE ภาษาไทย 😀</article>
<article data-message-author-role="tool" id="counts">{"clicks":0,"submits":0,"inputs":0}</article></main>
<form method="post" action="/submitted"><label for="prompt-textarea">Fixture prompt</label>
<textarea id="prompt-textarea"></textarea><button type="submit" id="send">Send fixture</button></form>
<button type="button" id="route">Change fixture route</button>
<input type="password" value="PASSWORD_MUST_NOT_APPEAR">
<script>
const counts={clicks:0,submits:0,inputs:0};
const render=()=>document.getElementById('counts').textContent=JSON.stringify(counts);
document.getElementById('send').addEventListener('click',()=>{counts.clicks++;render()});
document.querySelector('form').addEventListener('submit',event=>{event.preventDefault();counts.submits++;render()});
document.querySelector('textarea').addEventListener('input',()=>{counts.inputs++;render()});
document.getElementById('route').addEventListener('click',()=>history.pushState({},'', '/c/changed-by-fixture'));
</script></body></html>`;

function machineHost(dll, workingDirectory) {
    const child = spawn(process.env.SUPRACHAT_DOTNET || "dotnet", [dll, "stdio"], {
        cwd: workingDirectory, windowsHide: true, stdio: ["pipe", "pipe", "ignore"],
        env: { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: "1", AVALONIA_TELEMETRY_OPTOUT: "1",
            XDG_DATA_HOME: path.join(workingDirectory, "state") }
    });
    const pending = new Map();
    let sequence = 0, buffered = "", ended = false, fatal = null;
    const failPending = message => {
        fatal = new Error(message);
        for (const item of pending.values()) { clearTimeout(item.timer); item.reject(fatal); }
        pending.clear();
    };
    const exited = new Promise(resolve => {
        child.once("error", () => { ended = true; failPending("The machine fixture process could not start."); resolve({ code: null }); });
        child.once("exit", (code, signal) => {
            ended = true; failPending("The machine fixture process exited before replying."); resolve({ code, signal });
        });
    });
    child.stdin.on("error", () => failPending("The machine fixture input pipe closed."));
    child.stdout.setEncoding("utf8");
    child.stdout.on("data", chunk => {
        buffered += chunk;
        if (Buffer.byteLength(buffered, "utf8") > 2 * 1024 * 1024) {
            failPending("The machine fixture exceeded its output bound."); child.kill(); return;
        }
        let newline;
        while ((newline = buffered.indexOf("\n")) >= 0) {
            const line = buffered.slice(0, newline).trim(); buffered = buffered.slice(newline + 1);
            if (!line) continue;
            let reply;
            try { reply = JSON.parse(line); }
            catch { failPending("The machine fixture returned invalid JSON."); return; }
            const request = pending.get(reply.id);
            if (reply.jsonrpc !== "2.0" || !request) {
                failPending("The machine fixture returned an unexpected envelope."); return;
            }
            pending.delete(reply.id); clearTimeout(request.timer); request.resolve(reply);
        }
    });
    const rpc = (method, parameters) => {
        if (fatal || ended) return Promise.reject(fatal || new Error("The machine fixture is closed."));
        const id = `dom-fixture-${++sequence}`;
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => {
                pending.delete(id); reject(new Error(`Machine fixture response timed out: ${method}`));
            }, 35000);
            pending.set(id, { resolve, reject, timer });
            child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method,
                ...(parameters === undefined ? {} : { params: parameters }) }) + "\n");
        });
    };
    const close = async () => {
        if (!ended) child.stdin.end();
        let timer;
        let result = await Promise.race([exited, new Promise(resolve => { timer = setTimeout(() => resolve(null), 10000); })]);
        clearTimeout(timer);
        if (result === null) {
            child.kill("SIGKILL");
            await Promise.race([exited, new Promise(resolve => { timer = setTimeout(resolve, 5000); })]);
            clearTimeout(timer);
            throw new Error("Machine fixture graceful shutdown did not complete.");
        }
        assert.equal(result.code, 0, "The actual machine host must close successfully after EOF.");
    };
    return { rpc, close };
}

test("actual machine DOM host fences observation, staging and navigation in an isolated browser", { timeout: 180000 }, async t => {
    const configuredDll = process.env.SUPRACHAT_MACHINE_DLL;
    const required = process.env.SUPRACHAT_REQUIRE_DOM_BROWSER === "yes" || process.env.SUPRACHAT_REQUIRE_TERMINAL_BROWSER === "yes";
    if (!configuredDll || !fs.existsSync(configuredDll)) {
        if (required) throw new Error("SUPRACHAT_MACHINE_DLL must identify the built Automation DLL; machine browser integration is unqualified.");
        t.skip("Built machine DLL unavailable; machine browser integration is unqualified."); return;
    }
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "suprachat-dom-machine-"));
    let posted = 0;
    const server = http.createServer((request, response) => {
        if (request.method === "POST") posted++;
        response.setHeader("Content-Type", "text/html; charset=utf-8"); response.end(fixture);
    });
    let host;
    t.after(async () => {
        try { if (host) await host.close(); }
        finally {
            server.closeAllConnections();
            await new Promise(resolve => server.close(resolve));
            fs.rmSync(directory, { recursive: true, force: true });
        }
    });
    await new Promise((resolve, reject) => { server.once("error", reject); server.listen(0, "127.0.0.1", resolve); });
    const origin = `http://127.0.0.1:${server.address().port}`;
    host = machineHost(path.resolve(configuredDll), directory);
    let checks = 0;
    const value = async (method, parameters) => {
        const reply = await host.rpc(method, parameters);
        assert.ok(!reply.error && Object.hasOwn(reply, "result"), `${method} must return an actual result; runtime remains unqualified on failure.`);
        checks++; return reply.result;
    };
    const refused = async (method, parameters, expectedType) => {
        const reply = await host.rpc(method, parameters);
        assert.equal(reply.error?.data?.type, expectedType, `${method} must preserve the expected refusal.`);
        assert.equal(Object.hasOwn(reply, "result"), false); checks++;
    };
    const read = async includeText => {
        const result = await value("browser/dom/read", { include_text: includeText });
        assert.equal(result.scope, "separate-playwright-context");
        assert.equal(result.embedded_chatgpt_attachment, false);
        assert.equal(result.evidence, "PLAYWRIGHT_PAGE_DOM_READBACK");
        assert.equal(result.snapshot.status, "OBSERVED");
        assert.equal(result.snapshot.text_included, includeText);
        assert.equal(JSON.stringify(result).includes("PASSWORD_MUST_NOT_APPEAR"), false);
        return result.snapshot;
    };
    const stageParams = (snapshot, text) => ({ confirm: true, document_token: snapshot.document_token,
        revision: snapshot.revision, text });
    const assertCounters = (snapshot, inputs) => {
        const message = snapshot.messages.find(item => item.role === "tool");
        assert.ok(message, "The real fixture DOM must expose its local counters.");
        assert.deepEqual(JSON.parse(message.text), { clicks: 0, submits: 0, inputs });
        assert.equal(posted, 0); checks++;
    };

    const started = await value("browser/start");
    assert.equal(started.isolated, true); assert.equal(started.headless, true);
    await value("browser/navigate", { url: origin + "/first" });
    let current = await read(false);
    assert.ok(current.nodes.length > 0 && current.composer_count === 1);
    assert.match(current.document_token, /^[a-f0-9]{32}$/);
    assert.equal(current.composer.value, null);
    assert.equal(current.messages.every(message => message.text === ""), true);
    assert.equal(current.nodes.every(node => node.name === "" && node.text === ""), true);
    assert.equal(JSON.stringify(current).includes("SYNTHETIC_MACHINE_RESPONSE"), false);
    current = await read(true);
    assert.ok(current.messages.some(message => message.role === "assistant" && message.text.includes("ภาษาไทย 😀")));
    assertCounters(current, 0);

    const noConfirm = stageParams(current, "unconfirmed"); delete noConfirm.confirm;
    await refused("browser/dom/stage", noConfirm, "CONFIRMATION_REQUIRED");
    const wrongToken = (current.document_token[0] === "a" ? "b" : "a") + current.document_token.slice(1);
    await refused("browser/dom/stage", { ...stageParams(current, "wrong token"), document_token: wrongToken }, "DOM_OBSERVATION_STALE");
    await refused("browser/dom/stage", { ...stageParams(current, "wrong revision"), revision: current.revision + 1 }, "DOM_OBSERVATION_STALE");
    const previous = current;
    current = await read(true);
    await refused("browser/dom/stage", stageParams(previous, "old revision"), "DOM_OBSERVATION_STALE");
    assert.equal(current.composer.value, ""); assertCounters(current, 0);

    const literal = '</script><img src=x onerror="throw 1"> ภาษาไทย 😀\nsecond line';
    const staged = await value("browser/dom/stage", stageParams(current, literal));
    assert.equal(staged.scope, "separate-playwright-context");
    assert.equal(staged.embedded_chatgpt_attachment, false);
    assert.equal(staged.receipt.status, "STAGED_LOCAL_DRAFT");
    assert.equal(staged.receipt.staged, true); assert.equal(staged.receipt.submission_requested, false);
    assert.equal(staged.receipt.document_token, current.document_token);
    assert.equal(staged.receipt.revision, current.revision);
    assert.equal(staged.receipt.verification, "IMMEDIATE_DOM_READBACK_ONLY");
    current = await read(true);
    assert.equal(current.composer.value, literal); assertCounters(current, 1);
    const nonempty = await value("browser/dom/stage", stageParams(current, "must not replace draft"));
    assert.equal(nonempty.receipt.status, "REFUSED_DRAFT_CHANGED");
    assert.equal(nonempty.receipt.staged, false); assert.equal(nonempty.receipt.submission_requested, false);
    current = await read(true);
    assert.equal(current.composer.value, literal); assertCounters(current, 1);

    const oldDocument = current;
    await value("browser/navigate", { url: origin + "/second" });
    await refused("browser/dom/stage", stageParams(oldDocument, "previous document"), "DOM_OBSERVATION_STALE");
    current = await read(true);
    assert.notEqual(current.document_token, oldDocument.document_token);
    assert.equal(current.composer.value, ""); assertCounters(current, 0);
    await refused("browser/dom/stage", stageParams(oldDocument, "previous token"), "DOM_OBSERVATION_STALE");

    await value("browser/fill", { confirm: true, label: "Fixture prompt", value: "HUMAN_DRAFT_TO_KEEP" });
    const changed = await value("browser/dom/stage", stageParams(current, "must not overwrite user input"));
    assert.equal(changed.receipt.status, "REFUSED_STALE_REVISION");
    assert.equal(changed.receipt.staged, false);
    current = await read(true);
    assert.equal(current.composer.value, "HUMAN_DRAFT_TO_KEEP"); assertCounters(current, 1);

    const beforeRoute = current;
    await value("browser/click", { confirm: true, role: "button", name: "Change fixture route" });
    await refused("browser/dom/stage", stageParams(beforeRoute, "old SPA route"), "DOM_OBSERVATION_STALE");
    current = await read(true);
    assert.notEqual(current.document_token, beforeRoute.document_token);
    assert.equal(current.composer.value, "HUMAN_DRAFT_TO_KEEP"); assertCounters(current, 1);

    const stopped = await value("browser/stop"); assert.equal(stopped.stopped, true);
    await refused("browser/dom/read", {}, "BROWSER_NOT_STARTED");
    assert.equal(posted, 0);
    t.diagnostic(`Machine DOM fixture completed ${checks} protocol/readback checks; separate synthetic browser only, no submission.`);
});
