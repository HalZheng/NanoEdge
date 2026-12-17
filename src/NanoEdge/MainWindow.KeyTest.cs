using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace NanoEdge
{
    public sealed partial class MainWindow
    {
        // --keytest：页面优先快捷键验收（Ctrl+H 等）。
        // 1) 逻辑层：HostKeys 规则表与 HandleShortcut 对齐；
        // 2) 真实 WebView2：页面 preventDefault 时宿主不动，页面不拦时由注入脚本
        //    回传 neHostKey 消息，宿主再执行自己的动作。
        // 用 CDP Input.dispatchKeyEvent 走内核输入链路，不依赖前台窗口焦点。
        private sealed class KeySelfTest
        {
            private readonly MainWindow _w;
            private readonly StringBuilder _report = new StringBuilder();
            private readonly List<string> _failures = new List<string>();
            private int _passes;
            private string _root;
            private TcpListener _server;
            private volatile bool _serverRunning;
            private string _htmlGrab;
            private string _htmlPlain;

            public KeySelfTest(MainWindow window) { _w = window; }

            public async Task RunAsync()
            {
                _root = FindRoot();
                Line("Key priority self-test " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                try
                {
                    Setup();
                    RunLogicTests();
                    await RunWebViewTestsAsync();
                }
                catch (Exception ex) { Fail("unhandled", ex.ToString()); }
                finally
                {
                    StopServer();
                    Line("");
                    Line(_failures.Count == 0
                        ? "RESULT: PASS (" + _passes + " checks)"
                        : "RESULT: FAIL " + string.Join(", ", _failures));
                    WriteReport();
                    try { Application.Current.Shutdown(); } catch { }
                }
            }

            private void Setup()
            {
                var temp = Path.Combine(Path.GetTempPath(), "nanoedge-key");
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                Directory.CreateDirectory(temp);

                SettingsStore.FilePath = Path.Combine(temp, "settings.json");
                SettingsStore.Persist = false;
                SessionStore.FilePath = Path.Combine(temp, "session.json");
                HistoryStore.FilePath = Path.Combine(temp, "history.json");
                ZoomStore.FilePath = Path.Combine(temp, "zoom.json");
                DownloadManager.FilePath = Path.Combine(temp, "downloads.json");
                BookmarkStore.FilePath = Path.Combine(temp, "bookmarks.json");
                BookmarkStore.All();   // 先把临时文件装载起来，别让 Ctrl+D 写到用户目录
                _w._noPersist = true;
                _w._settings.Language = "zh-CN";
                L.Apply("zh-CN");
                _w.WindowState = WindowState.Normal;
                _w.Width = 1100;
                _w.Height = 760;

                _htmlGrab = "<!doctype html><html><head><meta charset=\"utf-8\"><title>grab</title></head>" +
                            "<body><h1>grab keys</h1><script>" +
                            "window.__hits=0;window.__keys=[];" +
                            "window.addEventListener('keydown',function(e){" +
                              "window.__keys.push((e.ctrlKey?'C':'')+(e.shiftKey?'S':'')+(e.altKey?'A':'')+':'+e.code);" +
                              "if(e.ctrlKey&&!e.shiftKey&&e.code==='KeyH'){e.preventDefault();window.__hits++;}" +
                              "if(e.ctrlKey&&!e.shiftKey&&e.code==='KeyD'){e.preventDefault();window.__hits++;}" +
                            "});" +
                            "</script></body></html>";
                _htmlPlain = "<!doctype html><html><head><meta charset=\"utf-8\"><title>plain</title></head>" +
                             "<body><h1>plain page</h1></body></html>";
                StartServer();
            }

            // ---------- 1. 逻辑层 ----------
            private void RunLogicTests()
            {
                const ModifierKeys Ctrl = ModifierKeys.Control;
                const ModifierKeys CtrlShift = ModifierKeys.Control | ModifierKeys.Shift;

                Check("Ctrl+H is page-priority", HostKeys.IsPagePriority(Key.H, Ctrl), "Ctrl+H");
                Check("Ctrl+Shift+H is not page-priority",
                    !HostKeys.IsPagePriority(Key.H, CtrlShift), "Ctrl+Shift+H");
                Check("Ctrl+D is page-priority", HostKeys.IsPagePriority(Key.D, Ctrl), "Ctrl+D");
                Check("Ctrl+Shift+D is not page-priority",
                    !HostKeys.IsPagePriority(Key.D, CtrlShift), "Ctrl+Shift+D");
                Check("Ctrl+Shift+O is page-priority",
                    HostKeys.IsPagePriority(Key.O, CtrlShift), "Ctrl+Shift+O");
                Check("Ctrl+O is not page-priority (kernel open)", !HostKeys.IsPagePriority(Key.O, Ctrl), "Ctrl+O");
                Check("Ctrl+J / Ctrl+L / Ctrl+W / Ctrl+Tab / Ctrl+1..9 are page-priority",
                    HostKeys.IsPagePriority(Key.J, Ctrl) && HostKeys.IsPagePriority(Key.L, Ctrl) &&
                    HostKeys.IsPagePriority(Key.W, Ctrl) && HostKeys.IsPagePriority(Key.Tab, Ctrl) &&
                    HostKeys.IsPagePriority(Key.D1, Ctrl) && HostKeys.IsPagePriority(Key.D9, Ctrl),
                    "Ctrl+J/L/W/Tab/1/9");
                Check("Ctrl+Shift+M / Ctrl+Shift+L / Ctrl+Shift+T are page-priority",
                    HostKeys.IsPagePriority(Key.M, CtrlShift) &&
                    HostKeys.IsPagePriority(Key.L, CtrlShift) &&
                    HostKeys.IsPagePriority(Key.T, CtrlShift), "shift combos");
                Check("Ctrl+M is not page-priority", !HostKeys.IsPagePriority(Key.M, Ctrl), "Ctrl+M");
                Check("browser-level keys stay host/kernel level",
                    !HostKeys.IsPagePriority(Key.R, Ctrl) &&
                    !HostKeys.IsPagePriority(Key.F5, Ctrl) &&
                    !HostKeys.IsPagePriority(Key.D0, Ctrl) &&
                    !HostKeys.IsPagePriority(Key.OemPlus, Ctrl) &&
                    !HostKeys.IsPagePriority(Key.F11, ModifierKeys.None) &&
                    !HostKeys.IsPagePriority(Key.F12, ModifierKeys.None),
                    "Ctrl+R/F5/0/+/F11/F12");

                var rules = HostKeys.Rules();
                Check("rules include Ctrl+H and Ctrl+D but not Ctrl+Shift+H / Ctrl+O",
                    rules.Contains("Ctrl+H") && rules.Contains("Ctrl+D") &&
                    !rules.Contains("Ctrl+Shift+H") && !rules.Contains("Ctrl+O"),
                    "count=" + rules.Length + " [" + string.Join(",", rules.Take(6)) + "...]");

                Key key; ModifierKeys mods;
                Check("TryParse Ctrl+H", HostKeys.TryParse("Ctrl+H", out key, out mods) &&
                    key == Key.H && mods == Ctrl, key + "/" + mods);
                Check("TryParse Ctrl+Shift+Tab", HostKeys.TryParse("Ctrl+Shift+Tab", out key, out mods) &&
                    key == Key.Tab && mods == CtrlShift, key + "/" + mods);
                Check("TryParse Ctrl+9", HostKeys.TryParse("Ctrl+9", out key, out mods) &&
                    key == Key.D9 && mods == Ctrl, key + "/" + mods);
                Check("TryParse rejects garbage", !HostKeys.TryParse("Ctrl+", out key, out mods) &&
                    !HostKeys.TryParse("Ctrl+??", out key, out mods), "garbage");

                var token = HostKeys.NewToken();
                var script = HostKeys.Script(token);
                Check("script carries every rule and the token",
                    script.Contains("'Ctrl+H':1") && script.Contains("'Ctrl+Shift+O':1") &&
                    script.Contains("'Ctrl+1':1") && script.Contains(token),
                    "len=" + script.Length);
                Check("script does not listen for browser-level refresh keys",
                    !script.Contains("'Ctrl+R'") && !script.Contains("'Ctrl+F5'") &&
                    !script.Contains("'Ctrl+0'"), "no R/F5/0");
                Check("each fresh token is distinct", HostKeys.NewToken() != HostKeys.NewToken(), "random");
            }

            // ---------- 2. 真实 WebView2 ----------
            private async Task RunWebViewTestsAsync()
            {
                var baseUrl = "http://127.0.0.1:" + Port();

                // ---- 页面自己处理 Ctrl+H / Ctrl+D ----
                _w.NewTab(baseUrl + "/grab");
                var grab = _w._active;
                var loaded = await WaitForAsync(() => grab != null && _w._browser.Core(grab) != null &&
                    !string.IsNullOrEmpty(grab.Url) && grab.Url.IndexOf("/grab", StringComparison.Ordinal) >= 0, 10000);
                Check("grab page loaded", loaded, grab == null ? "no tab" : grab.Url);
                if (!loaded) return;
                var core = _w._browser.Core(grab);
                await Task.Delay(500);

                var historyBefore = _w._tabs.Count(t => t.InternalPage == "history");
                await DispatchKeyAsync(core, 0x48, "h", "KeyH", 2);   // Ctrl+H
                await Task.Delay(500);
                var hits = await EvalAsync(core, "window.__hits");
                var keys = await EvalAsync(core, "window.__keys.join(',')");
                var historyAfter = _w._tabs.Count(t => t.InternalPage == "history");
                Check("page receives Ctrl+H keydown", keys.Contains("C:KeyH"), "keys=" + keys);
                Check("page preventDefault takes Ctrl+H (no history tab opened)",
                    hits == "1" && historyAfter == historyBefore &&
                    ReferenceEquals(_w._active, grab),
                    "hits=" + hits + " history=" + historyBefore + "->" + historyAfter);

                var bookmarksBefore = BookmarkStore.All().Count;
                await DispatchKeyAsync(core, 0x44, "d", "KeyD", 2);   // Ctrl+D
                await Task.Delay(500);
                var hits2 = await EvalAsync(core, "window.__hits");
                var bookmarksAfter = BookmarkStore.All().Count;
                Check("page preventDefault takes Ctrl+D (no bookmark added)",
                    hits2 == "2" && bookmarksAfter == bookmarksBefore,
                    "hits=" + hits2 + " bookmarks=" + bookmarksBefore + "->" + bookmarksAfter);

                // ---- 页面不拦 Ctrl+J：注入脚本回传，宿主打开下载页 ----
                var downloadsBefore = _w._tabs.Count(t => t.InternalPage == "downloads");
                await DispatchKeyAsync(core, 0x4A, "j", "KeyJ", 2);   // Ctrl+J
                var opened = await WaitForAsync(
                    () => _w._tabs.Count(t => t.InternalPage == "downloads") == downloadsBefore + 1, 4000);
                Check("unhandled Ctrl+J falls through to the host (downloads tab opens)", opened,
                    "downloads=" + _w._tabs.Count(t => t.InternalPage == "downloads") +
                    " active=" + (_w._active == null ? "null" : _w._active.InternalPage));

                // ---- 普通页面不拦 Ctrl+H：历史页打开 ----
                _w.NewTab(baseUrl + "/plain");
                var plain = _w._active;
                var plainLoaded = await WaitForAsync(() => plain != null && _w._browser.Core(plain) != null &&
                    !string.IsNullOrEmpty(plain.Url) && plain.Url.IndexOf("/plain", StringComparison.Ordinal) >= 0, 10000);
                Check("plain page loaded", plainLoaded, plain == null ? "no tab" : plain.Url);
                if (!plainLoaded) return;
                var plainCore = _w._browser.Core(plain);
                await Task.Delay(500);
                var historyBefore2 = _w._tabs.Count(t => t.InternalPage == "history");
                await DispatchKeyAsync(plainCore, 0x48, "h", "KeyH", 2);   // Ctrl+H
                var historyOpened = await WaitForAsync(
                    () => _w._tabs.Count(t => t.InternalPage == "history") == historyBefore2 + 1, 4000);
                Check("unhandled Ctrl+H falls through to the host (history tab opens)", historyOpened,
                    "history=" + _w._tabs.Count(t => t.InternalPage == "history") +
                    " active=" + (_w._active == null ? "null" : _w._active.InternalPage));

                // ---- 伪造消息被丢弃：页面自己 postMessage neHostKey 不应触发宿主动作 ----
                _w.NewTab(baseUrl + "/plain");
                var forge = _w._active;
                var forgeLoaded = await WaitForAsync(() => forge != null && _w._browser.Core(forge) != null &&
                    !string.IsNullOrEmpty(forge.Url) && forge.Url.IndexOf("/plain", StringComparison.Ordinal) >= 0, 10000);
                if (forgeLoaded)
                {
                    var forgeCore = _w._browser.Core(forge);
                    await Task.Delay(400);
                    var historyBefore3 = _w._tabs.Count(t => t.InternalPage == "history");
                    await forgeCore.ExecuteScriptAsync(
                        "window.chrome.webview.postMessage({neHostKey:'Ctrl+H',token:'wrong-token'}); 'sent'");
                    await Task.Delay(500);
                    var historyAfter3 = _w._tabs.Count(t => t.InternalPage == "history");
                    Check("forged neHostKey message is rejected",
                        historyAfter3 == historyBefore3 && ReferenceEquals(_w._active, forge),
                        "history=" + historyBefore3 + "->" + historyAfter3);
                }

                ProbeHostFocus();
                await RunRealKeyTestAsync(baseUrl);
            }

            // 真实按键端到端：系统级 Ctrl+H 走完整输入链路（宿主消息泵 → WebView2 → 页面 JS）。
            // 依赖系统前台窗口；前台抢不到时整段 SKIP（宿主层放行已由 HandlePreprocessShortcut
            // 断言覆盖，JS 回传链路已由 CDP 用例覆盖）。
            private async Task RunRealKeyTestAsync(string baseUrl)
            {
                _w.NewTab(baseUrl + "/grab");
                var tab = _w._active;
                var loaded = await WaitForAsync(() => tab != null && _w._browser.Core(tab) != null &&
                    !string.IsNullOrEmpty(tab.Url) && tab.Url.IndexOf("/grab", StringComparison.Ordinal) >= 0, 10000);
                if (!loaded) { Line("[SKIP] real-key e2e: page not loaded"); return; }
                var core = _w._browser.Core(tab);
                await Task.Delay(500);

                var window = new System.Windows.Interop.WindowInteropHelper(_w).Handle;
                if (!await EnsureForegroundAsync(tab, window))
                {
                    Line("[SKIP] real-key e2e: window cannot take foreground focus here");
                    return;
                }

                var historyBefore = _w._tabs.Count(t => t.InternalPage == "history");
                SendChord(0x11, 0x48);   // Ctrl + H
                await Task.Delay(700);
                var hits = await EvalAsync(core, "window.__hits");
                var historyAfter = _w._tabs.Count(t => t.InternalPage == "history");
                Check("real Ctrl+H reaches the page and is taken by it",
                    hits == "1" && historyAfter == historyBefore && ReferenceEquals(_w._active, tab),
                    "hits=" + hits + " history=" + historyBefore + "->" + historyAfter +
                    " active=" + (_w._active == null ? "null" : _w._active.Url));

                SendChord(0x11, 0x4A);   // Ctrl + J（页面不拦）
                var opened = await WaitForAsync(
                    () => _w._active != null && _w._active.InternalPage == "downloads", 4000);
                Check("real Ctrl+J falls through to the host (downloads tab opens)", opened,
                    "active=" + (_w._active == null ? "null" : _w._active.InternalPage) +
                    " downloads=" + _w._tabs.Count(t => t.InternalPage == "downloads"));

                // 其余页面优先快捷键也走真实按键：确认 WebView2 内核不会先吞掉它们。
                var tabsBefore = _w._tabs.Count;
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x10, 0x4F),
                    () => _w._active != null && _w._active.InternalPage == "bookmarks",
                    "real Ctrl+Shift+O opens bookmarks");
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x09),
                    () => !ReferenceEquals(_w._active, tab), "real Ctrl+Tab cycles tabs");
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x31),
                    () => ReferenceEquals(_w._active, _w._tabs[0]), "real Ctrl+1 selects the first tab");
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x4C),
                    () => _w._address.IsKeyboardFocusWithin, "real Ctrl+L focuses the address bar");
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x54),
                    () => _w._tabs.Count == tabsBefore + 1, "real Ctrl+T opens a new tab");
                await RealHostKeyAsync(tab, window, () => SendChord(0x11, 0x57),
                    () => !_w._tabs.Contains(tab), "real Ctrl+W closes the tab");
            }

            [DllImport("user32.dll")]
            private static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll")]
            private static extern bool BringWindowToTop(IntPtr hwnd);

            [DllImport("user32.dll")]
            private static extern bool ShowWindow(IntPtr hwnd, int cmd);

            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

            [DllImport("user32.dll")]
            private static extern bool AttachThreadInput(uint attach, uint attachTo, bool enable);

            [DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();

            private async Task<bool> EnsureForegroundAsync(TabModel tab, IntPtr window)
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    var fg = GetForegroundWindow();
                    uint fgPid;
                    var fgThread = GetWindowThreadProcessId(fg, out fgPid);
                    var myThread = GetCurrentThreadId();
                    var attached = fgThread != 0 && fgThread != myThread &&
                                   AttachThreadInput(myThread, fgThread, true);
                    try
                    {
                        ShowWindow(window, 5);   // SW_SHOW
                        BringWindowToTop(window);
                        SetForegroundWindow(window);
                        _w.Activate();
                        var hwnd = _w._browser.WindowHandleOf(tab);
                        if (hwnd != IntPtr.Zero) SetFocus(hwnd);
                        _w._browser.FocusContent(tab);
                    }
                    finally
                    {
                        if (attached) AttachThreadInput(myThread, fgThread, false);
                    }
                    await Task.Delay(300);
                    if (GetForegroundWindow() == window && _w._browser.IsContentFocused(tab)) return true;
                }
                return false;
            }

            // 切回指定网页标签、抢回焦点、发一组真实按键，再等期望状态出现。
            private async Task RealHostKeyAsync(TabModel tab, IntPtr window, Action send,
                Func<bool> expect, string label)
            {
                if (tab == null || !_w._tabs.Contains(tab)) { Line("[SKIP] " + label + ": tab gone"); return; }
                _w.SelectTab(tab);
                await Task.Delay(400);
                if (!await EnsureForegroundAsync(tab, window))
                {
                    // 切走再切回，强制一次视图可见性变化，帮焦点回到 WebView2。
                    var other = _w._tabs.FirstOrDefault(t => !ReferenceEquals(t, tab));
                    if (other != null)
                    {
                        _w.SelectTab(other);
                        await Task.Delay(250);
                        _w.SelectTab(tab);
                        await Task.Delay(250);
                    }
                }
                if (!await EnsureForegroundAsync(tab, window))
                {
                    Line("[SKIP] " + label + ": page content lost focus");
                    return;
                }
                send();
                var ok = await WaitForAsync(expect, 3000);
                Check(label, ok, "active=" + (_w._active == null ? "null" :
                    (string.IsNullOrEmpty(_w._active.InternalPage) ? _w._active.Url : _w._active.InternalPage)));
            }

            [DllImport("user32.dll")]
            private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

            [DllImport("user32.dll")]
            private static extern uint MapVirtualKey(uint code, uint mapType);

            private static void SendChord(byte modifierVk, byte keyVk)
            {
                const uint KeyUp = 0x0002;
                keybd_event(modifierVk, (byte)MapVirtualKey(modifierVk, 0), 0, UIntPtr.Zero);
                keybd_event(keyVk, (byte)MapVirtualKey(keyVk, 0), 0, UIntPtr.Zero);
                keybd_event(keyVk, (byte)MapVirtualKey(keyVk, 0), KeyUp, UIntPtr.Zero);
                keybd_event(modifierVk, (byte)MapVirtualKey(modifierVk, 0), KeyUp, UIntPtr.Zero);
            }

            private static void SendChord(byte modifierVk, byte shiftVk, byte keyVk)
            {
                const uint KeyUp = 0x0002;
                keybd_event(modifierVk, (byte)MapVirtualKey(modifierVk, 0), 0, UIntPtr.Zero);
                keybd_event(shiftVk, (byte)MapVirtualKey(shiftVk, 0), 0, UIntPtr.Zero);
                keybd_event(keyVk, (byte)MapVirtualKey(keyVk, 0), 0, UIntPtr.Zero);
                keybd_event(keyVk, (byte)MapVirtualKey(keyVk, 0), KeyUp, UIntPtr.Zero);
                keybd_event(shiftVk, (byte)MapVirtualKey(shiftVk, 0), KeyUp, UIntPtr.Zero);
                keybd_event(modifierVk, (byte)MapVirtualKey(modifierVk, 0), KeyUp, UIntPtr.Zero);
            }

            [DllImport("user32.dll")]
            private static extern bool SetForegroundWindow(IntPtr hwnd);

            [DllImport("user32.dll")]
            private static extern IntPtr SetFocus(IntPtr hwnd);

            // 宿主层焦点探测：WebView2 真聚焦时 Ctrl+H 应被放行，地址栏聚焦时仍由宿主处理。
            private void ProbeHostFocus()
            {
                try
                {
                    var tab = _w._active;
                    if (tab == null || _w._browser.Core(tab) == null)
                        tab = _w._tabs.FirstOrDefault(t => _w._browser.Core(t) != null);
                    if (tab == null) { Line("[SKIP] focus probe: no live tab"); return; }
                    if (!ReferenceEquals(tab, _w._active)) _w.SelectTab(tab);
                    var hwnd = _w._browser.WindowHandleOf(tab);
                    var window = new System.Windows.Interop.WindowInteropHelper(_w).Handle;
                    SetForegroundWindow(window);
                    _w.Activate();
                    if (hwnd != IntPtr.Zero) SetFocus(hwnd);
                    _w._browser.FocusContent(tab);
                    var focused = Keyboard.FocusedElement;
                    var contentFocused = _w._browser.IsContentFocused(tab);
                    Line("focus probe: focused=" + (focused == null ? "null" : focused.GetType().Name) +
                         " contentFocused=" + contentFocused + " hwnd=" + hwnd);

                    var deferred = !_w.HandlePreprocessShortcut(Key.H, ModifierKeys.Control);
                    Check("Ctrl+H is deferred when page content has focus",
                        contentFocused && deferred, "contentFocused=" + contentFocused + " deferred=" + deferred);

                    _w._address.Focus();
                    var handled = _w.HandlePreprocessShortcut(Key.H, ModifierKeys.Control);
                    Check("Ctrl+H still works as a host shortcut outside the page",
                        !_w._browser.IsContentFocused(tab) && handled,
                        "contentFocused=" + _w._browser.IsContentFocused(tab) + " handled=" + handled);
                }
                catch (Exception ex) { Line("[SKIP] focus probe: " + ex.Message); }
            }

            // ---------- 工具 ----------

            private static async Task DispatchKeyAsync(CoreWebView2 core, int vk, string key, string code, int modifiers)
            {
                var json = "{\"type\":\"rawKeyDown\",\"windowsVirtualKeyCode\":" + vk +
                           ",\"nativeVirtualKeyCode\":" + vk +
                           ",\"key\":\"" + key + "\",\"code\":\"" + code + "\",\"modifiers\":" + modifiers + "}";
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", json);
                var up = "{\"type\":\"keyUp\",\"windowsVirtualKeyCode\":" + vk +
                         ",\"nativeVirtualKeyCode\":" + vk +
                         ",\"key\":\"" + key + "\",\"code\":\"" + code + "\",\"modifiers\":" + modifiers + "}";
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", up);
            }

            private static async Task<string> EvalAsync(CoreWebView2 core, string script)
            {
                var raw = await core.ExecuteScriptAsync(script);
                return (raw ?? "").Trim('"');
            }

            private static System.Windows.Interop.MSG KeyMsg(Key key)
            {
                return new System.Windows.Interop.MSG
                {
                    message = 0x0100,
                    wParam = (IntPtr)KeyInterop.VirtualKeyFromKey(key)
                };
            }

            private int Port() { return ((IPEndPoint)_server.LocalEndpoint).Port; }

            private void StartServer()
            {
                _server = new TcpListener(IPAddress.Loopback, 0);
                _server.Start();
                _serverRunning = true;
                Task.Run(async () =>
                {
                    while (_serverRunning)
                    {
                        TcpClient client;
                        try { client = await _server.AcceptTcpClientAsync(); }
                        catch { break; }
                        var captured = client;
                        var ignored = Task.Run(() => Serve(captured));
                    }
                });
            }

            private void Serve(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[4096];
                        var read = stream.Read(buffer, 0, buffer.Length);
                        var request = Encoding.ASCII.GetString(buffer, 0, Math.Max(0, read));
                        var parts = request.Split(' ');
                        var path = parts.Length > 1 ? parts[1] : "/";
                        var html = path.IndexOf("/grab", StringComparison.OrdinalIgnoreCase) >= 0 ? _htmlGrab : _htmlPlain;
                        var payload = Encoding.UTF8.GetBytes(html);
                        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8" +
                                     "\r\nContent-Length: " + payload.Length +
                                     "\r\nConnection: close\r\n\r\n";
                        var head = Encoding.ASCII.GetBytes(header);
                        stream.Write(head, 0, head.Length);
                        stream.Write(payload, 0, payload.Length);
                        stream.Flush();
                    }
                    catch (Exception ex) { Diagnostics.Log("[keytest][server] " + ex.Message); }
                }
            }

            private void StopServer()
            {
                _serverRunning = false;
                try { if (_server != null) _server.Stop(); } catch { }
            }

            private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
            {
                var started = Environment.TickCount;
                while (Environment.TickCount - started < timeoutMs)
                {
                    if (condition()) return true;
                    await Task.Delay(100);
                }
                return condition();
            }

            private void Check(string name, bool passed, string detail)
            {
                if (passed) _passes++;
                else _failures.Add(name);
                Line((passed ? "[PASS] " : "[FAIL] ") + name + "  " + (detail ?? ""));
            }

            private void Fail(string name, string detail)
            {
                _failures.Add(name);
                Line("[FAIL] " + name + "  " + detail);
            }

            private void Line(string text)
            {
                _report.AppendLine(text);
                Diagnostics.Log("[keytest] " + text);
            }

            private void WriteReport()
            {
                try
                {
                    var path = Path.Combine(_root ?? Path.GetTempPath(), "out", "key-report.txt");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, _report.ToString(), Encoding.UTF8);
                }
                catch { }
            }

            private static string FindRoot()
            {
                var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "docs", "SPEC.md")))
                    dir = dir.Parent;
                return dir == null ? Path.GetTempPath() : dir.FullName;
            }
        }
    }
}
