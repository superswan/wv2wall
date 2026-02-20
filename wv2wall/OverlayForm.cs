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
        
        if (!_wv.IsDisposed)
        {
            _wv.Focus();
            // Force focus into the WebView2 internal window (Child HWND)
            // This is the key fix for "keyboard doesn't work until clicked"
            IntPtr wvHwnd = GetWebViewHandle();
            if (wvHwnd != IntPtr.Zero)
            {
                // Retry loop to make sure renderer is ready to receive input
                _ = RetryFocusAsync(wvHwnd);
            }
        }

        // Send a message to the overlay page to open the modal
        if (_wv.CoreWebView2 != null)
        {
            string json = $"{{\"type\":\"open\",\"modal\":\"{modalName}\"}}";
            _wv.CoreWebView2.PostWebMessageAsJson(json);
        }

        _ = EnsureOverlayInputFocusAsync();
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

        if (!_wv.IsDisposed)
        {
            _wv.Focus();
            IntPtr wvHwnd = GetWebViewHandle();
            if (wvHwnd != IntPtr.Zero)
            {
                _ = RetryFocusAsync(wvHwnd);
            }
        }

        if (_wv.CoreWebView2 != null)
        {
            _wv.CoreWebView2.PostWebMessageAsJson("{\"type\":\"show-only\"}");
        }

        _ = EnsureOverlayInputFocusAsync();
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

    private async Task RetryFocusAsync(IntPtr hWnd)
    {
        for (int i = 0; i < 10; i++)
        {
            if (IsDisposed || !IsWindow(hWnd)) break;
            SetFocus(hWnd);
            await Task.Delay(20);
        }
    }

    private async Task EnsureOverlayInputFocusAsync()
    {
        const string focusScript = @"(() => {
  const isVisible = (el) => {
    const style = getComputedStyle(el);
    return style.visibility !== 'hidden' && style.display !== 'none' && el.offsetParent !== null;
  };
  const selectors = [
    '#menu3run-input',
    'input:not([type=""hidden""]):not([disabled])',
    'textarea:not([disabled])',
    '[contenteditable=""true""]',
    '[tabindex]:not([tabindex=""-1""])'
  ];
  for (const sel of selectors) {
    const el = document.querySelector(sel);
    if (!el || !isVisible(el)) continue;
    try {
      el.focus({ preventScroll: true });
      if (typeof el.select === 'function') el.select();
      return true;
    } catch {}
  }
  if (document.body) {
    document.body.tabIndex = -1;
    document.body.focus({ preventScroll: true });
  }
  return false;
})();";

        for (int i = 0; i < 25; i++)
        {
            if (IsDisposed || _closing || !Visible) return;

            ForceWindowAndWebViewFocus();

            if (!_wv.IsDisposed)
            {
                try
                {
                    if (_wv.CoreWebView2 != null)
                    {
                        await _wv.CoreWebView2.ExecuteScriptAsync(focusScript);
                    }
                }
                catch
                {
                }
            }

            await Task.Delay(40);
        }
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
