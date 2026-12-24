using System.Text.Json;
using GridDisplay.Interop;
using GridDisplay.Models;
using GridDisplay.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GridDisplay.Controls;

/// <summary>
/// Automatic sign-in: the user signs in once while the cell watches ("Set up automatic sign-in"),
/// and from then on the cell fills and sends the same form whenever the site puts it in front of
/// the cell — after a restart, an expired session, a scheduled reload.
///
/// Recorded rather than configured: sign-in forms differ in every way that matters (a company
/// code before the ID, a picture for a button, a script that encrypts the password on click), and
/// watching the user is the one way to know which fields and which button. It also binds the
/// password to the origin the form was really on, which is what keeps it from being typed into
/// any other page — single sign-on pages on another host included.
///
/// The password is kept with DPAPI for the current Windows user (<see cref="Secrets"/>).
/// Failing safely matters more than succeeding: a wrong password retried by twenty cells after
/// every restart locks the account. So one cell signs in at a time per account
/// (<see cref="LoginGate"/>), a failure stops that account for 30 minutes, then an hour, and three
/// failures — or a sign-in that keeps coming back — stop it until the user acts.
/// </summary>
public sealed partial class CellHost
{
    /// <summary>
    /// The page side; needs <see cref="ViewHelperScript"/> before it for selectors and labels.
    /// <c>record</c> reports a sign-in as the user sends it — at the key press or the button press,
    /// before the page's own handler can encrypt or clear the password field. <c>match</c> tells
    /// the recorded form from any other password field on the site, <c>fill</c>/<c>submit</c> do
    /// the sign-in, <c>state</c> says whether a sign-in form is still on screen.
    /// </summary>
    private const string LoginHelperScript = """
        (function () {
          if (window.__gdLogin) return;
          var V = window.__gdView;
          var TEXT = 'input:not([type]),input[type=text],input[type=email],input[type=tel],input[type=number]';
          var PRESSABLE = 'button,a,input[type=submit],input[type=button],input[type=image],img,[role=button],[onclick]';
          var SUBMITISH = /log[\s_-]?[io]n|sign[\s_-]?[io]n|로그인|확인|접속|submit/i;
          function usable(el) {
            if (!el || el.disabled || el.readOnly || !V.shown(el)) return false;
            var cs = getComputedStyle(el);
            return cs.visibility !== 'hidden' && cs.display !== 'none';
          }
          function bySel(s) { try { return s ? document.querySelector(s) : null; } catch (e) { return null; } }
          function password(selector) {
            var exact = bySel(selector);
            if (exact && exact.type === 'password' && usable(exact)) return exact;
            var all = document.querySelectorAll('input[type=password]');
            for (var i = 0; i < all.length; i++) if (usable(all[i])) return all[i];
            return null;
          }
          function scope(pw) {
            return pw.form || pw.closest('fieldset,[role=form],[class*=login],[id*=login],[class*=Login],[id*=Login],' +
              '[class*=signin],[id*=signin]') || document.body;
          }
          // The text fields of the form that come before the password: the ID, and a company code
          // where there is one. Not a search box elsewhere on the page, nothing after the password.
          function before(pw) {
            var list = scope(pw).querySelectorAll(TEXT), out = [];
            for (var i = 0; i < list.length; i++)
              if (usable(list[i]) && (list[i].compareDocumentPosition(pw) & Node.DOCUMENT_POSITION_FOLLOWING)) out.push(list[i]);
            return out;
          }
          function describe(t) {
            return [t.id, typeof t.className === 'string' ? t.className : '', V.label(t), t.getAttribute('alt'),
              t.getAttribute('value'), t.getAttribute('src'), t.getAttribute('href'), t.getAttribute('onclick')].join(' ');
          }
          function submitLike(t) {
            return t.matches('button[type=submit],input[type=submit],input[type=image]') ||
              !!(t.form && t.matches('button:not([type])')) || SUBMITISH.test(describe(t));
          }
          function candidate(t) {
            var pw = password('');
            if (!pw || !pw.value) return;
            var fields = before(pw).filter(function (el) { return el.value; }).map(function (el) {
              return { sel: V.sel(el), name: el.getAttribute('name') || el.id || '', value: el.value };
            });
            var checks = Array.prototype.filter.call(scope(pw).querySelectorAll('input[type=checkbox]'), function (c) {
              return c.checked;
            }).map(function (c) { return V.sel(c); });
            try {
              chrome.webview.postMessage({
                gd: 'login', fields: fields, pwSel: V.sel(pw), pw: pw.value, checks: checks,
                submit: t ? V.sel(t) : '', submitText: t ? V.label(t) : '', path: location.pathname
              });
            } catch (e) { }
          }
          function record() {
            window.__gdLoginRec = true;
            if (window.__gdLoginHooked || window.top !== window) return;
            window.__gdLoginHooked = true;
            window.addEventListener('keydown', function (e) {
              if (!window.__gdLoginRec || !e.isTrusted || e.key !== 'Enter') return;
              if (e.target && e.target.matches && e.target.matches('input')) candidate(null);
            }, true);
            function press(e) {
              if (!window.__gdLoginRec || !e.isTrusted) return;
              var t = e.target && e.target.closest ? e.target.closest(PRESSABLE) : null;
              if (t && submitLike(t)) candidate(t);
            }
            window.addEventListener('pointerdown', press, true);
            // A button pressed from the keyboard sends no pointer events.
            window.addEventListener('click', function (e) { if (e.detail === 0) press(e); }, true);
          }
          function field(f, pw) {
            var el = bySel(f.Selector);
            if (el && el.type !== 'password' && usable(el)) return el;
            if (!f.Name) return null;
            var list = scope(pw).querySelectorAll(TEXT);
            for (var i = 0; i < list.length; i++)
              if ((list[i].getAttribute('name') === f.Name || list[i].id === f.Name) && usable(list[i])) return list[i];
            return null;
          }
          // Through the prototype's setter, so frameworks that track the value (React) see a change.
          function setValue(el, v) {
            var d = null;
            for (var p = Object.getPrototypeOf(el); p && !d; p = Object.getPrototypeOf(p)) d = Object.getOwnPropertyDescriptor(p, 'value');
            el.focus();
            if (d && d.set) d.set.call(el, v); else el.value = v;
            el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: v }));
            el.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: v.slice(-1) }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
          }
          function match(cfg) {
            var pw = password(cfg.PasswordSelector);
            if (!pw) return 'none';
            if (location.pathname === cfg.Path) return 'form';
            var exact = bySel(cfg.PasswordSelector) === pw;
            var fieldsOk = (cfg.Fields || []).every(function (f) { return !!field(f, pw); });
            return exact && fieldsOk ? 'form' : 'other';
          }
          function fill(cfg, secret) {
            var pw = password(cfg.PasswordSelector);
            if (!pw) return 'no-form';
            var fields = cfg.Fields || [], found = [], i;
            for (i = 0; i < fields.length; i++) found.push(field(fields[i], pw));
            // The page changed its markup: with a single field, the one right before the password is the ID.
            if (fields.length === 1 && !found[0]) { var b = before(pw); found[0] = b.length ? b[b.length - 1] : null; }
            for (i = 0; i < found.length; i++) if (!found[i]) return 'no-field';
            for (i = 0; i < found.length; i++) setValue(found[i], fields[i].Value);
            (cfg.Checks || []).forEach(function (s) {
              var c = bySel(s);
              if (c && c.type === 'checkbox' && !c.checked) c.click();
            });
            setValue(pw, secret);
            return 'filled';
          }
          function submit(cfg) {
            var pw = password(cfg.PasswordSelector);
            var t = bySel(cfg.Submit);
            if ((!t || !V.shown(t)) && cfg.SubmitText && pw) {
              var list = scope(pw).querySelectorAll(PRESSABLE);
              for (var i = 0; i < list.length; i++)
                if (V.label(list[i]) === cfg.SubmitText && V.shown(list[i])) { t = list[i]; break; }
            }
            if (cfg.Submit && t) { t.click(); return 'clicked'; }
            if (!pw) return 'no-form';
            pw.focus();
            return 'enter';
          }
          // Enter from script, for a page that did not hear the trusted one. Old pages test
          // event.keyCode, which a constructed KeyboardEvent leaves at 0, so it is put back.
          function enter(cfg) {
            var pw = password(cfg.PasswordSelector);
            if (!pw) return 'gone';
            function key(type) {
              var e = new KeyboardEvent(type, { bubbles: true, cancelable: true, key: 'Enter', code: 'Enter' });
              ['keyCode', 'which', 'charCode'].forEach(function (p) {
                var v = p === 'charCode' && type !== 'keypress' ? 0 : 13;
                try { Object.defineProperty(e, p, { get: function () { return v; } }); } catch (x) { }
              });
              return pw.dispatchEvent(e);
            }
            var down = key('keydown'), press = key('keypress');
            key('keyup');
            if (down && press && pw.form && document.contains(pw)) {
              if (pw.form.requestSubmit) pw.form.requestSubmit(); else pw.form.submit();
            }
            return 'pressed';
          }
          // What is on screen once a sign-in was sent. 'form': the recorded form; 'other': another
          // password field (a password change, a second step); 'moved': none in sight and the page is
          // at another address; 'hidden': one still in this page but out of sight — pages hide their
          // form while they check the password; 'none': no password field in the page at all.
          function state(cfg) {
            var m = match(cfg);
            if (m !== 'none') return m;
            if (location.pathname !== cfg.Path) return 'moved';
            return document.querySelector('input[type=password]') ? 'hidden' : 'none';
          }
          window.__gdLogin = { record: record, match: match, fill: fill, submit: submit, enter: enter, state: state };
        })();
        """;

    private static readonly TimeSpan LoginFormWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan LoginOutcomeTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Messages a page shows this soon after an automatic sign-in are answered for it.</summary>
    private static readonly TimeSpan LoginDialogWindow = TimeSpan.FromSeconds(45);
    /// <summary>Twenty cells of one account after a restart sign in one after another; the last waits a while.</summary>
    private static readonly TimeSpan SharedLoginWait = TimeSpan.FromMinutes(3);
    /// <summary>
    /// A cell back at the sign-in form this soon after its own sign-in counts that sign-in as
    /// failed: the page only looked signed in (an error page without a form), or the site let a
    /// sign-in elsewhere end this one. Either way, signing in again at once would only repeat it.
    /// </summary>
    private static readonly TimeSpan SignInHoldTime = TimeSpan.FromMinutes(10);

    private sealed record PendingLogin(AutoLogin Login, string Password, DateTime At, int NavCount);

    /// <summary>
    /// How many checks in a row, a second apart, must find the sign-in form gone before a sign-in
    /// counts as done; 0 when the state does not count. A new page or a new address without the
    /// form is clear enough. On the same page, a form that is only hidden proves nothing — pages
    /// hide theirs while they check the password, then show it again with "wrong password" — and
    /// one that was taken out of the page counts only after a longer wait.
    /// </summary>
    private static int ChecksToConfirm(string? state, bool navigated) => state switch
    {
        "moved" => 2,
        "none" => navigated ? 2 : 5,
        "hidden" => navigated ? 2 : 0,
        _ => 0,
    };

    // --- recording
    private bool _recordingLogin;
    private bool _loginRecordEnding;
    private int _loginRecordGen;
    private PendingLogin? _loginCandidate;
    private int _loginGoneStreak;
    /// <summary>The sign-in saved during the current recording, for the closing notice.</summary>
    private AutoLogin? _loginSaved;

    // --- replay
    private int _loginGen;
    private Task? _autoLoginTask;
    private bool _autoLoginIncomplete;
    /// <summary>An automatic sign-in was sent and waits for its answer; it judges the pages that follow.</summary>
    private bool _loginInFlight;
    private DateTime _loginDialogUntil = DateTime.MinValue;
    private DateTime _sharedLoginReloadUtc = DateTime.MinValue;
    /// <summary>When this cell's own last automatic sign-in went through.</summary>
    private DateTime _lastSignInUtc = DateTime.MinValue;
    private bool _loginFault;
    private string? _loginFaultReason;
    /// <summary>Main-document navigations started: tells "the sign-in page came back" from "nothing happened".</summary>
    private int _navCount;

    /// <summary>A sign-in recording ended; the ID it saved, or null when it saved none.</summary>
    public event Action<CellHost, string?>? LoginRecorded;

    /// <summary>
    /// This cell got past a sign-in page of the given origin — by itself or by the user's hand.
    /// Cells of the same profile share its cookies, so the wall sends the ones waiting on that
    /// site's sign-in page back to their pages (<see cref="FollowSignIn"/>).
    /// </summary>
    public event Action<CellHost, string>? SignedIn;

    /// <summary>
    /// Shows a page's alert/confirm/prompt to the user and says whether it was accepted. Only
    /// used by cells that sign in by themselves, whose default dialogs are off (see
    /// <see cref="SyncScriptDialogs"/>).
    /// </summary>
    public Func<CellHost, CoreWebView2ScriptDialogOpeningEventArgs, bool>? ScriptDialogHost { get; set; }

    public bool HasAutoLogin => Config.AutoLogin is not null;
    /// <summary>Automatic sign-in failed, is held back, or was stopped; the cell shows it on its label.</summary>
    public bool HasLoginFault => _loginFault || Config.AutoLogin is { Stopped: true };
    public bool IsRecordingLogin => _recordingLogin;
    /// <summary>The browser profile this cell's cookies live in; cells of one profile share a sign-in.</summary>
    public string ProfileKey => (Config.ProfileName ?? string.Empty).Trim();

    // ------------------------------------------------------------------ recording

    public bool BeginLoginRecording()
    {
        if (Config.Kind != CellKind.Browser || _web is null || !_webReady) return false;
        _loginRecordGen++;
        _recordingLogin = true;
        _loginRecordEnding = false;
        _loginCandidate = null;
        _loginGoneStreak = 0;
        _loginSaved = null;
        // No automatic sign-in while the user shows one.
        _loginGen++;
        HealthMonitor.Event($"Cell {Index + 1} recording sign-in · {Describe()}");
        InstallLoginRecorder();
        _ = WatchLoginRecordingAsync(_loginRecordGen);
        return true;
    }

    private void InstallLoginRecorder()
    {
        if (_web is null || !_webReady) return;
        try { _ = _web.CoreWebView2.ExecuteScriptAsync(ViewHelperScript + LoginHelperScript + ";window.__gdLogin.record();"); }
        catch { }
    }

    /// <summary>The page reported a sign-in being sent. It is kept once the form has gone.</summary>
    private void OnLoginMessage(JsonElement root, string source)
    {
        if (!_recordingLogin) return;
        string password = MessageString(root, "pw");
        string origin = OriginOf(source);
        if (password.Length == 0 || origin.Length == 0) return;

        var fields = new List<LoginField>();
        if (root.TryGetProperty("fields", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in list.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object || fields.Count >= 6) continue;
                fields.Add(new LoginField
                {
                    Selector = MessageString(f, "sel"),
                    Name = MessageString(f, "name"),
                    Value = MessageString(f, "value"),
                });
            }
        }

        var login = new AutoLogin
        {
            Origin = origin,
            Path = MessageString(root, "path"),
            Fields = fields,
            PasswordSelector = MessageString(root, "pwSel"),
            Checks = MessageList(root, "checks"),
            Submit = MessageString(root, "submit"),
            SubmitText = MessageString(root, "submitText"),
        };
        _loginCandidate = new PendingLogin(login, password, DateTime.UtcNow, _navCount);
        _loginGoneStreak = 0;
    }

    private async Task WatchLoginRecordingAsync(int gen)
    {
        while (gen == _loginRecordGen && _recordingLogin && !_loginRecordEnding)
        {
            await Task.Delay(1000).ConfigureAwait(true);
            if (_loginRecordEnding) return;
            await TryCommitLoginAsync(gen).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A reported sign-in is kept once the sign-in form has stayed gone for a few checks (see
    /// <see cref="ChecksToConfirm"/>), so a wrong password is never the one saved.
    /// </summary>
    private async Task TryCommitLoginAsync(int gen)
    {
        if (_loginCandidate is not { } pending || _web is null || !_webReady) return;
        if (DateTime.UtcNow - pending.At > TimeSpan.FromMinutes(2))
        {
            _loginCandidate = null;
            return;
        }
        if (_navigating) return;

        var web = _web;
        var state = await EvaluateAsync(web, LoginCall("state", pending.Login), userGesture: false).ConfigureAwait(true);
        if (gen != _loginRecordGen || web != _web || !ReferenceEquals(pending, _loginCandidate) || _navigating) return;
        int needed = ChecksToConfirm(state, _navCount != pending.NavCount);
        if (needed == 0)
        {
            _loginGoneStreak = 0;
            return;
        }
        if (++_loginGoneStreak < needed) return;

        _loginCandidate = null;
        _loginGoneStreak = 0;
        try
        {
            pending.Login.Password = Secrets.Protect(pending.Password);
        }
        catch (Exception ex)
        {
            HealthMonitor.Event($"Cell {Index + 1} sign-in could not be encrypted ({ex.GetType().Name}); not saved · {Describe()}");
            return;
        }

        // The user has just shown the password works: whatever stopped this account is over.
        LoginGate.Reset(LoginGate.KeyOf(pending.Login));
        AdoptAutoLogin(pending.Login);
        _loginSaved = pending.Login;
        HealthMonitor.Event($"Cell {Index + 1} sign-in recorded for {pending.Login.Origin} · {Describe()}");
    }

    private void EndLoginRecording()
    {
        if (!_recordingLogin || _loginRecordEnding) return;
        _loginRecordEnding = true;
        _ = FinishLoginRecordingAsync(_loginRecordGen);
    }

    private async Task FinishLoginRecordingAsync(int gen)
    {
        // Esc often follows the sign-in button by a moment; let the page land first. Always a
        // moment at least, so the notice comes after the wall's own "grid view" one, not under it.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        do
        {
            await Task.Delay(1000).ConfigureAwait(true);
            await TryCommitLoginAsync(gen).ConfigureAwait(true);
        }
        while (DateTime.UtcNow < until && gen == _loginRecordGen && _loginCandidate is not null);
        if (gen != _loginRecordGen || !_recordingLogin) return;

        _recordingLogin = false;
        _loginRecordEnding = false;
        _loginCandidate = null;
        try { if (_web is not null && _webReady) _ = _web.CoreWebView2.ExecuteScriptAsync("window.__gdLoginRec = false;"); }
        catch { }
        var saved = _loginSaved;
        _loginSaved = null;
        LoginRecorded?.Invoke(this, saved?.UserName);
    }

    /// <summary>
    /// Use this sign-in from now on — one recorded here, or one recorded in another cell for the
    /// same account, which replaces this cell's copy so a changed password is never tried again.
    /// </summary>
    public void AdoptAutoLogin(AutoLogin login)
    {
        Config.AutoLogin = login;
        LoginGate.Track(login);
        _loginGen++;
        _lastSignInUtc = DateTime.MinValue;
        SetLoginFault(false, null);
        SyncScriptDialogs();
        StateChanged?.Invoke(this);
        TitleChanged?.Invoke(this);
    }

    // ------------------------------------------------------------------ signing in

    private void LoginOnPageLoaded()
    {
        if (_recordingLogin)
        {
            InstallLoginRecorder();
            return;
        }
        // A sign-in in flight judges the pages that follow its submission itself.
        if (_loginInFlight) return;
        StartAutoLogin();
    }

    private void LoginOnPageResumed()
    {
        if (!_autoLoginIncomplete) return;
        _autoLoginIncomplete = false;
        StartAutoLogin();
    }

    private void StartAutoLogin()
    {
        if (Config.AutoLogin is not { } login || _recordingLogin || _web is null || !_webReady) return;
        LoginGate.Track(login);
        _autoLoginTask = AutoLoginAsync(++_loginGen);
    }

    private async Task AutoLoginAsync(int gen)
    {
        var web = _web;
        var login = Config.AutoLogin;
        if (web is null || login is null) return;
        string origin;
        try { origin = OriginOf(web.CoreWebView2.Source); }
        catch { return; }
        if (!string.Equals(origin, login.Origin, StringComparison.OrdinalIgnoreCase)) return;

        int navAtStart = _navCount;
        bool Current() => gen == _loginGen && web == _web && !web.IsDisposed && ReferenceEquals(login, Config.AutoLogin);
        // Until something is sent, any new page load starts over on its own.
        bool SamePage() => Current() && _navCount == navAtStart;

        // Is the recorded form on screen? Pages draw it from script, so look for a while.
        string? found = null;
        var until = DateTime.UtcNow + LoginFormWait;
        while (true)
        {
            if (!SamePage()) return;
            // A sleeping page runs no script; try again when it wakes.
            if (_suspended)
            {
                _autoLoginIncomplete = true;
                return;
            }
            found = await EvaluateAsync(web, LoginCall("match", login), userGesture: false).ConfigureAwait(true);
            if (found == "form" || DateTime.UtcNow >= until) break;
            await Task.Delay(500).ConfigureAwait(true);
        }
        if (found != "form" || !SamePage()) return;

        // Somebody working in this cell signs in themselves; typing over them would be worse.
        if (_takingInput && NativeMethods.IdleTime() < PresentWindow) return;

        var key = LoginGate.KeyOf(login);
        if (DateTime.UtcNow - _lastSignInUtc < SignInHoldTime)
        {
            var minutes = (int)(DateTime.UtcNow - _lastSignInUtc).TotalMinutes;
            _lastSignInUtc = DateTime.MinValue;
            HealthMonitor.Event($"Cell {Index + 1} back at the sign-in form {minutes} min after signing in; counted as a failed sign-in · {Describe()}");
            if (LoginGate.Fail(key)) StateChanged?.Invoke(this);
        }

        // Another cell is signing in to the same account. In the same profile its cookies will be
        // this cell's too; either way, never send the same password twice at once.
        var waitUntil = DateTime.UtcNow + SharedLoginWait;
        while (LoginGate.IsBusy(key) && DateTime.UtcNow < waitUntil)
        {
            await Task.Delay(1000).ConfigureAwait(true);
            if (!SamePage()) return;
        }
        if (LoginGate.IsBusy(key)) return;

        bool wasStopped = login.Stopped;
        var refusal = LoginGate.Refusal(key, login);
        if (login.Stopped != wasStopped) StateChanged?.Invoke(this);
        if (refusal is not null)
        {
            SetLoginFault(true, $"auto sign-in held back: {refusal}");
            return;
        }
        if (LoginGate.SucceededRecently(key, ProfileKey, TimeSpan.FromSeconds(90))
            && DateTime.UtcNow - _sharedLoginReloadUtc > TimeSpan.FromMinutes(3))
        {
            _sharedLoginReloadUtc = DateTime.UtcNow;
            HealthMonitor.Event($"Cell {Index + 1} another cell just signed in to the same account · reloading · {Describe()}");
            try { web.CoreWebView2.Reload(); }
            catch { }
            return;
        }

        var password = Secrets.Unprotect(login.Password);
        if (password is null)
        {
            SetLoginFault(true, "auto sign-in: the stored password cannot be read by this Windows user on this PC; set it up again");
            return;
        }

        bool? outcome = null;
        LoginGate.Begin(key);
        _loginInFlight = true;
        try
        {
            // Before the fill: ticking "remember me" can already raise a message on some pages.
            _loginDialogUntil = DateTime.UtcNow + LoginDialogWindow;
            int navBefore = _navCount;
            var filled = await EvaluateAsync(web, LoginCall("fill", login, password), userGesture: true).ConfigureAwait(true);
            if (!SamePage()) return;
            if (filled is null)
            {
                HealthMonitor.Event($"Cell {Index + 1} auto sign-in: the page did not answer; the next load tries again · {Describe()}");
                return;
            }
            if (filled != "filled")
            {
                // Nothing was sent, so the account is safe; but the recording no longer fits the page.
                SetLoginFault(true, $"auto sign-in: the sign-in form is not as recorded ({filled}); set it up again");
                return;
            }
            var how = await EvaluateAsync(web, LoginCall("submit", login), userGesture: true).ConfigureAwait(true);
            if (!Current()) return;
            if (how == "enter") await PressEnterAsync(web).ConfigureAwait(true);
            HealthMonitor.Event($"Cell {Index + 1} auto sign-in sent ({how ?? "no answer"}) · {Describe()}");
            outcome = await AwaitLoginOutcomeAsync(web, login, navBefore, how == "enter", Current).ConfigureAwait(true);
        }
        finally
        {
            _loginInFlight = false;
            LoginGate.End(key, outcome == true, ProfileKey);
        }

        if (outcome == true)
        {
            _lastSignInUtc = DateTime.UtcNow;
            HealthMonitor.Event($"Cell {Index + 1} auto sign-in succeeded · {Describe()}");
            SetLoginFault(false, null);
            SignedIn?.Invoke(this, login.Origin);
        }
        else if (outcome == false)
        {
            if (LoginGate.Fail(key)) StateChanged?.Invoke(this);
            SetLoginFault(true, "auto sign-in failed: the sign-in form came back");
        }
        else if (_suspended && Current())
        {
            // Put to sleep before the answer: look again when it wakes.
            _autoLoginIncomplete = true;
        }
    }

    /// <summary>
    /// Signed in once the form stays gone (see <see cref="ChecksToConfirm"/>) and the cell has
    /// gone back to the page it was sent away from — the real test, since a page that only looked
    /// signed in sends it straight back here. Refused once the recorded form is back after a page
    /// load, or after the page hid it, or is still there when time is up. Null when the answer is
    /// unknown — the cell went away or was put to sleep, or some other password form came up (a
    /// password change, a second step) — which counts neither way.
    /// </summary>
    private async Task<bool?> AwaitLoginOutcomeAsync(WebView2 web, AutoLogin login, int navBefore, bool pressedEnter, Func<bool> current)
    {
        var start = DateTime.UtcNow;
        bool nudged = !pressedEnter;
        bool wentAway = false;
        int gone = 0, back = 0;
        bool goneEnough = false;
        string? last = null;
        while (DateTime.UtcNow - start < LoginOutcomeTimeout)
        {
            await Task.Delay(1000).ConfigureAwait(true);
            if (!current() || _suspended) return null;
            if (_navigating)
            {
                gone = 0;
                back = 0;
                continue;
            }
            last = await EvaluateAsync(web, LoginCall("state", login), userGesture: false).ConfigureAwait(true);
            if (!current() || _suspended) return null;
            if (_navigating) continue;

            bool navigated = _navCount != navBefore;
            int needed = ChecksToConfirm(last, navigated);
            if (needed > 0)
            {
                wentAway = true;
                back = 0;
                goneEnough = ++gone >= needed;
                // Still to go back to the page it was sent away from: wait for that page.
                if (goneEnough && _returnTo is null) return true;
                continue;
            }
            gone = 0;
            goneEnough = false;
            if (last == "hidden")
            {
                wentAway = true;
                continue;
            }
            if (last != "form") continue;
            // Twice, a second apart: a page between two loads can show its old form for a moment.
            if ((navigated || wentAway) && ++back >= 2) return false;
            // Nothing happened: a view that is not on screen may not have heard the trusted Enter.
            if (!navigated && !wentAway && !nudged && DateTime.UtcNow - start > TimeSpan.FromSeconds(4))
            {
                nudged = true;
                await EvaluateAsync(web, LoginCall("enter", login), userGesture: true).ConfigureAwait(true);
            }
        }
        if (goneEnough) return true;
        return last == "form" ? false : null;
    }

    /// <summary>A real Enter key on the focused password field: implicit form submission and all.</summary>
    private static async Task PressEnterAsync(WebView2 web)
    {
        try
        {
            var core = web.CoreWebView2;
            var down = core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                """{"type":"keyDown","key":"Enter","code":"Enter","windowsVirtualKeyCode":13,"nativeVirtualKeyCode":13,"text":"\r","unmodifiedText":"\r"}""");
            await Task.WhenAny(down, Task.Delay(5000)).ConfigureAwait(true);
            var up = core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                """{"type":"keyUp","key":"Enter","code":"Enter","windowsVirtualKeyCode":13,"nativeVirtualKeyCode":13}""");
            await Task.WhenAny(up, Task.Delay(5000)).ConfigureAwait(true);
        }
        catch { }
    }

    /// <summary>A call into the page helper. The recorded form goes along; the stored password only to "fill".</summary>
    private static string LoginCall(string function, AutoLogin login, string? secret = null)
    {
        var form = JsonSerializer.Serialize(new
        {
            login.Path,
            login.Fields,
            login.PasswordSelector,
            login.Checks,
            login.Submit,
            login.SubmitText,
        });
        var args = secret is null ? form : form + "," + JsonSerializer.Serialize(secret);
        return ViewHelperScript + LoginHelperScript + ";window.__gdLogin." + function + "(" + args + ");";
    }

    private void SetLoginFault(bool fault, string? reason)
    {
        // Logged when it changes, not on every reload of a page that is being held back.
        if (reason is not null && reason != _loginFaultReason)
            HealthMonitor.Event($"Cell {Index + 1} {reason} · {Describe()}");
        _loginFaultReason = fault ? reason : null;
        bool before = HasLoginFault;
        _loginFault = fault;
        if (HasLoginFault != before) TitleChanged?.Invoke(this);
    }

    /// <summary>
    /// A cell of the same profile just got past the sign-in page of <paramref name="signInOrigin"/>,
    /// so this one has its cookies too. If this cell was sent to that site's sign-in page and is
    /// waiting there, it goes back to what it was showing instead of signing in again — which is
    /// how one sign-in, automatic or by hand, brings back every cell of the site after a restart.
    /// </summary>
    public void FollowSignIn(string signInOrigin)
    {
        if (_returnTo is not { } target || _web is null || !_webReady || _loginInFlight || _recordingLogin) return;
        if (!string.Equals(_returnFrom, signInOrigin, StringComparison.OrdinalIgnoreCase)) return;
        // Somebody is signing in here by hand right now; leave them to it.
        if (_takingInput && NativeMethods.IdleTime() < PresentWindow) return;

        _returnTo = null;
        // Its own sign-in, if one was about to start, is not needed any more.
        _loginGen++;
        HealthMonitor.Event($"Cell {Index + 1} another cell signed in · returning to the original page · {Describe()}");
        if (!Visible)
        {
            // Asleep behind a zoom: go there when it is back in view.
            _reloadTo = target;
            _needsReload = true;
            return;
        }
        if (_stillWanted)
        {
            // Behind its picture, like a refresh, and pictured again once there.
            _reloadTo = target;
            _ = RefreshStillAsync(reload: true, settleMs: 4000);
            return;
        }
        Navigate(target);
    }

    /// <summary>Forget the failures held against this cell's account and try again now.</summary>
    public void RetryAutoLogin()
    {
        if (Config.AutoLogin is not { } login) return;
        LoginGate.Track(login);
        LoginGate.Reset(LoginGate.KeyOf(login));
        _lastSignInUtc = DateTime.MinValue;
        SetLoginFault(false, null);
        StateChanged?.Invoke(this);
        TitleChanged?.Invoke(this);
        HealthMonitor.Event($"Cell {Index + 1} auto sign-in retried by the user · {Describe()}");
        Reload();
    }

    public void ClearAutoLogin()
    {
        if (Config.AutoLogin is null) return;
        Config.AutoLogin = null;
        _loginGen++;
        _lastSignInUtc = DateTime.MinValue;
        SetLoginFault(false, null);
        SyncScriptDialogs();
        StateChanged?.Invoke(this);
        TitleChanged?.Invoke(this);
        HealthMonitor.Event($"Cell {Index + 1} auto sign-in removed · {Describe()}");
    }

    private void ResetLoginState()
    {
        _loginRecordGen++;
        _recordingLogin = false;
        _loginRecordEnding = false;
        _loginCandidate = null;
        _loginSaved = null;
        _loginGen++;
        _autoLoginTask = null;
        _autoLoginIncomplete = false;
        _loginDialogUntil = DateTime.MinValue;
        _lastSignInUtc = DateTime.MinValue;
        _loginFaultReason = null;
        _loginFault = false;
    }

    // ------------------------------------------------------------------ page dialogs

    /// <summary>
    /// A cell that signs in by itself answers the page's messages itself while it does: "wrong
    /// password", or "already signed in elsewhere — continue?", would otherwise sit on an
    /// unattended wall waiting for a click. That needs the default dialogs off, which takes effect
    /// from the next page load; the rest of the time the wall shows them as they would be shown.
    /// </summary>
    private void SyncScriptDialogs()
    {
        if (_web is null || !_webReady) return;
        try { _web.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = Config.AutoLogin is null; }
        catch { }
    }

    private void OnScriptDialog(CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        if (_loginInFlight || DateTime.UtcNow < _loginDialogUntil)
        {
            string text = (e.Message ?? string.Empty).ReplaceLineEndings(" ").Trim();
            if (text.Length > 120) text = text[..120] + "…";
            // OK lets the sign-in through ("end the other session and continue?"), except where
            // OK leads somewhere else — "change your password now?" is answered "not now".
            bool accept = e.Kind switch
            {
                CoreWebView2ScriptDialogKind.Prompt => false,
                CoreWebView2ScriptDialogKind.Confirm => !System.Text.RegularExpressions.Regex.IsMatch(
                    text, "변경|바꾸|업데이트|change|update", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                _ => true,
            };
            // The log is the user's own, but an ID has no business in it.
            if (Config.AutoLogin?.UserName is { Length: > 0 } user)
                text = text.Replace(user, "***", StringComparison.OrdinalIgnoreCase);
            HealthMonitor.Event($"Cell {Index + 1} auto sign-in: the page said \"{text}\" ({e.Kind}) · answered {(accept ? "OK" : "Cancel")} · {Describe()}");
            if (accept) e.Accept();
            return;
        }

        // "Leave this page?" on a cell nobody is working in would only hold up a reload that the
        // wall itself started. (The page can ask at all because automatic sign-in clicks with a
        // user gesture.)
        if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload && !_takingInput)
        {
            e.Accept();
            return;
        }

        if (ScriptDialogHost is not { } host || IsDisposed || !IsHandleCreated)
        {
            if (e.Kind == CoreWebView2ScriptDialogKind.Alert) e.Accept();
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            BeginInvoke(() =>
            {
                try { if (host(this, e)) e.Accept(); }
                catch { }
                finally { deferral.Complete(); }
            });
        }
        catch
        {
            deferral.Complete();
        }
    }

    // ------------------------------------------------------------------ one sign-in at a time

    /// <summary>
    /// Sign-in attempts per account (origin and ID), shared by every cell whatever its profile.
    /// Touched only on the UI thread. What it protects is the account: directories lock one after
    /// a handful of wrong passwords. So one cell signs in at a time; a failure — the form coming
    /// back, or a sign-in that did not hold — holds the account back for half an hour; and two
    /// within twelve hours stop it until the user steps in. A stop is written on the records
    /// themselves (<see cref="AutoLogin.Stopped"/>), so a restarted wall does not try the same
    /// password again; a success does not wipe failures, or a sign-in that keeps being undone
    /// would retry forever.
    /// </summary>
    private static class LoginGate
    {
        private sealed class Entry
        {
            public bool Busy;
            public DateTime BusySince;
            public bool Stopped;
            public DateTime LastSuccess;
            public string LastSuccessProfile = string.Empty;
            public readonly List<DateTime> Failures = new();
            /// <summary>Every cell's copy of this account seen in this run; a stop is written to all of them.</summary>
            public readonly HashSet<AutoLogin> Records = new(ReferenceEqualityComparer.Instance);
        }

        private const int MaxFailures = 2;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromHours(12);
        private static readonly TimeSpan Backoff = TimeSpan.FromMinutes(30);
        private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

        public static string KeyOf(AutoLogin login) => login.Origin + "\n" + login.UserName;

        private static Entry Get(string key)
        {
            if (!Entries.TryGetValue(key, out var e)) Entries[key] = e = new Entry();
            return e;
        }

        /// <summary>A record stopped in an earlier run stops its account for every cell in this one.</summary>
        public static void Track(AutoLogin login)
        {
            var e = Get(KeyOf(login));
            e.Records.Add(login);
            if (login.Stopped) e.Stopped = true;
        }

        public static bool IsBusy(string key)
        {
            var e = Get(key);
            // A cell that went away mid-attempt must not hold the account forever.
            if (e.Busy && DateTime.UtcNow - e.BusySince > TimeSpan.FromMinutes(2)) e.Busy = false;
            return e.Busy;
        }

        /// <summary>Why no attempt may be made now, or null. A refused record learns of a stop.</summary>
        public static string? Refusal(string key, AutoLogin login)
        {
            var e = Get(key);
            if (e.Stopped)
            {
                login.Stopped = true;
                return "stopped after repeated failures, until the user retries or sets it up again";
            }
            var now = DateTime.UtcNow;
            e.Failures.RemoveAll(t => now - t > FailureWindow);
            if (e.Failures.Count > 0 && now - e.Failures[^1] < Backoff)
                return $"waiting after a failed sign-in (next try after {(e.Failures[^1] + Backoff).ToLocalTime():HH:mm})";
            return null;
        }

        public static bool SucceededRecently(string key, string profile, TimeSpan span)
        {
            var e = Get(key);
            return DateTime.UtcNow - e.LastSuccess < span
                && string.Equals(e.LastSuccessProfile, profile, StringComparison.OrdinalIgnoreCase);
        }

        public static void Begin(string key)
        {
            var e = Get(key);
            e.Busy = true;
            e.BusySince = DateTime.UtcNow;
        }

        public static void End(string key, bool success, string profile)
        {
            var e = Get(key);
            e.Busy = false;
            if (!success) return;
            e.LastSuccess = DateTime.UtcNow;
            e.LastSuccessProfile = profile;
        }

        /// <summary>Count a failure. True when it stopped the account: the records changed and want saving.</summary>
        public static bool Fail(string key)
        {
            var e = Get(key);
            var now = DateTime.UtcNow;
            e.Failures.RemoveAll(t => now - t > FailureWindow);
            e.Failures.Add(now);
            if (e.Stopped || e.Failures.Count < MaxFailures) return false;
            e.Stopped = true;
            foreach (var record in e.Records) record.Stopped = true;
            return true;
        }

        /// <summary>The user stepped in: forget this account's failures and stop.</summary>
        public static void Reset(string key)
        {
            var e = Get(key);
            e.Failures.Clear();
            e.Stopped = false;
            foreach (var record in e.Records) record.Stopped = false;
        }
    }
}
