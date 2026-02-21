using System;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

/// <summary>
/// A borderless, topmost, transparent overlay window that loads overlay.html
/// and shows modals on demand via PostWebMessageAsJson.
/// The page background is transparent; only the modal UI is visible.
/// </summary>
public sealed class OverlayForm : Form
{
    public event Action<bool>? OverlayVisibilityChanged;
    public event Action<double>? OverlayBlurRequested;

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int HR_RESOURCE_NOT_READY = unchecked((int)0x8007139F);

    private readonly WebView2 _wv = new();
    private readonly string _overlayUrl;
    private readonly CancellationTokenSource _initCts = new();
    private bool _initStarted;
    private bool _closing;
    private bool _ready; // true once WebView2 has navigated and is usable
    private string? _pendingModal; // modal to open once ready
    private bool _pendingShowOnly;
    private string? _pendingAccentRgb;
    private Rectangle? _pendingViewport;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_MOVE = 0x0001;

    private IntPtr _previousForegroundWindow;

    public bool IsOverlayVisible => Visible && !IsDisposed && _ready;

    public OverlayForm(string baseUrl)
    {
        // Point at overlay.html instead of the main app
        string trimmed = baseUrl.TrimEnd('/');
        _overlayUrl = trimmed + "/overlay.html";

        // Borderless, no taskbar, topmost
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;

        // Cover the entire virtual screen (all monitors)
        Bounds = SystemInformation.VirtualScreen;

        // NO TransparencyKey. The overlay is a normal opaque window.
        // The CSS in overlay.html handles the visual transparency (dark scrim + transparent body).
        // TransparencyKey causes click-through which prevents ALL interaction.
        BackColor = Color.Black;

        // WebView2 fills the window. Its page background is transparent,
        // but the WebView2 control itself is a normal child window that receives input.
        _wv.Dock = DockStyle.Fill;
        _wv.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(_wv);

        // Start hidden with zero opacity to avoid white flash during init
        Visible = false;
        Opacity = 0;

        // Force handle creation so we can initialize WebView2 immediately without showing
        CreateControl();

        // Start initialization immediately
        _ = InitializeWebViewAsync();
    }

    /// <summary>
    /// Hide from Alt-Tab by adding WS_EX_TOOLWINDOW.
    /// </summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    private async Task InitializeWebViewAsync()
    {
        if (_initStarted) return;
        _initStarted = true;

        int attempt = 0;
        while (!_closing && !_initCts.IsCancellationRequested && attempt < 6)
        {
            try
            {
                await _wv.EnsureCoreWebView2Async();
                if (_closing || _initCts.IsCancellationRequested || _wv.CoreWebView2 == null) return;

                _wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
                try { _wv.DefaultBackgroundColor = Color.Transparent; } catch { }

                // Listen for "hide" messages from JS
                _wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

                // Wait for navigation to complete before marking as ready
                var navTcs = new TaskCompletionSource<bool>();
                void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs args)
                {
                    _wv.CoreWebView2.NavigationCompleted -= OnNavCompleted;
                    navTcs.TrySetResult(args.IsSuccess);
                }
                _wv.CoreWebView2.NavigationCompleted += OnNavCompleted;
                _wv.CoreWebView2.Navigate(_overlayUrl);

                // Wait up to 10s for navigation
                await Task.WhenAny(navTcs.Task, Task.Delay(10000));
                
                // Even after navigation, give it a tiny moment to render the transparent frame
                await Task.Delay(50);
                
                _ready = true;

                if (!string.IsNullOrWhiteSpace(_pendingAccentRgb))
                {
                    ApplyUiAccent(_pendingAccentRgb);
                }

                if (_pendingViewport.HasValue)
                {
                    ApplyOverlayViewport(_pendingViewport.Value);
                }

                // If a modal was requested before we were ready, open it now
                if (_pendingModal != null)
                {
                    var modal = _pendingModal;
                    _pendingModal = null;
                    DoShowModal(modal);
                }
                else if (_pendingShowOnly)
                {
                    _pendingShowOnly = false;
                    DoShowOverlayOnly();
                }

                return;
            }
            catch (COMException ex) when (ex.ErrorCode == HR_RESOURCE_NOT_READY)
            {
                attempt++;
                try { await Task.Delay(200, _initCts.Token); } catch { return; }
            }
            catch (Exception) when (_closing || _initCts.IsCancellationRequested || IsDisposed)
            {
                return;
            }
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string? message = null;
            try { message = e.TryGetWebMessageAsString(); } catch { }

            System.Diagnostics.Debug.WriteLine($"[OverlayForm] WebMessageReceived string={message ?? "(null)"}");

            if (TryHandleOverlayMessage(message))
            {
                return;
            }

            string? json = null;
            try { json = e.WebMessageAsJson; } catch { }
            System.Diagnostics.Debug.WriteLine($"[OverlayForm] WebMessageReceived json={json ?? "(null)"}");
            if (TryHandleOverlayMessage(json))
            {
                return;
            }

            System.Diagnostics.Debug.WriteLine("[OverlayForm] WebMessageReceived: unhandled message");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OverlayForm] WebMessageReceived exception: {ex.Message}");
        }
    }

    private bool TryHandleOverlayMessage(string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return false;

        string message = rawMessage.Trim();
        if (message == "hide" || message == "close")
        {
            if (InvokeRequired)
                Invoke((MethodInvoker)HideOverlay);
            else
                HideOverlay();
            return true;
        }

        if (message.StartsWith("overlay-blur:", StringComparison.OrdinalIgnoreCase))
        {
            string value = message.Substring("overlay-blur:".Length).Trim();
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double blur))
            {
                return true;
            }

            NotifyOverlayBlurRequested(blur);
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(message);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.String)
            {
                string nested = root.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nested)) return true;
                return TryHandleOverlayMessage(nested);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("type", out JsonElement typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? type = typeEl.GetString();
            if (!string.Equals(type, "overlay-blur", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("blur", out JsonElement blurEl))
            {
                return true;
            }

            if (blurEl.ValueKind == JsonValueKind.Number && blurEl.TryGetDouble(out double blurNum))
            {
                NotifyOverlayBlurRequested(blurNum);
                return true;
            }

            if (blurEl.ValueKind == JsonValueKind.String)
            {
                string blurText = blurEl.GetString() ?? string.Empty;
                if (double.TryParse(blurText, NumberStyles.Float, CultureInfo.InvariantCulture, out double blurParsed))
                {
                    NotifyOverlayBlurRequested(blurParsed);
                    return true;
                }
            }

            return true;
        }
        catch
        {
        }

        return false;
    }

    private void NotifyOverlayBlurRequested(double blur)
    {
        if (double.IsNaN(blur) || double.IsInfinity(blur)) return;
        double clamped = Math.Max(0, blur);
        System.Diagnostics.Debug.WriteLine($"[OverlayForm] NotifyOverlayBlurRequested blur={clamped}");
        if (InvokeRequired)
        {
            Invoke((MethodInvoker)(() => OverlayBlurRequested?.Invoke(clamped)));
        }
        else
        {
            OverlayBlurRequested?.Invoke(clamped);
        }
    }

    /// <summary>
    /// Hide the overlay and restore focus to the previously active window.
    /// </summary>
    public void HideOverlay()
    {
        if (!Visible) return;

        Hide();
        OverlayVisibilityChanged?.Invoke(false);

        // Restore focus to whatever window was active before the overlay
        if (_previousForegroundWindow != IntPtr.Zero && IsWindow(_previousForegroundWindow))
        {
            SetForegroundWindow(_previousForegroundWindow);
        }
        else
        {
            // Fallback: Focus the desktop/shell if previous window is gone
            SetForegroundWindow(GetShellWindow());
        }
        _previousForegroundWindow = IntPtr.Zero;
    }

    public void TriggerEscape()
    {
        if (IsDisposed || _closing || !_ready || _wv.IsDisposed || _wv.CoreWebView2 == null) return;

        const string escapeScript = @"(() => {
  try {
    const evt = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    document.dispatchEvent(evt);
    return true;
  } catch {
    return false;
  }
})();";

        try
        {
            _ = _wv.CoreWebView2.ExecuteScriptAsync(escapeScript);
        }
        catch
        {
        }
    }

    public void TriggerNavigationKey(int vkCode, bool isKeyDown)
    {
        if (IsDisposed || _closing || !_ready || _wv.IsDisposed || _wv.CoreWebView2 == null) return;

        string? key = vkCode switch
        {
            0x25 => "ArrowLeft",
            0x26 => "ArrowUp",
            0x27 => "ArrowRight",
            0x28 => "ArrowDown",
            0x0D => "Enter",
            0x48 => "h",
            0x4A => "j",
            0x4B => "k",
            0x4C => "l",
            _ => null
        };

        if (key == null) return;

        string eventType = isKeyDown ? "keydown" : "keyup";
        string keyJson = System.Text.Json.JsonSerializer.Serialize(key);
        string eventTypeJson = System.Text.Json.JsonSerializer.Serialize(eventType);

        string script =
            "(() => {" +
            "const key = " + keyJson + ";" +
            "const type = " + eventTypeJson + ";" +
            "const evt = new KeyboardEvent(type, { key, bubbles: true, cancelable: true });" +
            "const target = document.activeElement || document.body || document.documentElement || document;" +
            "try { target.dispatchEvent(evt); } catch {}" +
            "})();";

        try
        {
            _ = _wv.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
        }
    }

    public void ApplyUiAccent(string rgb)
    {
        if (string.IsNullOrWhiteSpace(rgb)) return;

        if (InvokeRequired)
        {
            BeginInvoke((MethodInvoker)(() => ApplyUiAccent(rgb)));
            return;
        }

        _pendingAccentRgb = rgb;

        if (IsDisposed || _closing || !_ready || _wv.IsDisposed || _wv.CoreWebView2 == null) return;

        string rgbJson = System.Text.Json.JsonSerializer.Serialize(rgb);
        string script =
            "(() => {" +
            "const rgb = " + rgbJson + ";" +
            "const brighten = (rgbString, mix = 0.35) => {" +
            "const parts = rgbString.split(',').map((value) => Number.parseFloat(value.trim()));" +
            "const [r, g, b] = parts.length === 3 ? parts : [102, 198, 255];" +
            "const clamp = (value) => Math.max(0, Math.min(255, value));" +
            "return [r, g, b].map((value) => clamp(Math.round(value + (255 - value) * mix))).join(', ');" +
            "};" +
            "document.documentElement.style.setProperty('--ui-accent-rgb', rgb);" +
            "document.documentElement.style.setProperty('--ui-accent-bright-rgb', brighten(rgb));" +
            "document.documentElement.style.setProperty('--ui-accent', 'rgb(' + rgb + ')');" +
            "})();";

        try
        {
            _ = _wv.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
        }
    }

    public void ApplyOverlayViewport(Rectangle viewport)
    {
        if (InvokeRequired)
        {
            BeginInvoke((MethodInvoker)(() => ApplyOverlayViewport(viewport)));
            return;
        }

        _pendingViewport = viewport;

        if (IsDisposed || _closing || !_ready || _wv.IsDisposed || _wv.CoreWebView2 == null) return;

        string left = viewport.Left.ToString();
        string top = viewport.Top.ToString();
        string width = viewport.Width.ToString();
        string height = viewport.Height.ToString();
        string script =
            "(() => {" +
            "const root = document.documentElement;" +
            "root.style.setProperty('--overlay-anchor-left', '" + left + "px');" +
            "root.style.setProperty('--overlay-anchor-top', '" + top + "px');" +
            "root.style.setProperty('--overlay-anchor-width', '" + width + "px');" +
            "root.style.setProperty('--overlay-anchor-height', '" + height + "px');" +
            "window.dispatchEvent(new Event('overlayViewportChanged'));" +
            "})();";

        try
        {
            _ = _wv.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Show the overlay and tell the JS page to open a specific modal.
    /// modalName is one of: "run", "menu3", "sysinfo"
    /// </summary>
    public void ShowModal(string modalName)
    {
        if (IsDisposed || _closing) return;

        // If WebView2 isn't ready yet, queue the modal. 
        // Init is already running in background from constructor.
        if (!_ready)
        {
            _pendingShowOnly = false;
            _pendingModal = modalName;
            
            // Capture previous window now just in case
            _previousForegroundWindow = GetForegroundWindow();
            return;
        }

        DoShowModal(modalName);
    }

    public void ShowOverlayOnly()
    {
        if (IsDisposed || _closing) return;

        if (!_ready)
        {
            _pendingModal = null;
            _pendingShowOnly = true;
            _previousForegroundWindow = GetForegroundWindow();
            return;
        }

        DoShowOverlayOnly();
    }

    private void DoShowModal(string modalName)
    {
        _pendingShowOnly = false;

        // Capture previous window
        if (_previousForegroundWindow == IntPtr.Zero)
            _previousForegroundWindow = GetForegroundWindow();

        // Ensure Opacity is 1 before showing
        Opacity = 1;
        
        // Show the window
        Show();
        OverlayVisibilityChanged?.Invoke(true);

        // Strong activation so keyboard works without an extra click.
        TopMost = true;
        ForceWindowAndWebViewFocus();

        // Send a message to the overlay page to open the modal FIRST,
        // then focus. This way JS has time to process the message and
        // show the modal before we try to focus elements inside it.
        if (_wv.CoreWebView2 != null)
        {
            string json = $"{{\"type\":\"open\",\"modal\":\"{modalName}\"}}";
            _wv.CoreWebView2.PostWebMessageAsJson(json);
        }

        // Unified focus sequence: Win32 focus + WebView focus + JS element focus
        _ = FocusSequenceAsync();
    }

    private void DoShowOverlayOnly()
    {
        _pendingShowOnly = false;
        _pendingModal = null;

        // Capture previous window
        if (_previousForegroundWindow == IntPtr.Zero)
            _previousForegroundWindow = GetForegroundWindow();

        Opacity = 1;
        Show();
        OverlayVisibilityChanged?.Invoke(true);

        TopMost = true;
        ForceWindowAndWebViewFocus();

        if (_wv.CoreWebView2 != null)
        {
            _wv.CoreWebView2.PostWebMessageAsJson("{\"type\":\"show-only\"}");
        }

        _ = FocusSequenceAsync();
    }

    private void ForceWindowAndWebViewFocus()
    {
        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground != IntPtr.Zero ? GetWindowThreadProcessId(foreground, out _) : 0;
        uint currentThread = GetCurrentThreadId();
        bool attached = false;

        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = AttachThreadInput(foregroundThread, currentThread, true);
            }

            BringWindowToTop(Handle);
            SetForegroundWindow(Handle);
            SetActiveWindow(Handle);
            Activate();

            if (!_wv.IsDisposed)
            {
                _wv.Focus();
                IntPtr wvHwnd = GetWebViewHandle();
                if (wvHwnd != IntPtr.Zero)
                {
                    SetFocus(wvHwnd);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (attached)
            {
                try { AttachThreadInput(foregroundThread, currentThread, false); } catch { }
            }
        }
    }

    private async Task FocusSequenceAsync()
    {
        // Step 1: Force Win32 focus onto the overlay + WebView2 renderer
        ForceWindowAndWebViewFocus();
        if (!_wv.IsDisposed)
        {
            _wv.Focus();
            IntPtr wvHwnd = GetWebViewHandle();
            if (wvHwnd != IntPtr.Zero) SetFocus(wvHwnd);
        }

        // Step 2: Wait for JS to process the modal-open message and render
        await Task.Delay(80);
        if (IsDisposed || _closing || !Visible) return;

        // Step 3: Re-force Win32 focus (OS may have stolen it back)
        ForceWindowAndWebViewFocus();

        // Step 4: Inject a real hardware click into the WebView2 to satisfy
        // Chromium's trusted user-gesture requirement, then focus the target element
        await InjectClickAndFocusAsync();
    }

    /// <summary>
    /// Asks JS for the click target's screen coordinates, saves/restores the real
    /// cursor position, injects a SendInput click at the target, then calls JS
    /// focus() on the element.  This satisfies Chromium's user-gesture gate so
    /// keyboard input works immediately.
    /// </summary>
    private async Task InjectClickAndFocusAsync()
    {
        // JS: find the best focusable element and return its screen-space centre.
        // For inputs (run, window-switcher) returns the input's coordinates.
        // For non-input modals returns a safe "scrim" pixel at (1,1) - a neutral
        // spot on the overlay background that won't trigger any button/card.
        const string coordScript = @"(() => {
  const isVisible = (el) => {
    if (!el) return false;
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden') return false;
    const overlay = el.closest('.menu3run-modal-overlay, .menu3-modal-overlay, .menu-modal-overlay, .quickmenu-modal-overlay');
    if (overlay && !overlay.classList.contains('active')) return false;
    const rect = el.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0;
  };
  // Priority 1: text inputs - click directly on them
  const inputSels = ['#menu3run-input', '#menu3-window-input'];
  for (const sel of inputSels) {
    const el = document.querySelector(sel);
    if (el && isVisible(el)) {
      const r = el.getBoundingClientRect();
      return JSON.stringify({ x: Math.round(r.left + r.width/2), y: Math.round(r.top + r.height/2), type: 'input' });
    }
  }
  // Priority 2: non-input modals - right-click in place (no cursor move).
  // Suppress the context menu, then signal C# to right-click at current pos.
  const anyActive = document.querySelector('.menu3-modal-overlay.active, .menu-modal-overlay.active, .quickmenu-modal-overlay.active, .menu3run-modal-overlay.active');
  if (anyActive) {
    const suppress = (e) => { e.preventDefault(); e.stopPropagation(); };
    document.addEventListener('contextmenu', suppress, { capture: true, once: true });
    setTimeout(() => document.removeEventListener('contextmenu', suppress, { capture: true }), 500);
    return JSON.stringify({ x: 0, y: 0, type: 'inplace' });
  }
  return 'null';
})();";

        // JS: focus the input element after the click has been injected
        const string postClickFocus = @"(() => {
  const sels = ['#menu3run-input', '#menu3-window-input'];
  for (const sel of sels) {
    const el = document.querySelector(sel);
    if (!el) continue;
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden') continue;
    const overlay = el.closest('.menu3run-modal-overlay, .menu3-modal-overlay');
    if (overlay && !overlay.classList.contains('active')) continue;
    const rect = el.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) continue;
    el.focus({ preventScroll: true });
    if (typeof el.select === 'function') el.select();
    return true;
  }
  return false;
})();";

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (IsDisposed || _closing || !Visible) return;
            if (_wv.IsDisposed || _wv.CoreWebView2 == null) return;

            try
            {
                string result = await _wv.CoreWebView2.ExecuteScriptAsync(coordScript);
                if (string.IsNullOrEmpty(result) || result == "\"null\"" || result == "null")
                {
                    await Task.Delay(40);
                    continue;
                }

                // Parse JSON coords: {"x":123,"y":456,"type":"input"}
                string json = result.Trim('"').Replace("\\\"", "\"");
                var parsed = System.Text.Json.JsonSerializer.Deserialize<ClickTarget>(json);
                if (parsed == null)
                {
                    await Task.Delay(40);
                    continue;
                }

                if (parsed.type == "inplace")
                {
                    // Right-click at the current cursor position without moving it.
                    // No cursor save/restore, no freeze needed - cursor stays put.
                    GetCursorPos(out POINT curPos);
                    InjectMouseClick(curPos.X, curPos.Y, rightClick: true);
                    await Task.Delay(30);
                    return;
                }

                if (parsed.x == 0 && parsed.y == 0)
                {
                    await Task.Delay(40);
                    continue;
                }

                // Convert WebView client coords to screen coords
                int screenX = Left + parsed.x;
                int screenY = Top + parsed.y;

                // Freeze follow-mode so the cursor move doesn't jerk the modal
                await _wv.CoreWebView2.ExecuteScriptAsync("window.__wv2_freeze_follow = true");

                // Left-click for inputs (places caret) with cursor save/restore.
                GetCursorPos(out POINT savedCursor);
                InjectMouseClick(screenX, screenY, rightClick: false);
                await Task.Delay(30);
                SetCursorPos(savedCursor.X, savedCursor.Y);

                // Focus the input and place the caret
                await Task.Delay(15);
                await _wv.CoreWebView2.ExecuteScriptAsync(postClickFocus);

                // Unfreeze follow-mode
                await Task.Delay(20);
                await _wv.CoreWebView2.ExecuteScriptAsync("window.__wv2_freeze_follow = false");

                return;
            }
            catch
            {
                await Task.Delay(40);
            }
        }
    }

    private void InjectMouseClick(int screenX, int screenY, bool rightClick = false)
    {
        var virtualBounds = SystemInformation.VirtualScreen;
        int absX = (int)(((screenX - virtualBounds.Left) * 65535.0) / virtualBounds.Width);
        int absY = (int)(((screenY - virtualBounds.Top) * 65535.0) / virtualBounds.Height);

        uint downFlag = rightClick ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint upFlag = rightClick ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;

        var inputs = new INPUT[3];

        // Move
        inputs[0].type = INPUT_MOUSE;
        inputs[0].mi.dx = absX;
        inputs[0].mi.dy = absY;
        inputs[0].mi.dwFlags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE | 0x4000 /* VIRTUALDESK */;

        // Down
        inputs[1].type = INPUT_MOUSE;
        inputs[1].mi.dx = absX;
        inputs[1].mi.dy = absY;
        inputs[1].mi.dwFlags = MOUSEEVENTF_ABSOLUTE | downFlag | 0x4000;

        // Up
        inputs[2].type = INPUT_MOUSE;
        inputs[2].mi.dx = absX;
        inputs[2].mi.dy = absY;
        inputs[2].mi.dwFlags = MOUSEEVENTF_ABSOLUTE | upFlag | 0x4000;

        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private sealed class ClickTarget
    {
        public int x { get; set; }
        public int y { get; set; }
        public string type { get; set; } = "";
        public string sel { get; set; } = "";
    }

    /// <summary>
    /// Forward a key event to the overlay's WebView2.
    /// </summary>
    public void PostKey(int msg, int vkCode, int scanCode, int flags)
    {
        if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;

        IntPtr wvHwnd = GetWebViewHandle();
        if (wvHwnd == IntPtr.Zero) return;

        int repeatCount = 1;
        bool extended = (flags & 1) != 0;
        bool altDown = (flags & 0x20) != 0;
        bool up = (flags & 0x80) != 0;

        long newLParam = repeatCount;
        newLParam |= (long)scanCode << 16;
        if (extended) newLParam |= 1L << 24;

        int finalMsg = msg;
        if (msg == 0x0104) finalMsg = 0x0100; // WM_SYSKEYDOWN -> WM_KEYDOWN
        else if (msg == 0x0105) finalMsg = 0x0101; // WM_SYSKEYUP -> WM_KEYUP

        if (altDown) newLParam |= 1L << 29;
        if (up) newLParam |= 1L << 31;
        if (msg == 0x0101 || msg == 0x0105)
        {
            newLParam |= 1L << 30;
            newLParam |= 1L << 31;
        }

        PostMessage(wvHwnd, finalMsg, (IntPtr)vkCode, (IntPtr)newLParam);
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? lpszClass, string? lpszWindow);

    private IntPtr GetWebViewHandle()
    {
        if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null)
            return IntPtr.Zero;
        return FindWindowRecursive(_wv.Handle, "Chrome_RenderWidgetHostHWND");
    }

    private IntPtr FindWindowRecursive(IntPtr parent, string className)
    {
        IntPtr found = FindWindowEx(parent, IntPtr.Zero, className, null);
        if (found != IntPtr.Zero) return found;

        IntPtr child = FindWindowEx(parent, IntPtr.Zero, null, null);
        while (child != IntPtr.Zero)
        {
            found = FindWindowRecursive(child, className);
            if (found != IntPtr.Zero) return found;
            child = FindWindowEx(parent, child, null, null);
        }
        return IntPtr.Zero;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing = true;
        _initCts.Cancel();
        if (!_wv.IsDisposed) _wv.Dispose();
        base.OnFormClosed(e);
    }
}
