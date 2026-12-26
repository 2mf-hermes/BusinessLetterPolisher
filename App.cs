using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

class App : Form
{
    WebView2 wv;
    Panel startupStatus;
    readonly Timer deadline = new Timer { Interval = 35000 };
    int generation;
    DateTime lastRecovery = DateTime.MinValue;
    string draft = "";
    bool recovering;

    bool Current(int id) { return !IsDisposed && !Disposing && id == generation; }

    void Recover(int id, string reason, bool automatic)
    {
        if (!Current(id) || updating) return;
        deadline.Stop();
        Log("WebView recovery: " + reason);
        int next = ++generation;
        BeginInvoke(new Action(() => {
            if (!Current(next)) return;
            startupStatus.Show(); startupStatus.BringToFront(); startupStatus.Refresh();
            if (!automatic || DateTime.UtcNow - lastRecovery < TimeSpan.FromMinutes(2)) {
                string lang = System.Globalization.CultureInfo.CurrentUICulture.Name;
                string msg = !lang.StartsWith("zh") ? "WebView2 could not display the editor. Retry or close?" :
                    (lang.Contains("CN") || lang.Contains("Hans") || lang.Contains("SG")) ? "编辑器无法显示。请重试或取消并关闭。" : "編輯器無法顯示。請重試或取消並關閉。";
                if (MessageBox.Show(this, msg + "\n" + reason, Text, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) { Close(); return; }
            }
            if (!Current(next)) return;
            lastRecovery = DateTime.UtcNow;
            recovering = true;
            var old = wv; wv = null;
            if (old != null) old.Dispose();
            StartInit();
        }));
    }
    static string logPath;
    bool updating;
    bool autoFitDone;
    const int ProviderMessageLimit = 2 * 1024 * 1024;
    static readonly Lazy<HttpClient> providerClient = new Lazy<HttpClient>(() =>
        new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 4 * 1024 * 1024 });

    public App()
    {
        try
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            logPath = Path.Combine(exeDir, "crash.log");
            Log("=== App starting ===");

            string icoPath = Path.Combine(exeDir, "icon.ico");
            if (File.Exists(icoPath))
            {
                this.Icon = new Icon(icoPath);
                Log("Icon loaded");
            }
        }
        catch (Exception ex) { Log("Icon error: " + ex.Message); }

        this.Text = "\u5546\u696d\u4fe1\u4ef6\u6f64\u98fe\u5de5\u5177";
        // Start from a preferred size, but never larger than the screen's usable area.
        Rectangle startArea = Screen.PrimaryScreen.WorkingArea;
        this.MinimumSize = new Size(Math.Min(800, startArea.Width), Math.Min(600, startArea.Height));
        this.Size = new Size(Math.Min(1200, startArea.Width), Math.Min(800, startArea.Height));
        this.StartPosition = FormStartPosition.CenterScreen;

        string culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
        startupStatus = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Window };
        var caption = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText,
            Text = !culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "Opening Business Letter Polisher…" :
                (culture.Contains("CN") || culture.Contains("Hans") || culture.Contains("SG")) ? "正在打开商业信件润色工具…" : "正在開啟商業信件潤飾工具…" };
        var progress = new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 28,
            AccessibleName = caption.Text, TabStop = false };
        startupStatus.Controls.Add(caption);
        startupStatus.Controls.Add(progress);
        startupStatus.Layout += (s, e) => {
            int w = startupStatus.ClientSize.Width, h = startupStatus.ClientSize.Height;
            int barWidth = Math.Min(w, 180);
            caption.SetBounds(0, h / 2 - 30, w, 32);
            progress.SetBounds((w - barWidth) / 2, h / 2 + 13, barWidth, 6);
        };
        Controls.Add(startupStatus);
        startupStatus.BringToFront();
        deadline.Tick += (s,e) => Recover(generation, "WebView2 timeout (35s)", false);
        Shown += (s, e) => { startupStatus.Refresh(); Log("Startup window shown"); BeginInvoke(new Action(StartInit)); };
        Log("Startup window constructed");
    }

    async void StartInit()
    {
        int id = ++generation;
        try
        {
            if (IsDisposed || Disposing) return;
            deadline.Start();
            wv = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(wv);
            startupStatus.BringToFront();
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            string runtimePath = Path.Combine(exeDir, "runtime");
            string userDataPath = Path.Combine(exeDir, "user_data");
            if (!Directory.Exists(userDataPath))
                Directory.CreateDirectory(userDataPath);

            Log("runtime=" + runtimePath + " exists=" + Directory.Exists(runtimePath));

            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: Directory.Exists(runtimePath) ? runtimePath : null,
                userDataFolder: userDataPath,
                options: null);
            if (!Current(id)) return;
            Log("Environment OK");

            await wv.EnsureCoreWebView2Async(env);
            if (!Current(id)) return;
            Log("CoreWebView2 initialized OK");
            wv.CoreWebView2.ProcessFailed += (s,e) => {
                if (!Current(id)) return;
                string kind = e.ProcessFailedKind.ToString();
                Log("ProcessFailed: " + kind);
                if (kind == "RenderProcessExited" || kind == "BrowserProcessExited") Recover(id,kind,true);
            };

            string htmlPath = Path.Combine(exeDir, "letter-polisher.html");
            Uri appPage = new Uri(htmlPath);
            wv.CoreWebView2.WebMessageReceived += async (s, e2) =>
            {
                if (!Current(id)) return;
                Uri source;
                if (!Uri.TryCreate(e2.Source, UriKind.Absolute, out source) || source != appPage) return;
                string payload = ReadWebMessage(e2);
                if (String.IsNullOrEmpty(payload) || payload.Length > ProviderMessageLimit) return;
                var json = new JavaScriptSerializer { MaxJsonLength = ProviderMessageLimit };
                Dictionary<string, object> message;
                try { message = json.Deserialize<Dictionary<string, object>>(payload); }
                catch (ArgumentException) { return; }
                catch (InvalidOperationException) { return; }
                if (message == null) return;
                string type = MessageString(message, "type");
                if (type == "editorReady") {
                    if (recovering && draft.Length > 0)
                        wv.CoreWebView2.PostWebMessageAsJson(new JavaScriptSerializer().Serialize(new { type = "restoreDraft", value = draft }));
                    recovering = false;
                    return;
                }
                if (type == "draftSnapshot") { if (!recovering) draft = MessageString(message,"value") ?? ""; return; }
                if (type == "providerRequest")
                {
                    await ReplyToProviderAsync(message, json, appPage);
                    return;
                }
                if (type != "installUpdate") return;
                try
                {
                    string url = MessageString(message, "url");
                    if (!System.Text.RegularExpressions.Regex.IsMatch(url ?? "",
                        @"\Ahttps://github\.com/2mf-hermes/BusinessLetterPolisher/releases/(latest/download|download/[0-9.]+)/BusinessLetterPolisher\.zip\z")) return;
                    ReportUpdate("preparing", -1, "");
                    await InstallUpdateAsync(url);
                }
                catch (Exception ex)
                {
                    Log("WebMessage error: " + ex);
                    ReportUpdate("error", 0, ex.Message);
                }
            };

            // Expose the flag before page scripts run, so it survives reloads too.
            await wv.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.hostUpdateSupported=true;window.hostProviderSupported=true;window.hostDraftSupported=true;");
            if (!Current(id)) return;

            wv.CoreWebView2.DOMContentLoaded += (s, e2) =>
            {
                Uri current;
                if (!Current(id) || !Uri.TryCreate(wv.CoreWebView2.Source, UriKind.Absolute, out current) || current != appPage) return;
                deadline.Stop();
                wv.Visible = true;
                wv.BringToFront();
                startupStatus.Hide();
                Log("DOMContentLoaded OK");
                RunScript("window.hostUpdateSupported=true;window.dispatchEvent(new Event('hostready'))");
                BeginInvoke(new Action(async () => await ResizeToContentAsync()));
            };

            wv.CoreWebView2.NavigationCompleted += (s, e2) => {
                if (Current(id) && !e2.IsSuccess && e2.WebErrorStatus.ToString() != "OperationCanceled") Recover(id,e2.WebErrorStatus.ToString(),true);
            };
            Log("html=" + htmlPath + " exists=" + File.Exists(htmlPath));

            if (File.Exists(htmlPath))
            {
                wv.CoreWebView2.Navigate(appPage.AbsoluteUri);
                Log("Navigate OK");
            }
            else
            {
                Log("ERROR: letter-polisher.html not found!");
                MessageBox.Show("letter-polisher.html not found in " + exeDir,
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }

        }
        catch (Exception ex)
        {
            Recover(id,ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"),true);
        }
    }

    // Fits the window to the page's natural content size on first load:
    // if the screen has room, show everything; otherwise cap at the usable area.
    async Task ResizeToContentAsync()
    {
        if (autoFitDone) return;
        try
        {
            // Give the page a moment to finish layout (fonts, custom dropdowns).
            await Task.Delay(150);
            if (wv == null || wv.CoreWebView2 == null) return;
            autoFitDone = true;

            double scale = 1.0;
            using (var g = CreateGraphics()) scale = g.DpiX / 96.0;
            if (scale <= 0) scale = 1.0;

            Rectangle area = Screen.FromControl(this).WorkingArea;
            int chromeW = Math.Max(0, Width - ClientSize.Width);
            int chromeH = Math.Max(0, Height - ClientSize.Height);

            // Step 1: the layout's natural width comes from the container's max-width
            // plus its horizontal padding, since body.scrollWidth only ever reports
            // the viewport width while the content still fits.
            double idealCssW = await MeasureAsync(
                "(function(){var w=document.querySelector('.wrap');" +
                "if(!w)return document.documentElement.scrollWidth;" +
                "var s=getComputedStyle(w);" +
                "var mx=parseFloat(s.maxWidth);if(!isFinite(mx))mx=w.scrollWidth;" +
                "var pad=parseFloat(s.paddingLeft)+parseFloat(s.paddingRight);" +
                "return Math.ceil(Math.max(mx+pad,document.documentElement.scrollWidth));})()");

            if (idealCssW > 0)
            {
                int wantW = (int)Math.Ceiling(idealCssW * scale) + chromeW;
                int targetW = Math.Min(area.Width, Math.Max(MinimumSize.Width, wantW));
                if (targetW != Width) Width = targetW;
            }

            // Step 2: height must be measured after the width settles, because a
            // narrower window reflows the two-column rows into one.
            await Task.Delay(120);
            double cssH = await MeasureAsync(
                "(function(){var b=document.body,e=document.documentElement;" +
                "return Math.ceil(Math.max(b.scrollHeight,e.scrollHeight,b.offsetHeight,e.offsetHeight));})()");

            if (cssH > 0)
            {
                int wantH = (int)Math.Ceiling(cssH * scale) + chromeH;
                int targetH = Math.Min(area.Height, Math.Max(MinimumSize.Height, wantH));
                if (targetH != Height) Height = targetH;

                // Content taller than the screen keeps a vertical scrollbar; widen a
                // little so it does not overlap the layout.
                if (wantH > targetH && Width < area.Width)
                    Width = Math.Min(area.Width, Width + SystemInformation.VerticalScrollBarWidth);
            }

            // Keep the window fully inside the usable area after resizing.
            int left = Math.Max(area.Left, Math.Min(area.Left + (area.Width - Width) / 2, area.Right - Width));
            int top = Math.Max(area.Top, Math.Min(area.Top + (area.Height - Height) / 2, area.Bottom - Height));
            Location = new Point(left, top);

            Log("Auto fit: window=" + Width + "x" + Height +
                " screen=" + area.Width + "x" + area.Height +
                " scale=" + scale.ToString("0.00"));
        }
        catch (Exception ex) { Log("Auto resize error: " + ex.Message); }
    }

    async Task<double> MeasureAsync(string script)
    {
        try
        {
            string raw = await wv.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(raw)) return 0;
            double value;
            if (double.TryParse(raw.Trim('"'), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value)) return value;
        }
        catch (Exception ex) { Log("Measure error: " + ex.Message); }
        return 0;
    }

    static string MessageString(Dictionary<string, object> message, string key)
    {
        object value;
        return message.TryGetValue(key, out value) ? value as string : null;
    }

    async Task ReplyToProviderAsync(Dictionary<string, object> message, JavaScriptSerializer json, Uri appPage)
    {
        string id = MessageString(message, "id");
        Guid parsedId;
        if (!Guid.TryParse(id, out parsedId)) return;
        object reply;
        try
        {
            string method = MessageString(message, "method");
            Uri url;
            if (!Uri.TryCreate(MessageString(message, "url"), UriKind.Absolute, out url) ||
                (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)) ||
                url.UserInfo.Length != 0 || url.Fragment.Length != 0 || (method != "GET" && method != "POST"))
            {
                reply = new { id, error = "endpoint" };
            }
            else
            {
                using (var request = new HttpRequestMessage(new HttpMethod(method), url))
                {
                    request.Headers.Accept.ParseAdd("application/json");
                    if (method == "POST") request.Content = new StringContent(MessageString(message, "body") ?? "", Encoding.UTF8, "application/json");
                    object rawHeaders;
                    if (message.TryGetValue("headers", out rawHeaders) && rawHeaders is Dictionary<string, object>)
                    {
                        var headers = (Dictionary<string, object>)rawHeaders;
                        foreach (string name in new[] { "Authorization", "x-api-key", "x-goog-api-key", "anthropic-version" })
                        {
                            string value = MessageString(headers, name);
                            if (!String.IsNullOrEmpty(value)) request.Headers.Add(name, value);
                        }
                    }
                    using (var response = await providerClient.Value.SendAsync(request))
                    {
                        int status = (int)response.StatusCode;
                        string body = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : "";
                        reply = body.Length > ProviderMessageLimit / 2 ? (object)new { id, error = "response" } : new { id, status, body };
                    }
                }
            }
        }
        catch (OperationCanceledException) { reply = new { id, error = "timeout" }; }
        catch (FormatException) { reply = new { id, error = "endpoint" }; }
        catch (Exception ex) { reply = new { id, error = ProviderErrorCode(ex) }; }
        try
        {
            Uri current;
            if (!IsDisposed && Uri.TryCreate(wv.CoreWebView2.Source, UriKind.Absolute, out current) && current == appPage)
            {
                var responseJson = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                wv.CoreWebView2.PostWebMessageAsJson(responseJson.Serialize(new { type = "providerResponse", reply }));
            }
        }
        catch (Exception) { /* The page or app closed before the request finished. */ }
    }

    static string ProviderErrorCode(Exception error)
    {
        for (Exception cause = error; cause != null; cause = cause.InnerException)
        {
            var web = cause as WebException;
            if (web == null) continue;
            switch (web.Status)
            {
                case WebExceptionStatus.TrustFailure: return "certificate";
                case WebExceptionStatus.SecureChannelFailure: return "tls";
                case WebExceptionStatus.NameResolutionFailure: return "dns";
                case WebExceptionStatus.ProxyNameResolutionFailure:
                case WebExceptionStatus.RequestProhibitedByProxy: return "proxy";
                case WebExceptionStatus.Timeout: return "timeout";
            }
        }
        return "network";
    }

    // The page posts a JSON *string* via chrome.webview.postMessage(JSON.stringify(...)).
    // For a string message, WebMessageAsJson returns that string JSON-encoded again --
    // quotes become \" and slashes \/ -- so matching against it fails. Prefer the raw
    // string and fall back to unescaping the JSON form.
    static string ReadWebMessage(Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string s = e.TryGetWebMessageAsString();
            if (!string.IsNullOrEmpty(s)) return s;
        }
        catch { }
        try
        {
            string json = e.WebMessageAsJson;
            if (string.IsNullOrEmpty(json)) return null;
            if (json.Length >= 2 && json[0] == '"' && json[json.Length - 1] == '"')
                return UnescapeJsonString(json.Substring(1, json.Length - 2));
            return json;
        }
        catch { return null; }
    }

    static string UnescapeJsonString(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c != '\\' || i + 1 >= value.Length) { sb.Append(c); continue; }
            char n = value[++i];
            switch (n)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u':
                    if (i + 4 < value.Length)
                    {
                        int code;
                        if (int.TryParse(value.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out code))
                        {
                            sb.Append((char)code);
                            i += 4;
                            break;
                        }
                    }
                    sb.Append(n);
                    break;
                default: sb.Append(n); break;
            }
        }
        return sb.ToString();
    }

    async Task InstallUpdateAsync(string url)
    {
        if (updating) { Log("Update already in progress; ignored"); return; }
        updating = true;
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        string tempRoot = Path.Combine(Path.GetTempPath(), "BusinessLetterPolisherUpdate_" + Guid.NewGuid().ToString("N"));
        string zipPath = Path.Combine(tempRoot, "update.zip");
        string extractDir = Path.Combine(tempRoot, "payload");
        string scriptPath = Path.Combine(Path.GetTempPath(), "apply-update-" + Guid.NewGuid().ToString("N") + ".cmd");
        try
        {
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(extractDir);
            Log("Downloading update: " + url);
            ReportUpdate("downloading", 0, "");
            await DownloadWithProgressAsync(url, zipPath);
            Log("Download completed: " + zipPath + " bytes=" + new FileInfo(zipPath).Length);

            ReportUpdate("extracting", 100, "");
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            Log("Update package extracted: " + extractDir);

            string payloadDir = ResolvePayloadRoot(extractDir);
            Log("Payload root: " + payloadDir);

            ReportUpdate("installing", 100, "");
            string exeName = Path.GetFileName(Application.ExecutablePath);
            string updateLog = Path.Combine(Path.GetTempPath(), "blp-update-log.txt");
            string script = "@echo off\r\n" +
                "setlocal enableextensions\r\n" +
                // quoted "set" form: the variable holds the raw path, so every later
                // use must add its own quotes. Never store the quotes in the value,
                // or \"%TARGET%\\app.exe\" splits at the first space.
                "set \"TARGET=" + exeDir + "\"\r\n" +
                "set \"SOURCE=" + payloadDir + "\"\r\n" +
                "set \"TEMP_DIR=" + tempRoot + "\"\r\n" +
                "set \"LOGFILE=" + updateLog + "\"\r\n" +
                "set \"PID=" + Process.GetCurrentProcess().Id + "\"\r\n" +
                "set \"TRIES=0\"\r\n" +
                "echo [%date% %time%] updater start >> \"%LOGFILE%\"\r\n" +
                "echo target=%TARGET% >> \"%LOGFILE%\"\r\n" +
                ":wait\r\n" +
                "tasklist /FI \"PID eq %PID%\" /NH 2>NUL | findstr /R /C:\"\\<%PID%\\>\" >NUL\r\n" +
                "if errorlevel 1 goto copy\r\n" +
                "set /a TRIES+=1\r\n" +
                "if %TRIES% GEQ 90 goto copy\r\n" +
                "timeout /t 1 /nobreak >NUL\r\n" +
                "goto wait\r\n" +
                ":copy\r\n" +
                // /IS copies even when the timestamps look equal (robocopy only
                // compares to the nearest 2 seconds, which can silently skip a
                // freshly extracted payload), so an update is always applied.
                "robocopy \"%SOURCE%\" \"%TARGET%\" /E /IS /R:5 /W:1 /XD user_data runtime >> \"%LOGFILE%\" 2>&1\r\n" +
                "echo robocopy exit=%errorlevel% >> \"%LOGFILE%\"\r\n" +
                "start \"\" \"%TARGET%\\" + exeName + "\"\r\n" +
                "echo relaunched \"%TARGET%\\" + exeName + "\" >> \"%LOGFILE%\"\r\n" +
                "rmdir /s /q \"%TEMP_DIR%\"\r\n" +
                "del /q \"%~f0\"\r\n";
            File.WriteAllText(scriptPath, script, System.Text.Encoding.Default);
            Process.Start(new ProcessStartInfo(scriptPath) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            Log("Update staged; updater launched");
            ReportUpdate("restarting", 100, "");
            await Task.Delay(1200);
            Log("Exiting for replacement");
            Application.Exit();
        }
        catch (Exception ex)
        {
            updating = false;
            Log("Update failed: " + ex);
            ReportUpdate("error", 0, ex.Message);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
        }
    }

    // Streams the package to disk while reporting progress back to the page.
    // Cache is bypassed so an updated asset is never served from a stale copy.
    async Task DownloadWithProgressAsync(string url, string destPath)
    {
        string requestUrl = url + (url.IndexOf('?') >= 0 ? "&" : "?") + "_ts=" + DateTime.UtcNow.Ticks;
        var req = (HttpWebRequest)WebRequest.Create(requestUrl);
        req.Method = "GET";
        req.UserAgent = "BusinessLetterPolisher-Updater";
        req.AllowAutoRedirect = true;
        req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
        req.Headers["Cache-Control"] = "no-cache";
        req.Headers["Pragma"] = "no-cache";
        req.Timeout = 60000;
        req.ReadWriteTimeout = 120000;

        using (var resp = (HttpWebResponse)await req.GetResponseAsync())
        using (var input = resp.GetResponseStream())
        using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
        {
            long total = resp.ContentLength;
            long done = 0;
            int lastPct = -1;
            var lastTick = DateTime.UtcNow;
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await output.WriteAsync(buffer, 0, read);
                done += read;
                int pct = total > 0 ? (int)(done * 100 / total) : -1;
                if (pct != lastPct || (DateTime.UtcNow - lastTick).TotalMilliseconds > 400)
                {
                    lastPct = pct;
                    lastTick = DateTime.UtcNow;
                    ReportUpdate("downloading", pct, FormatBytes(done) + (total > 0 ? " / " + FormatBytes(total) : ""));
                }
            }
        }
    }

    // A release zip may wrap everything in a single top-level folder.
    static string ResolvePayloadRoot(string extractDir)
    {
        var files = Directory.GetFiles(extractDir);
        var dirs = Directory.GetDirectories(extractDir);
        if (files.Length == 0 && dirs.Length == 1) return ResolvePayloadRoot(dirs[0]);
        return extractDir;
    }

    static string FormatBytes(long bytes)
    {
        if (bytes >= 1048576) return (bytes / 1048576.0).ToString("0.0") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }

    void ReportUpdate(string state, int percent, string detail)
    {
        try
        {
            if (wv == null || wv.CoreWebView2 == null) return;
            string script = "window.hostUpdateProgress&&window.hostUpdateProgress(" +
                JsString(state) + "," + percent + "," + JsString(detail ?? "") + ")";
            if (InvokeRequired) BeginInvoke(new Action(() => RunScript(script)));
            else RunScript(script);
        }
        catch (Exception ex) { Log("ReportUpdate error: " + ex.Message); }
    }

    void RunScript(string script)
    {
        try { var ignored = wv.CoreWebView2.ExecuteScriptAsync(script); }
        catch (Exception ex) { Log("RunScript error: " + ex.Message); }
    }

    static string JsString(string value)
    {
        var sb = new System.Text.StringBuilder("\"");
        foreach (char c in value ?? "")
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Log("FormClosing");
        base.OnFormClosing(e);
        if (!e.Cancel) { ++generation; deadline.Dispose(); draft = ""; }
        Log("Main() end");
    }

    static readonly object logGate = new object();
    static Task logTail = Task.FromResult(0);
    static void Log(string msg)
    {
        try
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + "\n";
            lock (logGate) logTail = logTail.ContinueWith(_ => {
                try { File.AppendAllText(logPath, line, System.Text.Encoding.UTF8); } catch { }
            }, TaskScheduler.Default);
        }
        catch { }
    }

    [STAThread]
    static void Main()
    {
        // The legacy csc build otherwise opts into legacy .NET TLS defaults.
        AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
        AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // The constructor normally sets this, but the single instance check
        // below runs before any window exists, so set it here as well.
        try { logPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "crash.log"); }
        catch { }

        // Single instance: a second launch must not open a second window.
        // Wait until the main window of an already running copy is shown
        // instead of retrying on a timer: the updater starts the new build
        // right after the old process is gone, and the copy that lands first
        // would otherwise create the lock and let the other one give up.
        System.Threading.Mutex mutex = AcquireSingleInstanceLock();
        if (mutex == null) return;

        try
        {
            Application.Run(new App());
        }
        catch (Exception ex)
        {
            Log("Startup failed: " + ex.GetType().Name);
            MessageBox.Show(ex.Message, Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            // Process termination releases the lock anyway (the updater relaunch
            // path calls Application.Exit), this only keeps the normal path tidy.
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
        }
    }

    static string singleInstanceName = @"Local\BusinessLetterPolisher.SingleInstance";

    static System.Threading.Mutex AcquireSingleInstanceLock()
    {
        bool createdNew = false;
        System.Threading.Mutex m = null;
        try { m = new System.Threading.Mutex(true, singleInstanceName, out createdNew); }
        catch (Exception ex) {
            Log("Instance lock: " + ex.GetType().Name);
            MessageBox.Show(ex.Message, Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }

        if (createdNew) return m;

        // Not the first instance: hand the user over to the window that exists.
        if (WaitAndActivateExistingInstance(m)) return m;
        try { m.Dispose(); } catch { }
        return null;
    }

    static bool WaitAndActivateExistingInstance(System.Threading.Mutex m)
    {
        Log("Second instance detected; activating the running window");
        for (int i = 0; i < 40; i++)
        {
            try { if (m.WaitOne(0)) return true; }
            catch (System.Threading.AbandonedMutexException) { return true; }
            if (ActivateExistingInstance()) return false;
            try { if (m.WaitOne(250)) return true; }
            catch (System.Threading.AbandonedMutexException) { return true; }
        }
        try
        {
            MessageBox.Show("\u7a0b\u5f0f\u5df2\u5728\u57f7\u884c\u4e2d\u3002",
                "\u63d0\u793a", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch { }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool FlashWindow(IntPtr hWnd, bool invert);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    static bool ActivateExistingInstance()
    {
        bool found = false;
        try
        {
            Process current = Process.GetCurrentProcess();
            foreach (Process p in Process.GetProcessesByName(current.ProcessName))
            {
                try
                {
                    if (p.Id == current.Id) continue;
                    IntPtr h = p.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
                    if (!SetForegroundWindow(h)) FlashWindow(h, true);
                    found = true;
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
        return found;
    }
}
