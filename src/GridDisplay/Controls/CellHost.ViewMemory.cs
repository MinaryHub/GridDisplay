using System.Text.Json;
using GridDisplay.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GridDisplay.Controls;

/// <summary>
/// Page layout memory: the page's own view toggles — "full view", "hide side menu" — recorded
/// once and replayed after every load.
///
/// A site keeps that kind of state in its own script, usually only for the life of the page, so
/// a restart, a reload, a still refresh or the daily recycle brought every cell back with its
/// menus out. Nothing about the toggle is known in advance, so the user shows it: "Remember page
/// layout" zooms the cell, the user clicks the toggles as they normally would, and Esc ends it.
/// Each click is kept with what it changed on the page (<see cref="ViewStep"/>), and a replay
/// clicks only the steps whose change is not already there — a site that remembers the state
/// itself is left alone instead of being toggled back.
///
/// Limits, by design: the top document only (a toggle inside a frame is not recorded); a click
/// that changed nothing detectable is replayed once per load; and a two-step toggle that only
/// shows its second button after the first click is two steps and is replayed as two.
/// </summary>
public sealed partial class CellHost
{
    private const int MaxViewSteps = 20;
    /// <summary>How long a replay looks for an element that a page draws late.</summary>
    private static readonly TimeSpan ViewFindTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The page side, installed on demand and idempotent. <c>probe</c> says whether a step is
    /// still to do, <c>click</c> does it, <c>record</c> starts reporting the user's clicks.
    ///
    /// Markers are the evidence a click left: state attributes, classes and visibility of the
    /// clicked element, the element it controls (aria-controls, data-target, href="#id"), its
    /// ancestors, <c>html</c>/<c>body</c>, and the layout landmarks where side menus live — LNB/
    /// GNB/SNB included, since that is what Korean intranets call them. Classes that only mean
    /// "being hovered/focused/animated" are left out, and a recorded change must hold at both
    /// 0.45s and 1.35s after the click, which drops animation and blink noise.
    ///
    /// The selector avoids classes on purpose: classes are exactly what a toggle changes.
    /// </summary>
    private const string ViewHelperScript = """
        (function () {
          if (window.__gdView) return;
          var CLICKABLE = 'button,a,summary,label,input[type=checkbox],input[type=radio],input[type=button],input[type=submit],input[type=image],' +
            '[role=button],[role=switch],[role=tab],[role=menuitem],[role=checkbox],[role=treeitem],[onclick],[aria-expanded],[aria-pressed],' +
            '[aria-controls],[data-toggle],[data-bs-toggle],[data-widget],[tabindex]';
          var NOISE = /hover|focus|ripple|animat|transition|collapsing|tooltip|waves|clicked|touch|keyboard|mouse/i;
          var STATE = ['aria-expanded', 'aria-pressed', 'aria-checked', 'aria-selected', 'aria-hidden', 'data-state',
            'data-collapsed', 'data-expanded', 'data-open', 'hidden', 'open'];
          var ATTRS = ['data-testid', 'data-test', 'data-qa', 'aria-controls', 'data-widget', 'data-toggle', 'data-bs-toggle',
            'data-target', 'data-bs-target', 'name', 'aria-label', 'title'];
          var LANDMARKS = 'aside,nav,header,main,[role=navigation],[role=complementary],[role=banner],[class*=sidebar],[id*=sidebar],' +
            '[class*=side-menu],[class*=sidemenu],[class*=lnb],[id*=lnb],[class*=gnb],[id*=gnb],[class*=snb],[id*=snb],' +
            '#header,#left,#menu,#wrapper,.wrapper,#container,#content,.content-wrapper,.main-sidebar,.app-sidebar';

          function esc(v) { return window.CSS && CSS.escape ? CSS.escape(v) : String(v).replace(/[^\w-]/g, '\\$&'); }
          function quote(v) { return '"' + String(v).replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"'; }
          function goodId(id) {
            return !!id && id.length <= 60 && !/\d{4,}|:/.test(id) &&
              !/^(ember|react|ext-|gwt|ui-id|mui|radix|headlessui|rc-|el-id|v-|__)/i.test(id);
          }
          function label(el) {
            var v = (el.getAttribute && (el.getAttribute('aria-label') || el.getAttribute('title'))) ||
              el.innerText || el.value || (el.getAttribute && el.getAttribute('alt')) || '';
            return String(v).replace(/\s+/g, ' ').trim().slice(0, 60);
          }
          function unique(s) { try { return document.querySelectorAll(s).length === 1; } catch (e) { return false; } }
          function sel(el) {
            if (el === document.documentElement) return 'html';
            if (el === document.body) return 'body';
            var parts = [];
            for (var n = el, d = 0; n && n.nodeType === 1 && n !== document.documentElement && d < 14; n = n.parentElement, d++) {
              if (n === document.body) { parts.unshift('body'); break; }
              if (goodId(n.id)) {
                parts.unshift('#' + esc(n.id));
                return parts.join('>');
              }
              var part = n.tagName.toLowerCase(), named = false;
              for (var i = 0; i < ATTRS.length; i++) {
                var v = n.getAttribute(ATTRS[i]);
                if (v && v.length <= 60) { part += '[' + ATTRS[i] + '=' + quote(v) + ']'; named = true; break; }
              }
              if (!named && n.parentElement) {
                var k = 0, at = 0;
                for (var c = n.parentElement.firstElementChild; c; c = c.nextElementSibling)
                  if (c.tagName === n.tagName) { k++; if (c === n) at = k; }
                if (k > 1) part += ':nth-of-type(' + at + ')';
              }
              parts.unshift(part);
              if (unique(parts.join('>'))) break;
            }
            return parts.join('>');
          }
          function shown(n) { var r = n.getBoundingClientRect(); return r.width > 0 && r.height > 0; }
          function controlled(el) {
            var id = el.getAttribute('aria-controls') || el.getAttribute('data-target') || el.getAttribute('data-bs-target') || '';
            if (!id) { var h = el.getAttribute('href'); if (h && /^#[\w-]+$/.test(h)) id = h; }
            if (!id) return null;
            try {
              return document.querySelector(/^[#.]/.test(id) ? id : '#' + esc(id.split(' ')[0]));
            } catch (e) { return null; }
          }
          function markers(el) {
            var out = [], seen = {};
            function add(m) { if (!seen[m]) { seen[m] = 1; out.push(m); } }
            function take(key, n, vis) {
              if (!n || n.nodeType !== 1) return;
              for (var i = 0; n.classList && i < n.classList.length; i++) {
                var c = n.classList[i];
                if (c.length <= 48 && !NOISE.test(c)) add(key + '.' + c);
              }
              for (var j = 0; j < STATE.length; j++)
                if (n.hasAttribute(STATE[j])) add(key + '[' + STATE[j] + '=' + n.getAttribute(STATE[j]) + ']');
              if (n.type === 'checkbox' || n.type === 'radio') add(key + ':checked=' + !!n.checked);
              if (vis) add(key + (shown(n) ? ':shown' : ':hidden'));
            }
            take('self', el, true);
            var t = label(el);
            if (t && t.length <= 30) add('self:text=' + t);
            take('ctl', controlled(el), true);
            take('html', document.documentElement, false);
            take('body', document.body, false);
            for (var n = el.parentElement, d = 1; n && n !== document.body && n !== document.documentElement && d <= 8; n = n.parentElement, d++)
              take('up' + d, n, false);
            var lm = document.querySelectorAll(LANDMARKS);
            for (var k = 0; k < lm.length && k < 40; k++) take('lm:' + sel(lm[k]), lm[k], true);
            return out;
          }
          function find(st) {
            var list = [];
            try { list = Array.prototype.slice.call(document.querySelectorAll(st.Selector)); } catch (e) { }
            if (list.length === 1) return list[0];
            if (list.length > 1) {
              for (var i = 0; st.Text && i < list.length; i++) if (label(list[i]) === st.Text) return list[i];
              return list[0];
            }
            if (!st.Text) return null;
            var hits = Array.prototype.filter.call(document.querySelectorAll(CLICKABLE), function (x) { return label(x) === st.Text; });
            return hits.length === 1 ? hits[0] : null;
          }
          function count(list, have) { var c = 0; for (var i = 0; i < list.length; i++) if (have[list[i]]) c++; return c; }
          function probe(st) {
            var el = find(st);
            if (!el) return 'missing';
            if (st.FullScreen) return document.fullscreenElement ? 'applied' : 'click';
            var on = st.On || [], off = st.Off || [];
            if (!on.length && !off.length) return 'click';
            var have = {}, m = markers(el);
            for (var i = 0; i < m.length; i++) have[m[i]] = 1;
            // What a click adds is the stronger evidence; what it removes only decides when
            // nothing was added. A marker that cannot be found again counts as "not done".
            if (on.length) return count(on, have) * 2 >= on.length ? 'applied' : 'click';
            return count(off, have) === off.length ? 'click' : 'applied';
          }
          function click(st) {
            var el = find(st);
            if (!el) return 'missing';
            try { el.click(); return 'ok'; } catch (e) { return 'error'; }
          }
          var press = null, last = null;
          function target(e) {
            var t = e.target && e.target.closest ? (e.target.closest(CLICKABLE) || e.target) : null;
            return t === document.body || t === document.documentElement ? null : t;
          }
          function record() {
            window.__gdRec = true;
            if (window.__gdRecOn || window.top !== window) return;
            window.__gdRecOn = true;
            // Full screen is credited to the click that caused it, which is the latest one: two
            // toggles clicked in quick succession used to both claim it.
            document.addEventListener('fullscreenchange', function () {
              if (!last || Date.now() - last.at > 1500) return;
              if (document.fullscreenElement) last.fs = true; else last.fsOut = true;
            }, true);
            // Some toggles act on pointerdown, so the "before" picture is taken at the press.
            window.addEventListener('pointerdown', function (e) {
              if (!window.__gdRec || !e.isTrusted) return;
              var t = target(e);
              press = t ? { t: t, m: markers(t), at: Date.now() } : null;
            }, true);
            window.addEventListener('click', function (e) {
              if (!window.__gdRec || !e.isTrusted) return;
              var t = target(e);
              if (!t) return;
              if (t.matches('input:not([type]),input[type=text],input[type=search],input[type=password],input[type=email],' +
                'input[type=number],textarea,select,[contenteditable],[contenteditable] *')) return;
              var a = t.closest('a[href]');
              if (a && !/^javascript:/i.test(a.href)) {
                // A link to another page is navigation, which the cell's address already covers.
                try {
                  var u = new URL(a.href, location.href);
                  if (u.origin + u.pathname + u.search !== location.origin + location.pathname + location.search) return;
                } catch (x) { }
              }
              var fresh = press && press.t === t && Date.now() - press.at < 2000;
              var before = fresh ? press.m : markers(t);
              var s = sel(t), text = label(t);
              // A click on plain content that changes nothing is not a step; one on a button is
              // kept even then, since some toggles change nothing a marker can see.
              var button = !!(e.target.closest && e.target.closest(CLICKABLE));
              var rec = last = { at: Date.now(), fs: false, fsOut: false };
              press = null;
              function again() {
                if (t.isConnected) return t;
                try { return document.querySelector(s) || t; } catch (x) { return t; }
              }
              setTimeout(function () {
                var a1 = markers(again());
                setTimeout(function () {
                  var a2 = markers(again()), on = [], off = [], i;
                  for (i = 0; i < a2.length; i++) if (a1.indexOf(a2[i]) >= 0 && before.indexOf(a2[i]) < 0) on.push(a2[i]);
                  for (i = 0; i < before.length; i++) if (a1.indexOf(before[i]) < 0 && a2.indexOf(before[i]) < 0) off.push(before[i]);
                  if (!on.length && !off.length && !rec.fs && !rec.fsOut && !button) return;
                  try {
                    chrome.webview.postMessage({
                      gd: 'view-step', sel: s, text: text, on: on.slice(0, 40), off: off.slice(0, 40),
                      fs: rec.fs, fsOut: rec.fsOut
                    });
                  } catch (x) { }
                }, 900);
              }, 450);
            }, true);
          }
          window.__gdView = { probe: probe, click: click, record: record };
        })();
        """;

    /// <summary>The user is showing this cell its layout (between "Remember page layout" and Esc).</summary>
    private bool _recordingView;
    private bool _recordEnding;
    private int _recordGen;
    private List<ViewStep> _recordedSteps = new();

    /// <summary>Bumped by every navigation, so a replay for a page that is gone stops.</summary>
    private int _replayGen;
    private Task? _replayTask;
    /// <summary>A replay was cut short because the page was put to sleep; finish it on waking.</summary>
    private bool _replayIncomplete;

    /// <summary>A recording ended; the count is how many steps it kept (0 keeps the old ones).</summary>
    public event Action<CellHost, int>? ViewRecorded;

    public bool IsRecordingView => _recordingView;
    public int ViewStepCount => Config.ViewSteps?.Count ?? 0;

    /// <summary>
    /// Start recording. The page is reloaded first so the user starts from the shape the page
    /// loads in — the one a replay will later start from — not one an earlier recording left.
    /// </summary>
    public bool BeginViewRecording()
    {
        if (Config.Kind != CellKind.Browser || _web is null || !_webReady) return false;
        _recordGen++;
        _recordingView = true;
        _recordEnding = false;
        _recordedSteps = new List<ViewStep>();
        _replayGen++;
        _replayIncomplete = false;
        Services.HealthMonitor.Event($"Cell {Index + 1} recording page layout · {Describe()}");
        try { _web.CoreWebView2.Reload(); }
        catch { InstallRecorder(); }
        return true;
    }

    /// <summary>Forget the recorded layout and show the page as it loads.</summary>
    public void ClearViewSteps()
    {
        if (ViewStepCount == 0) return;
        Config.ViewSteps = new List<ViewStep>();
        StateChanged?.Invoke(this);
        TitleChanged?.Invoke(this);
        Reload();
    }

    private void EndViewRecording()
    {
        if (!_recordingView || _recordEnding) return;
        _recordEnding = true;
        _ = FinishViewRecordingAsync(_recordGen);
    }

    private async Task FinishViewRecordingAsync(int gen)
    {
        // A toggle clicked just before Esc is still being measured in the page (about 1.4s).
        await Task.Delay(1600).ConfigureAwait(true);
        if (gen != _recordGen || !_recordingView) return;
        _recordingView = false;
        _recordEnding = false;
        var steps = _recordedSteps;
        _recordedSteps = new List<ViewStep>();

        try { if (_web is not null && _webReady) _ = _web.CoreWebView2.ExecuteScriptAsync("window.__gdRec = false;"); }
        catch { }

        if (steps.Count > 0)
        {
            Config.ViewSteps = steps;
            StateChanged?.Invoke(this);
            TitleChanged?.Invoke(this);
        }
        else if (ViewStepCount > 0)
        {
            // Nothing new was shown, so the old layout stands — and the page, reloaded for the
            // recording, has to be put back into it.
            StartViewReplay();
        }
        Services.HealthMonitor.Event($"Cell {Index + 1} page layout recorded · {steps.Count} step(s) · {Describe()}");
        ViewRecorded?.Invoke(this, steps.Count);
    }

    private void ResetViewMemory()
    {
        _recordGen++;
        _recordingView = false;
        _recordEnding = false;
        _recordedSteps = new List<ViewStep>();
        _replayGen++;
        _replayTask = null;
        _replayIncomplete = false;
    }

    /// <summary>A main document finished loading.</summary>
    private void OnPageLoaded()
    {
        if (_recordingView) InstallRecorder();
        else StartViewReplay();
    }

    private void OnPageResumed()
    {
        if (!_replayIncomplete) return;
        _replayIncomplete = false;
        StartViewReplay();
    }

    private void InstallRecorder()
    {
        if (_web is null || !_webReady) return;
        try { _ = _web.CoreWebView2.ExecuteScriptAsync(ViewHelperScript + ";window.__gdView.record();"); }
        catch { }
    }

    private void StartViewReplay()
    {
        if (ViewStepCount == 0 || _recordingView) return;
        _replayTask = ReplayViewAsync(++_replayGen);
    }

    /// <summary>For a still picture: wait until the layout has been put back, within reason.</summary>
    private async Task WaitForViewReplayAsync()
    {
        if (_replayTask is not { IsCompleted: false } replay) return;
        await Task.WhenAny(replay, Task.Delay(ViewFindTimeout + TimeSpan.FromSeconds(5))).ConfigureAwait(true);
    }

    private async Task ReplayViewAsync(int gen)
    {
        var web = _web;
        if (web is null || !_webReady) return;
        string origin;
        try { origin = OriginOf(web.CoreWebView2.Source); }
        catch { return; }
        var steps = (Config.ViewSteps ?? new List<ViewStep>())
            .Where(v => string.Equals(v.Origin, origin, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (steps.Count == 0) return;

        bool Current() => gen == _replayGen && web == _web && !web.IsDisposed;

        // Most pages build their menus from script after the load event; give them a moment.
        await Task.Delay(700).ConfigureAwait(true);
        var deadline = DateTime.UtcNow + ViewFindTimeout;
        int clicked = 0, already = 0, missing = 0;

        foreach (var step in steps)
        {
            string arg = JsonSerializer.Serialize(step);
            string? state;
            while (true)
            {
                if (!Current()) return;
                // A sleeping page runs no script; finish when it wakes.
                if (_suspended)
                {
                    _replayIncomplete = true;
                    return;
                }
                state = await EvaluateAsync(web, ViewHelperScript + ";window.__gdView.probe(" + arg + ");", userGesture: false)
                    .ConfigureAwait(true);
                if (state is "applied" or "click" || DateTime.UtcNow >= deadline) break;
                await Task.Delay(400).ConfigureAwait(true);
            }
            if (!Current()) return;

            if (state == "click")
            {
                // As a user gesture, so a toggle that asks for full screen is allowed to have it.
                await EvaluateAsync(web, ViewHelperScript + ";window.__gdView.click(" + arg + ");", userGesture: true)
                    .ConfigureAwait(true);
                clicked++;
                // Let a sliding menu finish before the next step reads the page.
                await Task.Delay(700).ConfigureAwait(true);
            }
            else if (state == "applied") already++;
            else missing++;
        }

        if (clicked > 0 || missing > 0)
            Services.HealthMonitor.Event(
                $"Cell {Index + 1} page layout restored · {clicked} clicked, {already} already so, {missing} not found · {Describe()}");
    }

    /// <summary>
    /// Run an expression in the top document through the DevTools protocol — the only route
    /// that can mark it as a user gesture — and return its string result, or null.
    /// </summary>
    private static async Task<string?> EvaluateAsync(WebView2 web, string expression, bool userGesture)
    {
        try
        {
            var args = JsonSerializer.Serialize(new { expression, returnByValue = true, userGesture });
            var call = web.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
            if (await Task.WhenAny(call, Task.Delay(5000)).ConfigureAwait(true) != call) return null;
            using var doc = JsonDocument.Parse(await call.ConfigureAwait(true));
            if (doc.RootElement.TryGetProperty("result", out var result)
                && result.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        catch { }
        return null;
    }

    /// <summary>A click the page reported while recording.</summary>
    private void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_recordingView) return;
        ViewStep step;
        bool leftFullScreen;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("gd", out var kind) || kind.GetString() != "view-step") return;
            step = new ViewStep
            {
                // From the browser's own record of the sender, not from anything the page says.
                Origin = OriginOf(e.Source),
                Selector = Str(root, "sel"),
                Text = Str(root, "text"),
                On = List(root, "on"),
                Off = List(root, "off"),
                FullScreen = Bool(root, "fs"),
            };
            leftFullScreen = Bool(root, "fsOut");
        }
        catch { return; }
        if (step.Origin.Length == 0 || step.Selector.Length == 0 && step.Text.Length == 0) return;
        AddRecordedStep(step, leftFullScreen);

        static string Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : string.Empty;
        static bool Bool(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static List<string> List(JsonElement o, string name)
        {
            var list = new List<string>();
            if (o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
                foreach (var item in v.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= 200 } s) list.Add(s);
            return list;
        }
    }

    /// <summary>
    /// Keep a step, unless it undoes an earlier one: clicking a toggle twice, or leaving the full
    /// screen a step entered, records nothing — the page is back where it started.
    /// </summary>
    private void AddRecordedStep(ViewStep step, bool leftFullScreen)
    {
        if (leftFullScreen)
        {
            int entered = _recordedSteps.FindLastIndex(v => v.FullScreen && v.Origin == step.Origin);
            if (entered >= 0)
            {
                _recordedSteps.RemoveAt(entered);
                return;
            }
        }

        int last = _recordedSteps.FindLastIndex(v => v.Origin == step.Origin && v.Selector == step.Selector);
        if (last >= 0 && !step.FullScreen)
        {
            var prev = _recordedSteps[last];
            bool bothBlank = prev.On.Count + prev.Off.Count == 0 && step.On.Count + step.Off.Count == 0 && !prev.FullScreen;
            bool reverses = prev.On.Count + prev.Off.Count > 0
                && Overlap(prev.On, step.Off) * 2 >= prev.On.Count
                && Overlap(prev.Off, step.On) * 2 >= prev.Off.Count;
            if (bothBlank || reverses)
            {
                _recordedSteps.RemoveAt(last);
                return;
            }
        }

        if (_recordedSteps.Count < MaxViewSteps) _recordedSteps.Add(step);

        static int Overlap(List<string> a, List<string> b) => a.Count(b.Contains);
    }

    private static string OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : string.Empty;
}
