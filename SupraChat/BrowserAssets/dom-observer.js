/* SupraChat portable DOM observation. No network, storage, cookie, clipboard or submit APIs. */
(() => {
    "use strict";
    const configuration = /*SUPRACHAT_DOM_CONFIGURATION*/null;
    const schema = "suprachat-dom-snapshot/v1";
    const slot = "__supraChatDomObservationV1";
    const limits = Object.freeze({ nodes: 1024, scanned: 5000, depth: 48, roots: 64,
        frames: 16, messages: 64, text: 32768, payload: 262144, prompt: 32768 });
    const limitations = Object.freeze([
        "DOM_SEMANTICS_NOT_PLATFORM_ACCESSIBILITY_TREE",
        "OPEN_SHADOW_ROOTS_ONLY_CLOSED_ROOTS_UNOBSERVABLE",
        "CROSS_ORIGIN_FRAMES_NOT_READ",
        "CANVAS_PIXELS_AND_PSEUDO_ELEMENTS_NOT_CAPTURED",
        "VIRTUALIZED_OR_UNLOADED_CONTENT_NOT_CAPTURED",
        "BOUNDED_SNAPSHOT_NOT_FULL_DOCUMENT",
        "STREAMING_HINTS_ARE_PAGE_DECLARATIONS_NOT_SERVER_STATE",
        "LOCAL_READBACK_NOT_PROVIDER_COMPLETION"
    ]);
    const failure = status => ({ schema, status, submissionRequested: false });
    if (!configuration || !/^[a-f0-9]{32}$/.test(configuration.documentToken) ||
        configuration.origin !== location.origin || window !== window.top)
        return JSON.stringify(failure("REFUSED_DOCUMENT_SCOPE"));
    const previous = window[slot];
    if (previous && typeof previous.stop === "function") previous.stop(previous.documentToken);
    const documentToken = configuration.documentToken;
    const origin = configuration.origin;
    const roots = new Map();
    let stopped = false, revision = 0, mutationVersion = 0, routeVersion = 1;
    let route = location.href, lastSnapshot = null, observedComposers = [];
    const encoder = new TextEncoder();
    const bytes = value => encoder.encode(value).length;
    function wellFormed(value) {
        for (let index = 0; index < value.length; index++) {
            const point = value.charCodeAt(index);
            if (point >= 0xd800 && point <= 0xdbff) {
                const next = value.charCodeAt(++index);
                if (!(next >= 0xdc00 && next <= 0xdfff)) return false;
            } else if (point >= 0xdc00 && point <= 0xdfff) return false;
        }
        return true;
    }
    const bump = () => { mutationVersion = Math.min(Number.MAX_SAFE_INTEGER, mutationVersion + 1); };
    const excluded = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "META", "LINK", "HEAD"]);
    const knownRoles = new Set(["button", "link", "textbox", "checkbox", "radio", "combobox", "listbox",
        "option", "heading", "main", "navigation", "region", "dialog", "alert", "status", "log",
        "list", "listitem", "tab", "tabpanel", "tablist", "menu", "menuitem", "progressbar", "img", "form"]);
    function tokenMatches(token) { return token === documentToken && !stopped && location.origin === origin; }
    function flushMutations() {
        for (const { observer } of roots.values()) if (observer.takeRecords().length) bump();
    }
    function watch(root, visited, truncation) {
        visited.add(root);
        if (roots.has(root)) return;
        if (roots.size >= limits.roots) { truncation.rootLimit = true; return; }
        const observer = new MutationObserver(bump);
        observer.observe(root, { subtree: true, childList: true, characterData: true, attributes: true,
            attributeFilter: ["role", "aria-label", "aria-labelledby", "aria-hidden", "aria-busy", "aria-disabled",
                "disabled", "readonly", "inert", "hidden", "class", "data-testid", "data-message-author-role", "data-is-streaming",
                "contenteditable", "type", "value"] });
        root.addEventListener("input", bump, true);
        roots.set(root, { observer });
    }
    function unwatch(root, entry) {
        entry.observer.disconnect();
        root.removeEventListener("input", bump, true);
        roots.delete(root);
    }
    function roleOf(element) {
        const explicit = element.getAttribute("role");
        if (knownRoles.has(explicit)) return explicit;
        const tag = element.tagName;
        if (tag === "BUTTON") return "button";
        if (tag === "A" && element.hasAttribute("href")) return "link";
        if (tag === "TEXTAREA" || element.isContentEditable) return "textbox";
        if (tag === "INPUT") return ({ checkbox: "checkbox", radio: "radio", button: "button", submit: "button" })[element.type] || "textbox";
        if (/^H[1-6]$/.test(tag)) return "heading";
        return ({ MAIN: "main", NAV: "navigation", DIALOG: "dialog", UL: "list", OL: "list", LI: "listitem",
            SELECT: "combobox", OPTION: "option", IMG: "img", FORM: "form" })[tag] || "";
    }
    function sensitive(element) {
        return element.tagName === "INPUT" && ["password", "hidden", "file"].includes(element.type);
    }
    function visible(element) {
        if (element.hidden || element.getAttribute("aria-hidden") === "true") return false;
        const style = element.ownerDocument.defaultView.getComputedStyle(element);
        return style.display !== "none" && style.visibility !== "hidden" && element.getClientRects().length > 0;
    }
    function disabled(element) {
        if (element.disabled || element.readOnly || element.matches(":disabled") ||
            element.getAttribute("aria-disabled") === "true") return true;
        // Inert ancestry can cross an open shadow boundary through its host.
        for (let current = element; current; current = current.parentElement || current.getRootNode()?.host)
            if (current.hasAttribute("inert")) return true;
        return false;
    }
    function composer(element, context) {
        return context === "top" && (element.id === "prompt-textarea" || element.getAttribute("data-testid") === "prompt-textarea") &&
            !sensitive(element) && (element.tagName === "TEXTAREA" || element.isContentEditable) && visible(element);
    }
    function composerValue(element) {
        return element.tagName === "TEXTAREA" ? element.value : element.textContent || "";
    }
    function currentComposerScope() {
        // attachShadow() on an existing host need not generate a document mutation.
        // Recheck the actionable scope synchronously, including newly opened roots.
        const matches = [], pending = document.documentElement ? [[document.documentElement, 0]] : [];
        let examined = 0, shadowRoots = 0, incomplete = false;
        function queue(children, depth) {
            for (let index = children.length - 1; index >= 0; index--) {
                if (pending.length + examined >= limits.scanned) { incomplete = true; return; }
                pending.push([children[index], depth]);
            }
        }
        while (pending.length) {
            const [element, depth] = pending.pop();
            if (++examined > limits.scanned || depth > limits.depth) { incomplete = true; break; }
            if (excluded.has(element.tagName) || sensitive(element)) continue;
            if (composer(element, "top")) matches.push(element);
            if (element.shadowRoot) {
                if (++shadowRoots >= limits.roots) { incomplete = true; break; }
                queue(element.shadowRoot.children, depth + 1);
            }
            // Frames are not composer targets. Their observed contents are diagnostic only.
            queue(element.children, depth + 1);
            if (incomplete) break;
        }
        return { matches, incomplete };
    }
    function snapshot(token, includeText = false) {
        if (!tokenMatches(token)) return failure(stopped ? "DISCONNECTED" : "REFUSED_DOCUMENT_SCOPE");
        flushMutations();
        if (location.href !== route) { route = location.href; routeVersion++; bump(); }
        const truncation = { nodeLimit: false, scanLimit: false, depthLimit: false, rootLimit: false,
            frameLimit: false, messageLimit: false, textLimit: false, payloadLimit: false };
        const nodes = [], messages = [], visited = new Set(), composers = [];
        let textRemaining = limits.text, scannedElements = 0, frameCount = 0, accessibleFrameCount = 0;
        let inaccessibleFrameCount = 0, openShadowRootCount = 0, streamingObserved = false, declaredIdle = false;
        function boundedText(value, maximum) {
            if (!includeText) return "";
            let result = String(value || "").slice(0, Math.min(maximum, textRemaining));
            if (result.length && /[\uD800-\uDBFF]$/.test(result)) result = result.slice(0, -1);
            if (result.length < String(value || "").length) truncation.textLimit = true;
            textRemaining -= result.length;
            return result;
        }
        function textOf(element, maximum, directOnly = false, preserveWhitespace = false) {
            if (!includeText || sensitive(element)) return "";
            let output = "", examined = 0, previousBlock = null;
            const walker = element.ownerDocument.createTreeWalker(element, preserveWhitespace ? 5 : 4);
            for (let node = walker.nextNode(); node && examined < 128 && output.length < maximum; node = walker.nextNode()) {
                examined++;
                if (directOnly && node.parentNode !== element) continue;
                const parent = node.nodeType === 1 ? node : node.parentElement;
                if (parent?.closest("script,style,noscript,template,[hidden],[aria-hidden='true']")) continue;
                if (node.nodeType === 1) {
                    if (node.tagName === "BR") output += "\n";
                    continue;
                }
                if (preserveWhitespace) {
                    const block = parent?.closest("p,pre,div,li,blockquote,h1,h2,h3,h4,h5,h6,article,section,td,th");
                    if (output && previousBlock && block !== previousBlock && !output.endsWith("\n")) output += "\n";
                    previousBlock = block;
                }
                output += (node.nodeValue || "").slice(0, maximum - output.length);
            }
            if (examined === 128 || output.length === maximum) truncation.textLimit = true;
            return boundedText(preserveWhitespace ? output : output.replace(/\s+/g, " ").trim(), maximum);
        }
        function nameOf(element) {
            if (!includeText) return "";
            const aria = element.getAttribute("aria-label");
            if (aria) return boundedText(aria, 160);
            const ids = (element.getAttribute("aria-labelledby") || "").split(/\s+/).filter(Boolean).slice(0, 4);
            if (ids.length) return boundedText(ids.map(id => {
                const label = element.getRootNode().getElementById?.(id);
                return label ? textOf(label, 80) : "";
            }).join(" "), 160);
            return ["button", "link", "heading", "option", "tab", "menuitem"].includes(roleOf(element)) ? textOf(element, 160) : "";
        }
        function visit(element, key, parent, depth, context) {
            if (scannedElements >= limits.scanned) { truncation.scanLimit = true; return; }
            scannedElements++;
            if (depth > limits.depth) { truncation.depthLimit = true; return; }
            if (excluded.has(element.tagName) || sensitive(element)) return;
            const isComposer = composer(element, context);
            if (isComposer) composers.push({ element, key });
            const messageRole = element.getAttribute("data-message-author-role");
            if (["user", "assistant", "tool", "system"].includes(messageRole)) {
                if (messages.length < limits.messages) messages.push({ key, role: messageRole, text: textOf(element, 4096, false, true) });
                else truncation.messageLimit = true;
            }
            if (element.getAttribute("data-is-streaming") === "true" ||
                (element.getAttribute("data-testid") === "stop-button" && visible(element))) streamingObserved = true;
            if (element.getAttribute("data-is-streaming") === "false") declaredIdle = true;
            if (nodes.length < limits.nodes) nodes.push({ key, parent, tag: element.tagName.toLowerCase().slice(0, 40),
                role: roleOf(element), context, depth, editable: element.isContentEditable || element.tagName === "TEXTAREA",
                disabled: disabled(element), hidden: !visible(element), name: nameOf(element),
                text: isComposer ? "" : textOf(element, 128, true) });
            else truncation.nodeLimit = true;
            if (element.shadowRoot) {
                openShadowRootCount++;
                watch(element.shadowRoot, visited, truncation);
                let index = 0;
                for (const child of element.shadowRoot.children) {
                    if (scannedElements >= limits.scanned) { truncation.scanLimit = true; break; }
                    visit(child, key + "/s" + index++, key, depth + 1, context);
                }
            }
            if (element.tagName === "IFRAME" || element.tagName === "FRAME") {
                frameCount++;
                if (frameCount > limits.frames) truncation.frameLimit = true;
                else {
                    try {
                        const frameDocument = element.contentDocument;
                        if (frameDocument?.documentElement && (element.contentWindow.location.origin === origin ||
                            ["about:blank", "about:srcdoc"].includes(frameDocument.URL))) {
                            accessibleFrameCount++;
                            watch(frameDocument, visited, truncation);
                            visit(frameDocument.documentElement, key + "/f", key, depth + 1, "frame");
                        } else inaccessibleFrameCount++;
                    } catch { inaccessibleFrameCount++; }
                }
            }
            let index = 0;
            for (const child of element.children) {
                if (scannedElements >= limits.scanned) { truncation.scanLimit = true; break; }
                visit(child, key + "/" + index++, key, depth + 1, context);
            }
        }
        watch(document, visited, truncation);
        if (document.documentElement) visit(document.documentElement, "d", "", 0, "top");
        for (const [root, entry] of roots) if (!visited.has(root)) unwatch(root, entry);
        const selected = composers.length === 1 ? composers[0] : null;
        const result = { schema, status: "OBSERVED", documentToken, origin, routeVersion, revision: ++revision,
            mutationVersion, textIncluded: includeText === true, nodes, messages, composerCount: composers.length,
            composer: selected ? { key: selected.key, tag: selected.element.tagName.toLowerCase(),
                disabled: disabled(selected.element), value: includeText ? boundedText(composerValue(selected.element), limits.prompt) : null } : null,
            streamingState: streamingObserved ? "STREAMING_HINT_OBSERVED" : declaredIdle ? "IDLE_HINT_OBSERVED" : "UNKNOWN",
            scannedElements, observedRootCount: roots.size, frameCount, accessibleFrameCount, inaccessibleFrameCount,
            openShadowRootCount, truncation, limitations: [...limitations] };
        // Enforce the actual UTF-8 wire size as well as traversal/text budgets.
        let wireSize = bytes(JSON.stringify(result));
        while (wireSize > limits.payload && (nodes.length || messages.length)) {
            truncation.payloadLimit = true;
            if (nodes.length) nodes.splice(Math.max(0, nodes.length - Math.max(1, Math.ceil(nodes.length * (1 - limits.payload / wireSize)))));
            else messages.pop();
            wireSize = bytes(JSON.stringify(result));
        }
        observedComposers = composers;
        lastSnapshot = result;
        return result;
    }
    function stagePrompt(token, expectedRevision, text, expectedValue = "") {
        const refuse = status => ({ schema: "suprachat-dom-stage/v1", status, staged: false,
            submissionRequested: false, documentToken, revision });
        if (!tokenMatches(token)) return refuse("REFUSED_DOCUMENT_SCOPE");
        if (location.href !== route) return refuse("REFUSED_NAVIGATION_CHANGED");
        flushMutations();
        if (!lastSnapshot || expectedRevision !== revision || lastSnapshot.mutationVersion !== mutationVersion)
            return refuse("REFUSED_STALE_REVISION");
        if (lastSnapshot.truncation.scanLimit || lastSnapshot.truncation.depthLimit || lastSnapshot.truncation.rootLimit)
            return refuse("REFUSED_OBSERVATION_INCOMPLETE");
        if (typeof text !== "string" || typeof expectedValue !== "string" || !wellFormed(text) || !wellFormed(expectedValue) ||
            bytes(text) > limits.prompt || bytes(expectedValue) > limits.prompt) return refuse("REFUSED_TEXT_BOUNDARY");
        if (observedComposers.length !== 1) return refuse("REFUSED_COMPOSER_AMBIGUOUS_OR_MISSING");
        const element = observedComposers[0].element;
        let scope = currentComposerScope();
        if (scope.incomplete) return refuse("REFUSED_OBSERVATION_INCOMPLETE");
        if (scope.matches.length !== 1 || scope.matches[0] !== element) return refuse("REFUSED_COMPOSER_AMBIGUOUS_OR_MISSING");
        if (!element.isConnected || !composer(element, "top") || disabled(element)) return refuse("REFUSED_COMPOSER_UNAVAILABLE");
        if (composerValue(element) !== expectedValue) return refuse("REFUSED_DRAFT_CHANGED");
        const win = element.ownerDocument.defaultView;
        const before = new win.InputEvent("beforeinput", { bubbles: true, composed: true, cancelable: true,
            inputType: "insertText", data: text });
        if (!element.dispatchEvent(before)) return refuse("REFUSED_INPUT_CANCELLED");
        // A page handler may change the draft or navigate during beforeinput.
        if (!tokenMatches(token) || location.href !== route) return refuse("REFUSED_NAVIGATION_CHANGED");
        if (composerValue(element) !== expectedValue) return refuse("REFUSED_DRAFT_CHANGED");
        flushMutations();
        if (lastSnapshot.mutationVersion !== mutationVersion) return refuse("REFUSED_STALE_REVISION");
        scope = currentComposerScope();
        if (scope.incomplete) return refuse("REFUSED_OBSERVATION_INCOMPLETE");
        if (scope.matches.length !== 1 || scope.matches[0] !== element) return refuse("REFUSED_COMPOSER_AMBIGUOUS_OR_MISSING");
        if (!element.isConnected || !composer(element, "top") || disabled(element)) return refuse("REFUSED_COMPOSER_UNAVAILABLE");
        if (element.tagName === "TEXTAREA") {
            const setter = Object.getOwnPropertyDescriptor(win.HTMLTextAreaElement.prototype, "value")?.set;
            if (!setter) return refuse("REFUSED_COMPOSER_UNAVAILABLE");
            setter.call(element, text);
        } else element.textContent = text;
        element.dispatchEvent(new win.InputEvent("input", { bubbles: true, composed: true, inputType: "insertText", data: text }));
        bump();
        // Input handlers may replace the editor or change the route. Reading a
        // detached, obsolete element is not readback from the current composer.
        scope = tokenMatches(token) && location.href === route && element.isConnected
            ? currentComposerScope() : { matches: [], incomplete: true };
        const verified = !scope.incomplete && scope.matches.length === 1 && scope.matches[0] === element &&
            !disabled(element) && composerValue(element) === text;
        return { schema: "suprachat-dom-stage/v1", status: verified ? "STAGED_LOCAL_DRAFT" : "READBACK_MISMATCH",
            staged: verified, submissionRequested: false, documentToken, revision,
            verification: "IMMEDIATE_DOM_READBACK_ONLY", characterCount: text.length };
    }
    function disconnect() {
        stopped = true;
        lastSnapshot = null;
        observedComposers = [];
        for (const [root, entry] of roots) unwatch(root, entry);
        window.removeEventListener("pagehide", disconnect);
        return failure("DISCONNECTED");
    }
    function stop(token) {
        return token === documentToken ? disconnect() : failure("REFUSED_DOCUMENT_SCOPE");
    }
    const api = Object.freeze({ documentToken, snapshot, stagePrompt, stop });
    try { Object.defineProperty(window, slot, { value: api, configurable: true, writable: false }); }
    catch { return JSON.stringify(failure("REFUSED_OBSERVER_SLOT")); }
    window.addEventListener("pagehide", disconnect, { once: true });
    return JSON.stringify(snapshot(documentToken, false));
})();
