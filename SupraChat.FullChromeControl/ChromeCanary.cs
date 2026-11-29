using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenQA.Selenium;
#if SUPRACHAT_EDGE158_EXPERIMENT
using BrowserDriver = OpenQA.Selenium.Edge.EdgeDriver;
#else
using BrowserDriver = OpenQA.Selenium.Chrome.ChromeDriver;
#endif
using SupraChat.Core;
using SupraChat.WebViewIntegrationProbe;

namespace SupraChat.FullChromeControl;

/// <summary>A finite owned fixture, not a general browser-control API.</summary>
internal sealed class ChromeCanary(BrowserDriver browser, OwnedProcesses processes, LoopbackFixture fixture,
    ControlReceipt receipt, Action<string> phase, CancellationToken token)
{
    private string _extensionId = "";
#if SUPRACHAT_EDGE158_EXPERIMENT
    private const string ExtensionsRoot = "edge://extensions/";
    private const string ExtensionDetailsPrefix = "edge://extensions/?id=";
#else
    private const string ExtensionsRoot = "chrome://extensions/";
    private const string ExtensionDetailsPrefix = "chrome://extensions/?id=";
#endif
    private readonly string _tab = browser.CurrentWindowHandle;

    internal async Task RunAsync(string preparedDirectory)
    {
        phase("observe-developer-mode-control");
        Navigate(ExtensionsRoot);
        var developer = WaitControl(() => Unique(Shadow(Manager(), "extensions-toolbar"), "#devMode"));
        receipt.DeveloperModeControlObserved = true;
        SetSwitch(developer, true);
        Wait(() => Checked(Unique(Shadow(Manager(), "extensions-toolbar"), "#devMode")), "DEVELOPER_MODE_UNCONFIRMED");
        receipt.DeveloperModeEnabled = true;

        phase("load-unpacked-through-native-picker");
        var load = WaitControl(() => Unique(Shadow(Manager(), "extensions-toolbar"), "#loadUnpacked"));
        receipt.LoadUnpackedControlObserved = true;
        phase("click-load-unpacked-control");
        WaitForVisibleClick(load);
        using (var pickerLifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            // The native modal dialog may keep the WebDriver click pending.
            // Observe its owned HWND concurrently, never via desktop-wide input.
            var picker = Task.Run(() => NativeFolderPicker.SelectAsync(processes, preparedDirectory, receipt, pickerLifetime.Token));
            Exception? first = null;
            try
            {
                load.Click();
                phase("await-native-folder-selection");
                await picker;
            }
            catch (Exception error) { first = error; throw; }
            finally
            {
                pickerLifetime.Cancel();
                try { await picker; }
                catch (OperationCanceledException) when (pickerLifetime.IsCancellationRequested) { }
                catch (Exception error) when (first is not null)
                { receipt.NativePickerDiagnosticCode = error is ControlFailure failure ? failure.Code : "NATIVE_PICKER_OPERATION_FAILED"; }
            }
        }
        KeepFixtureTab();
        phase("observe-installed-extension");
        Wait(() =>
        {
            var cards = Shadow(Manager(), "extensions-item-list").FindElements(By.CssSelector("extensions-item"));
            if (cards.Count > 16) throw new ControlFailure("EXTENSION_INVENTORY_LIMIT");
            var matching = cards.Where(card =>
            {
                var content = card.GetShadowRoot();
                return Unique(content, "#name").Text.Trim() == "Violentmonkey" &&
                    Unique(content, "#version").Text.Trim() == WindowsBrowserExtensions.Version;
            }).ToArray();
            if (matching.Length > 1) throw new ControlFailure("EXTENSION_INVENTORY_AMBIGUOUS");
            if (matching.Length == 0) return false;
            var id = matching[0].GetDomAttribute("id");
            if (id is null || !Regex.IsMatch(id, "\\A[a-p]{32}\\z")) throw new ControlFailure("EXTENSION_ID_UNAVAILABLE");
            if (!Unique(matching[0].GetShadowRoot(), "#extension-id").Text.Contains(id, StringComparison.Ordinal))
                throw new ControlFailure("EXTENSION_ID_DISAGREES");
            _extensionId = id;
            return true;
        }, "PINNED_EXTENSION_NOT_OBSERVED");
        receipt.ExtensionInventoryVerified = true;

        phase("observe-api-before-permission");
        Dashboard();
        receipt.ApiBeforePermission = ObserveApi();
        phase("enable-user-scripts-through-control");
        Details();
        var permission = PermissionSwitch();
        receipt.AllowUserScriptsControlObserved = true;
        receipt.AllowUserScriptsInitiallyEnabled = Checked(permission);
        SetSwitch(permission, true);
        Wait(() => Checked(PermissionSwitch()), "USER_SCRIPTS_TOGGLE_UNCONFIRMED");
        // A new management document reads the setting back. Do not treat an
        // optimistic toggle repaint as proof the permission operation settled.
        Details();
        Wait(() => Checked(PermissionSwitch()), "USER_SCRIPTS_SETTING_READBACK_FAILED");
        receipt.AllowUserScriptsEnabled = true;
        phase("reload-owned-extension-through-control");
        var reload = WaitControl(() => Unique(Shadow(Manager(), "extensions-detail-view"), "#dev-reload-button"));
        receipt.ExtensionReloadControlObserved = true;
        WaitForVisibleClick(reload);
        if (ReloadSuccessToastVisible()) throw new ControlFailure("RELOAD_SUCCESS_BASELINE_NOT_CLEAR");
        receipt.ReloadSuccessToastInitiallyAbsent = true;
        reload.Click();
        Wait(ReloadSuccessToastVisible, "RELOAD_SUCCESS_TOAST_NOT_OBSERVED");
        receipt.ReloadSuccessToastObserved = true;
        try { Dashboard(); }
        finally { CaptureAfterReloadDiagnostics(); }
        receipt.ExtensionContextReloaded = true;
        if (!receipt.ApiAfterPermission.MethodSucceeded) throw new ControlFailure("PUBLIC_USER_SCRIPTS_API_UNAVAILABLE");

        phase("save-canary-through-upstream-editor");
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().Single(value => value.EndsWith("suprachat-vm-canary.user.js", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        var canary = (await reader.ReadToEndAsync(token)).Replace("\r\n", "\n", StringComparison.Ordinal);
        Js("location.hash='#scripts/_new'; return true;");
        Wait(() => Bool("return document.querySelectorAll('.edit .CodeMirror').length===1 && !!document.querySelector('.edit .CodeMirror').CodeMirror;"), "UPSTREAM_EDITOR_UNAVAILABLE");
        if (!Bool("const cm=document.querySelector('.edit .CodeMirror').CodeMirror; cm.replaceRange(arguments[0],{line:0,ch:0},{line:1e99,ch:0},'paste'); return cm.getValue()===arguments[0];", canary))
            throw new ControlFailure("UPSTREAM_EDITOR_TEXT_UNCONFIRMED");
        const string saves = "[...document.querySelectorAll('.edit-header button')].filter(b=>b.textContent.trim()===chrome.i18n.getMessage('buttonSave'))";
        Wait(() => Bool("const b=" + saves + "; return b.length===1&&!b[0].disabled;"), "UPSTREAM_SAVE_CONTROL_UNAVAILABLE");
        var save = Js("return (" + saves + ")[0];") as IWebElement ?? throw new ControlFailure("UPSTREAM_SAVE_CONTROL_UNAVAILABLE");
        ClickVisible(save);
        Wait(() => Bool("const b=" + saves + "; return /^#scripts\\/[1-9][0-9]*$/.test(location.hash)&&b.length===1&&b[0].disabled&&!document.querySelector('.edit .fatal')&&document.querySelector('.edit .CodeMirror').CodeMirror.getValue()===arguments[0];", canary), "UPSTREAM_SAVE_UNCONFIRMED");
        var hash = Js("return location.hash;") as string ?? "";
        var scriptId = Regex.Match(hash, "[1-9][0-9]*$").Value;
        if (scriptId.Length is < 1 or > 16) throw new ControlFailure("SAVED_SCRIPT_ID_UNAVAILABLE");
        receipt.CanaryCreatedThroughUpstreamUi = true;

        phase("observe-first-gm-canary");
        Navigate(fixture.Uri("/suprachat-vm-fixture/first").AbsoluteUri);
        receipt.FirstNavigationObserved = true;
        try { Canary(1); }
        finally
        {
            try
            {
                receipt.FirstMarkerPresent = Bool("return document.documentElement.hasAttribute('data-suprachat-vm-canary');");
                receipt.FirstMarkerSampled = true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { receipt.FirstMarkerDiagnosticCode = "MARKER_DIAGNOSTIC_UNAVAILABLE"; }
        }
        receipt.GmStorageReadback = true;
        phase("observe-gm-persistence");
        Navigate(fixture.Uri("/suprachat-vm-fixture/second").AbsoluteUri);
        Canary(2);
        receipt.GmPersistenceObserved = true;
        phase("observe-nonmatching-route");
        Navigate(fixture.Uri("/unmatched").AbsoluteUri);
        RequireAbsent();
        receipt.NonmatchingRouteExcluded = true;

        phase("disable-owned-canary");
        Dashboard();
        ScriptRow(scriptId, "scripts", false);
        ClickOwnedRow(scriptId, "scripts", "space");
        ScriptRow(scriptId, "scripts", true);
        Navigate(fixture.Uri("/suprachat-vm-fixture/disabled").AbsoluteUri);
        RequireAbsent();
        receipt.DisabledScriptExcluded = true;
        phase("reenable-owned-canary");
        Dashboard();
        ScriptRow(scriptId, "scripts", true);
        ClickOwnedRow(scriptId, "scripts", "space");
        ScriptRow(scriptId, "scripts", false);
        Navigate(fixture.Uri("/suprachat-vm-fixture/reenabled").AbsoluteUri);
        Canary(3);
        receipt.ReenabledScriptObserved = true;

        phase("delete-owned-canary");
        Dashboard();
        ScriptRow(scriptId, "scripts", false);
        ClickOwnedRow(scriptId, "scripts", "x");
        Js("location.hash='#recycleBin'; return true;");
        Wait(() => Bool("const rows=" + Rows(scriptId, "recycleBin") + "; return rows.length===1&&rows[0].classList.contains('removed');"), "RECYCLED_SCRIPT_UNCONFIRMED");
        ClickOwnedRow(scriptId, "recycleBin", "x");
        Wait(() => Bool("return (" + Rows(scriptId, "recycleBin") + ").length===0;"), "SCRIPT_DELETE_UNCONFIRMED");
        receipt.ScriptDeletedThroughUpstreamUi = true;
        Navigate(fixture.Uri("/suprachat-vm-fixture/deleted").AbsoluteUri);
        RequireAbsent();
        receipt.DeletedScriptExcluded = true;
        Dashboard();
        Js("location.hash='#recycleBin'; return true;");
        Wait(() => Bool("return !!document.querySelector('.tab-installed')&&(" + Rows(scriptId, "recycleBin") + ").length===0;"), "DELETE_READBACK_UNCONFIRMED");
    }

    private void KeepFixtureTab()
    {
        var handles = browser.WindowHandles;
        if (handles.Count > 8 || !handles.Contains(_tab)) throw new ControlFailure("OWNED_BROWSER_TAB_UNAVAILABLE");
        foreach (var other in handles.Where(handle => handle != _tab))
        { browser.SwitchTo().Window(other); browser.Close(); }
        browser.SwitchTo().Window(_tab);
    }

    private void Navigate(string destination)
    {
        token.ThrowIfCancellationRequested();
        var uri = new Uri(destination);
        if (!(destination == ExtensionsRoot ||
            _extensionId.Length == 32 && destination == ExtensionDetailsPrefix + _extensionId ||
            _extensionId.Length == 32 && uri.Scheme == "chrome-extension" && uri.Host == _extensionId ||
            uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port == fixture.Port))
            throw new ControlFailure("NAVIGATION_SCOPE_REFUSED");
        browser.Navigate().GoToUrl(destination);
        var actualDestination = browser.Url;
        if (!MatchesNavigationUrl(destination, actualDestination))
        {
#if SUPRACHAT_EDGE158_EXPERIMENT
            var category = actualDestination.StartsWith("edge://", StringComparison.OrdinalIgnoreCase) ?
                "EDGE_INTERNAL" : actualDestination.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase) ?
                "CHROME_INTERNAL" : "OUTSIDE_INTERNAL";
            throw new ControlFailure("NAVIGATION_DESTINATION_DISAGREES_" + category);
#else
            throw new ControlFailure("NAVIGATION_DESTINATION_DISAGREES");
#endif
        }
        processes.Refresh();
    }

    private static bool MatchesNavigationUrl(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal)) return true;
#if SUPRACHAT_EDGE158_EXPERIMENT
        // Edge internal pages can drop the slash after the virtual host.
        // Only the exact current manager URL aliases are allowed; an unrelated
        // edge://, chrome://, data:, about:, or network destination is refused.
        if (expected == "edge://extensions/" && actual == "edge://extensions") return true;
        if (expected.StartsWith("edge://extensions/?id=", StringComparison.Ordinal) &&
            actual == "edge://extensions?id=" + expected["edge://extensions/?id=".Length..])
            return true;
#endif
        return false;
    }

    private void Dashboard()
    {
        Navigate(WindowsBrowserExtensions.DashboardUri(_extensionId).AbsoluteUri);
        Wait(() => Bool("return !!document.querySelector('.tab-installed')&&typeof chrome?.i18n?.getMessage==='function';"), "UPSTREAM_DASHBOARD_UNAVAILABLE");
        receipt.DashboardObserved = true;
    }
    private void Details()
    {
        Navigate(ExtensionDetailsPrefix + _extensionId);
        Wait(() => Unique(Shadow(Manager(), "extensions-detail-view"), "#id-section .section-content").Text.Trim() == _extensionId,
            "OWNED_EXTENSION_DETAILS_UNAVAILABLE");
    }
    private bool ReloadSuccessToastVisible()
    {
        // Exact Chrome 158 ordinary UI signal, with the existing --lang=en-US.
        // The source shows this label only after the reload promise succeeds.
        if (!MatchesNavigationUrl(ExtensionDetailsPrefix + _extensionId, browser.Url))
            throw new ControlFailure("RELOAD_DETAILS_CONTEXT_CHANGED");
        var manager = Manager();
        var details = Shadow(manager, "extensions-detail-view");
        if (Unique(details, "#id-section .section-content").Text.Trim() != _extensionId)
            throw new ControlFailure("RELOAD_DETAILS_CONTEXT_CHANGED");
        var managers = manager.FindElements(By.CssSelector("cr-toast-manager"));
        if (managers.Count > 1) throw new ControlFailure("RELOAD_TOAST_AMBIGUOUS");
        if (managers.Count == 0) return false;
        var toastRoot = managers[0].GetShadowRoot();
        var toast = Unique(toastRoot, "#toast");
        return toast.GetDomAttribute("open") is not null && toast.Displayed &&
            toast.GetDomAttribute("role") == "alert" && Unique(toastRoot, "#content").Text.Trim() == "Reloaded";
    }
    private IWebElement PermissionSwitch() => WaitControl(() =>
        Unique(Shadow(Shadow(Manager(), "extensions-detail-view"), "#allow-user-scripts"), "#crToggle"));
    private ISearchContext Manager() => Unique(browser, "extensions-manager").GetShadowRoot();
    private static ISearchContext Shadow(ISearchContext context, string selector) => Unique(context, selector).GetShadowRoot();
    private static IWebElement Unique(ISearchContext context, string selector)
    {
        var values = context.FindElements(By.CssSelector(selector));
        if (values.Count > 1) throw new ControlFailure("CONTROL_AMBIGUOUS");
        if (values.Count == 0) throw new NoSuchElementException();
        return values[0];
    }
    private IWebElement WaitControl(Func<IWebElement> find)
    {
        IWebElement? found = null;
        Wait(() => { found = find(); return found.Displayed && found.Enabled && found.GetDomAttribute("aria-disabled") != "true"; }, "REQUIRED_CONTROL_UNAVAILABLE");
        return found!;
    }
    private static bool Checked(IWebElement element) => element.GetDomAttribute("aria-checked") == "true";
    private void SetSwitch(IWebElement control, bool value)
    {
        if (control.GetDomAttribute("role") != "switch" || control.GetDomAttribute("aria-disabled") == "true")
            throw new ControlFailure("REQUIRED_SWITCH_REFUSED");
        if (Checked(control) != value) ClickVisible(control);
    }
    private void ClickVisible(IWebElement control)
    {
        WaitForVisibleClick(control);
        // One native WebDriver click only. An intercepted click is evidence,
        // never an instruction to retry, force input, or remove an obstruction.
        control.Click();
    }
    private sealed record ClickReadiness(string State, string? Position);
    private void WaitForVisibleClick(IWebElement control)
    {
        token.ThrowIfCancellationRequested();
        // Normal viewport scrolling only; no style, event, checked-state,
        // permission, or overlay mutation. Centering avoids edge clipping.
        if (!Bool("const e=arguments[0]; if(!e?.isConnected)return false; e.scrollIntoView({block:'center',inline:'center',behavior:'instant'}); return true;", control))
            throw new ControlFailure("VISIBLE_CLICK_TARGET_RETIRED");
        string? previousPosition = null;
        var lastState = "UNOBSERVED";
        Wait(() =>
        {
            var precedingReadyPosition = previousPosition;
            previousPosition = null;
            lastState = "UNOBSERVED";
            if (!control.Displayed)
            { lastState = "NOT_VISIBLE"; return false; }
            if (!control.Enabled || control.GetDomAttribute("aria-disabled") == "true")
            { lastState = "DISABLED"; return false; }
            var raw = Js("""
                const e=arguments[0], result=(State,Position=null)=>JSON.stringify({State,Position});
                if(!e?.isConnected)return result('RETIRED');
                if(getComputedStyle(e).pointerEvents==='none')return result('POINTER_EVENTS_DISABLED');
                const rectangles=[...e.getClientRects()];
                if(rectangles.length>128)return result('HIT_TEST_LIMIT');
                const r=rectangles.find(r=>r.width>0&&r.height>0);
                if(!r)return result('NOT_VISIBLE');
                const left=Math.max(0,Math.min(r.x,r.x+r.width));
                const right=Math.min(innerWidth,Math.max(r.x,r.x+r.width));
                const top=Math.max(0,Math.min(r.y,r.y+r.height));
                const bottom=Math.min(innerHeight,Math.max(r.y,r.y+r.height));
                if(right<=left||bottom<=top)return result('OUTSIDE_VIEWPORT');
                const x=Math.floor((left+right)/2),y=Math.floor((top+bottom)/2);
                let hit=document.elementFromPoint(x,y);
                const visited=new Set();
                while(hit?.shadowRoot){
                  if(visited.has(hit)||visited.size>=12)return result('HIT_TEST_LIMIT');
                  visited.add(hit);
                  const next=hit.shadowRoot.elementFromPoint(x,y);
                  if(!next||next===hit)break;
                  hit=next;
                }
                if(!hit)return result('NO_HIT_TARGET');
                for(let node=hit,depth=0;node;depth++){
                  if(depth>=64)return result('HIT_TEST_LIMIT');
                  if(node===e){
                    const position=[x,y,r.x,r.y,r.width,r.height];
                    if(!position.every(v=>Number.isFinite(v)&&Math.abs(v)<=1000000))return result('HIT_TEST_LIMIT');
                    return result('READY',position.map(v=>Math.round(v*100)/100).join(','));
                  }
                  node=node.assignedSlot||node.parentElement||node.getRootNode()?.host;
                }
                return result('OBSCURED');
                """, control) as string;
            if (raw is null || raw.Length > 512) throw new ControlFailure("VISIBLE_CLICK_SENSOR_INVALID");
            var observation = JsonSerializer.Deserialize<ClickReadiness>(raw)
                ?? throw new ControlFailure("VISIBLE_CLICK_SENSOR_INVALID");
            lastState = observation.State;
            if (lastState is "RETIRED" or "HIT_TEST_LIMIT") throw new ControlFailure("VISIBLE_CLICK_" + lastState);
            if (lastState != "READY")
            {
                if (lastState is not ("POINTER_EVENTS_DISABLED" or "NOT_VISIBLE" or "OUTSIDE_VIEWPORT" or "NO_HIT_TARGET" or "OBSCURED"))
                    throw new ControlFailure("VISIBLE_CLICK_SENSOR_INVALID");
                previousPosition = null;
                return false;
            }
            if (observation.Position is null || observation.Position.Length > 160 ||
                !Regex.IsMatch(observation.Position, "\\A-?[0-9]+(?:\\.[0-9]+)?(?:,-?[0-9]+(?:\\.[0-9]+)?){5}\\z"))
                throw new ControlFailure("VISIBLE_CLICK_SENSOR_INVALID");
            var stable = observation.Position == precedingReadyPosition;
            previousPosition = observation.Position;
            return stable;
        }, () => lastState switch
        {
            "OBSCURED" => "VISIBLE_CLICK_TARGET_OBSCURED",
            "READY" => "VISIBLE_CLICK_TARGET_UNSTABLE",
            "POINTER_EVENTS_DISABLED" => "VISIBLE_CLICK_POINTER_EVENTS_DISABLED",
            "OUTSIDE_VIEWPORT" => "VISIBLE_CLICK_OUTSIDE_VIEWPORT",
            "NOT_VISIBLE" => "VISIBLE_CLICK_TARGET_NOT_VISIBLE",
            "DISABLED" => "VISIBLE_CLICK_TARGET_DISABLED",
            "NO_HIT_TARGET" => "VISIBLE_CLICK_NO_HIT_TARGET",
            "UNOBSERVED" => "VISIBLE_CLICK_READINESS_UNOBSERVED",
            _ => "VISIBLE_CLICK_READINESS_UNCONFIRMED"
        });
    }
    private object? Js(string script, params object[] args) => browser.ExecuteScript(script, args);
    private bool Bool(string script, params object[] args) => Js(script, args) is true;
    private void Wait(Func<bool> predicate, string code) => Wait(predicate, () => code);
    private void Wait(Func<bool> predicate, Func<string> code)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            try { if (predicate()) return; }
            catch (Exception error) when (error is NoSuchElementException or NoSuchShadowRootException or StaleElementReferenceException) { }
            Thread.Sleep(100);
        } while (timer.Elapsed < TimeSpan.FromSeconds(12));
        throw new ControlFailure(code());
    }
    private void CaptureAfterReloadDiagnostics()
    {
        // A diagnostic cannot replace a failed navigation/UI readiness gate.
        // No navigation or reload retry occurs here, including on a timeout.
        if (token.IsCancellationRequested)
        {
            receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_DIAGNOSTIC_CANCELLED";
            return;
        }
        try
        {
            var raw = Js("""
                const expectedId=arguments[0],expectedUrl=arguments[1];
                const state=document.readyState;
                return JSON.stringify({Sampled:true,
                  ReadyState:['loading','interactive','complete'].includes(state)?state:'other',
                  ExpectedUrlMatches:location.href===expectedUrl,
                  OwnedRuntimeMatches:globalThis.chrome?.runtime?.id===expectedId,
                  I18nAvailable:typeof globalThis.chrome?.i18n?.getMessage==='function',
                  DashboardMarkerPresent:!!document.querySelector('.tab-installed')});
                """, _extensionId, WindowsBrowserExtensions.DashboardUri(_extensionId).AbsoluteUri) as string;
            if (raw is null || raw.Length > 1024) throw new ControlFailure("POST_RELOAD_DOCUMENT_INVALID");
            var observation = JsonSerializer.Deserialize<AfterReloadDocumentObservation>(raw);
            if (observation is null || !observation.Sampled || observation.DiagnosticErrorCode is not null ||
                observation.ReadyState is not ("loading" or "interactive" or "complete" or "other"))
                throw new ControlFailure("POST_RELOAD_DOCUMENT_INVALID");
            receipt.AfterReloadDocument = observation;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_DOCUMENT_DIAGNOSTIC_FAILED";
            return;
        }
        if (!receipt.AfterReloadDocument.ExpectedUrlMatches || !receipt.AfterReloadDocument.OwnedRuntimeMatches) return;
        if (token.IsCancellationRequested)
        {
            receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_DIAGNOSTIC_CANCELLED";
            return;
        }
        try
        {
            // Recheck identity inside the same script that may call the public
            // API, since the extension can retire between separate commands.
            receipt.ApiAfterPermission = ObserveApi(verifyOwnedContext: true);
            if (receipt.ApiAfterPermission.ErrorKind == "ContextUnverified")
                receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_CONTEXT_CHANGED";
            else if (!receipt.ApiAfterPermission.Sampled)
                receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_API_DIAGNOSTIC_FAILED";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { receipt.AfterReloadDocument.DiagnosticErrorCode = "POST_RELOAD_API_DIAGNOSTIC_FAILED"; }
    }
    private ApiObservation ObserveApi(bool verifyOwnedContext = false)
    {
        var value = browser.ExecuteAsyncScript("""
            const done=arguments[arguments.length-1];
            const d={Sampled:false,NamespaceType:'unobserved',MethodAvailable:false,
              MethodCompleted:false,MethodSucceeded:false,BootstrapRegistrationCount:null,ErrorKind:'none'};
            const kind=e=>['Error','TypeError','ReferenceError','DOMException','SecurityError','NotSupportedError'].includes(e?.name)?e.name:'Other';
            try {
              if(arguments[2]===true&&(location.href!==arguments[1]||globalThis.chrome?.runtime?.id!==arguments[0])){
                d.ErrorKind='ContextUnverified';done(JSON.stringify(d));return;
              }
              d.Sampled=true;
              const api=globalThis.chrome?.userScripts;
              d.NamespaceType=['undefined','object','function'].includes(typeof api)?typeof api:'other';
              d.MethodAvailable=typeof api?.getScripts==='function';
              if (!d.MethodAvailable) {done(JSON.stringify(d));return;}
              Promise.resolve(api.getScripts({ids:['1001']})).then(rows=>{
                if(Array.isArray(rows)&&rows.length<=16){d.MethodSucceeded=true;d.BootstrapRegistrationCount=rows.length;}
                else d.ErrorKind='InvalidResponse';
              },e=>d.ErrorKind=kind(e)).finally(()=>{d.MethodCompleted=true;done(JSON.stringify(d));});
            } catch(e){d.ErrorKind=kind(e);done(JSON.stringify(d));}
            """, _extensionId, WindowsBrowserExtensions.DashboardUri(_extensionId).AbsoluteUri, verifyOwnedContext) as string;
        if (value is null || value.Length > 2048) throw new ControlFailure("PUBLIC_API_RECEIPT_INVALID");
        return JsonSerializer.Deserialize<ApiObservation>(value) ?? throw new ControlFailure("PUBLIC_API_RECEIPT_INVALID");
    }
    private void Canary(int counter) => Wait(() => Bool("try {const r=JSON.parse(document.documentElement.getAttribute('data-suprachat-vm-canary')); return r?.schema==='suprachat-vm-canary/v1'&&r.contentScriptObserved===true&&r.gmStorageReadback===true&&r.syntheticOnly===true&&r.counter===arguments[0];}catch{return false;}", counter), "GM_CANARY_NOT_OBSERVED");
    private void RequireAbsent()
    {
        for (var i = 0; i < 10; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Bool("return !document.documentElement.hasAttribute('data-suprachat-vm-canary');"))
                throw new ControlFailure("NEGATIVE_LIFECYCLE_FAILED");
            Thread.Sleep(100);
        }
    }
    private static string Rows(string id, string route) =>
        "[...document.querySelectorAll('.script')].filter(row=>row.querySelector('a[href=\"#" + route + "/" + id + "\"]')&&row.querySelector('.script-name')?.textContent.trim()==='SupraChat isolated native VM canary')";
    private void ScriptRow(string id, string route, bool disabled)
    {
        Js("location.hash=arguments[0];return true;", "#" + route);
        Wait(() => Bool("const rows=" + Rows(id, route) + ";return rows.length===1&&rows[0].classList.contains('disabled')===arguments[0];", disabled), "OWNED_SCRIPT_STATE_UNCONFIRMED");
    }
    private void ClickOwnedRow(string id, string route, string key)
    {
        var button = Js("const rows=" + Rows(id, route) + ";const controls=rows.length===1?rows[0].querySelectorAll('a[data-hotkey=\"" + key + "\"]'):[];return controls.length===1?controls[0]:null;") as IWebElement
            ?? throw new ControlFailure("OWNED_SCRIPT_ACTION_UNAVAILABLE");
        ClickVisible(button);
    }
}
