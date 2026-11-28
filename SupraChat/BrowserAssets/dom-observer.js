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
        "LAYOUT_IS_OWNER_VIEWPORT_CSS_PIXELS_NOT_SCREEN_COORDINATES",
        "VIEWPORT_INTERSECTION_DOES_NOT_PROVE_UNOCCLUDED_VISIBILITY",
        "OBJECT_IDENTITIES_EXPIRE_WITH_OBSERVER_DOCUMENT",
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
    const identities = new WeakMap();
    let nextIdentity = 0;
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
    function identity(element) {
        if (!identities.has(element)) identities.set(element, "n" + ++nextIdentity);
        return identities.get(element);
    }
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
                "contenteditable", "type", "value", "style", "id", "tabindex", "src", "srcdoc"] });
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
        return !hiddenByAncestry(element) && Array.from(element.getClientRects()).some(rect => rect.width > 0 && rect.height > 0);
    }
    function hiddenByAncestry(element) {
        if (!element.isConnected) return true;
        // Semantic hiding is inherited through composed ancestors, even though
        // aria-hidden and opacity do not remove the descendant's client rect.
        let ancestors = 0;
        for (let current = element; current; current = composedParent(current)) {
            if (++ancestors > limits.depth + 1) return true;
            if (current.hidden || current.getAttribute("aria-hidden") === "true") return true;
            const style = current.ownerDocument.defaultView.getComputedStyle(current);
            if (style.display === "none" || style.visibility === "hidden" || style.visibility === "collapse" ||
                style.contentVisibility === "hidden" || Number(style.opacity) === 0) return true;
        }
        return false;
    }
    function composedParent(element) {
        if (element.parentElement) return element.parentElement;
        const host = element.getRootNode()?.host;
        if (host) return host;
        try { return element.ownerDocument.defaultView.frameElement; } catch { return null; }
    }
    function layoutOf(element, hidden) {
        const rect = element.getBoundingClientRect(), view = element.ownerDocument.defaultView;
        const bound = 16777216;
        const number = value => Math.max(-bound, Math.min(bound, Math.round(Number.isFinite(value) ? value : 0)));
        return { x: number(rect.x), y: number(rect.y), width: Math.max(0, number(Math.ceil(rect.width))), height: Math.max(0, number(Math.ceil(rect.height))),
            inViewport: !hidden && rect.width > 0 && rect.height > 0 && rect.right > 0 && rect.bottom > 0 &&
                rect.left < view.innerWidth && rect.top < view.innerHeight,
            clamped: [rect.x, rect.y, rect.width, rect.height].some(value => !Number.isFinite(value) || Math.abs(value) > bound) };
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
        const nodes = [], messages = [], visited = new Set(), composers = [], frames = [], shadowRoots = [];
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
            if (!includeText || sensitive(element) || hiddenByAncestry(element)) return "";
            let output = "", examined = 0, previousBlock = null;
            const walker = element.ownerDocument.createTreeWalker(element, preserveWhitespace ? 5 : 4);
            for (let node = walker.nextNode(); node && examined < 128 && output.length < maximum; node = walker.nextNode()) {
                examined++;
                if (directOnly && node.parentNode !== element) continue;
                const parent = node.nodeType === 1 ? node : node.parentElement;
                if (parent?.closest("script,style,noscript,template") || parent && hiddenByAncestry(parent)) continue;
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
            if (!includeText || hiddenByAncestry(element)) return "";
            const aria = element.getAttribute("aria-label");
            if (aria) return boundedText(aria, 160);
            const ids = (element.getAttribute("aria-labelledby") || "").split(/\s+/).filter(Boolean).slice(0, 4);
            if (ids.length) return boundedText(ids.map(id => {
                const label = element.getRootNode().getElementById?.(id);
                return label ? textOf(label, 80) : "";
            }).join(" "), 160);
            return ["button", "link", "heading", "option", "tab", "menuitem"].includes(roleOf(element)) ? textOf(element, 160) : "";
        }
        function visit(element, key, parent, depth, context, parentIdentity = "") {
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
            const objectIdentity = identity(element);
            const hidden = !visible(element);
            if (nodes.length < limits.nodes) nodes.push({ key, parent, identity: objectIdentity, parentIdentity,
                layout: layoutOf(element, hidden), tag: element.tagName.toLowerCase().slice(0, 40),
                role: roleOf(element), context, depth, editable: element.isContentEditable || element.tagName === "TEXTAREA",
                disabled: disabled(element), hidden, name: nameOf(element),
                text: isComposer ? "" : textOf(element, 128, true) });
            else truncation.nodeLimit = true;
            if (element.shadowRoot) {
                openShadowRootCount++;
                watch(element.shadowRoot, visited, truncation);
                if (shadowRoots.length < limits.roots) shadowRoots.push({ hostIdentity: objectIdentity,
                    observed: roots.has(element.shadowRoot), mode: "OPEN" });
                let index = 0;
                for (const child of element.shadowRoot.children) {
                    if (scannedElements >= limits.scanned) { truncation.scanLimit = true; break; }
                    visit(child, key + "/s" + index++, key, depth + 1, context, objectIdentity);
                }
            }
            if (element.tagName === "IFRAME" || element.tagName === "FRAME") {
                frameCount++;
                if (frameCount > limits.frames) truncation.frameLimit = true;
                else {
                    const detail = { hostIdentity: objectIdentity, state: "INACCESSIBLE", documentIdentity: null, readyState: null };
                    frames.push(detail);
                    try {
                        const frameDocument = element.contentDocument;
                        if (frameDocument?.documentElement && (element.contentWindow.location.origin === origin ||
                            ["about:blank", "about:srcdoc"].includes(frameDocument.URL))) {
                            accessibleFrameCount++;
                            detail.state = "SAME_ORIGIN_OBSERVED";
                            detail.documentIdentity = identity(frameDocument);
                            detail.readyState = frameDocument.readyState;
                            watch(frameDocument, visited, truncation);
                            visit(frameDocument.documentElement, key + "/f", key, depth + 1, "frame", objectIdentity);
                        } else inaccessibleFrameCount++;
                    } catch { inaccessibleFrameCount++; }
                }
            }
            let index = 0;
            for (const child of element.children) {
                if (scannedElements >= limits.scanned) { truncation.scanLimit = true; break; }
                visit(child, key + "/" + index++, key, depth + 1, context, objectIdentity);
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
            openShadowRootCount, truncation, limitations: [...limitations], frames, shadowRoots,
            documentState: { readyState: document.readyState, visibilityState: document.visibilityState,
                hasFocus: document.hasFocus(), viewportWidth: Math.min(16777216, Math.max(0, Math.round(innerWidth))),
                viewportHeight: Math.min(16777216, Math.max(0, Math.round(innerHeight))),
                activeElementIdentity: document.activeElement && !sensitive(document.activeElement) && visible(document.activeElement)
                    ? identity(document.activeElement) : null } };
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
